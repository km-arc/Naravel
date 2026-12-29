using Microsoft.Extensions.Time.Testing;
using Naravel.Cache;
using Naravel.Cache.Abstractions;
using Naravel.Cache.Locks;

namespace Naravel.Cache.Tests;

public sealed class CacheLockLeaseTests
{
    private sealed class ControlledTimeProvider : TimeProvider
    {
        private readonly FakeTimeProvider _inner = new();
        private readonly object _gate = new();
        private readonly List<ControlledTimer> _timers = [];
        private TaskCompletionSource? _nextTimerCreated;
        private TimestampBlock? _timestampBlock;

        private sealed class TimestampBlock
        {
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override long GetTimestamp()
        {
            var block = Interlocked.Exchange(ref _timestampBlock, null);
            if (block is not null)
            {
                block.Entered.TrySetResult();
                block.Release.Task.GetAwaiter().GetResult();
            }

            return _inner.GetTimestamp();
        }

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public void Advance(TimeSpan amount) => _inner.Advance(amount);

        public void FireDueTimers()
        {
            var now = GetUtcNow();
            ControlledTimer[] due;
            lock (_gate) due = _timers.Where(timer => timer.IsDue(now)).ToArray();
            foreach (var timer in due) timer.Fire(now);
        }

        public void ObserveNextTimerCreation(TaskCompletionSource signal)
        {
            if (Interlocked.CompareExchange(ref _nextTimerCreated, signal, null) is not null)
                throw new InvalidOperationException("A timer creation is already being observed.");
        }

        public (Task Entered, Action Release) BlockNextTimestamp()
        {
            var block = new TimestampBlock();
            if (Interlocked.CompareExchange(ref _timestampBlock, block, null) is not null)
                throw new InvalidOperationException("A timestamp read is already being blocked.");
            return (block.Entered.Task, () => block.Release.TrySetResult());
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ControlledTimer(this, callback, state);
            lock (_gate) _timers.Add(timer);
            timer.Change(dueTime, period);
            Interlocked.Exchange(ref _nextTimerCreated, null)?.TrySetResult();
            return timer;
        }

        private sealed class ControlledTimer(
            ControlledTimeProvider owner,
            TimerCallback callback,
            object? state) : ITimer
        {
            private DateTimeOffset? _due;
            private TimeSpan _period;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    _period = period;
                    _due = dueTime == Timeout.InfiniteTimeSpan ? null : owner.GetUtcNow() + dueTime;
                }

                return true;
            }

            public bool IsDue(DateTimeOffset now)
            {
                lock (owner._gate) return _due is { } due && due <= now;
            }

            public void Fire(DateTimeOffset now)
            {
                lock (owner._gate)
                {
                    if (_due is not { } due || due > now) return;
                    _due = _period > TimeSpan.Zero ? now + _period : null;
                }

                callback(state);
            }

            public void Dispose()
            {
                lock (owner._gate) _due = null;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FailingTimerTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;

        public override long GetTimestamp() => 0;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period) =>
            throw new IOException("timer creation failed");
    }

    private sealed class ScriptedLock(
        TimeProvider timeProvider,
        Func<CancellationToken, Task<bool>> renew,
        Action? onRenewalStarted = null,
        Func<CancellationToken, Task<bool>>? release = null) : ICacheLock
    {
        private int _releaseCount;
        private int _renewalCount;

        public TaskCompletionSource RenewalStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken RenewalToken { get; private set; }

        public int ReleaseCount => Volatile.Read(ref _releaseCount);

        public int RenewalCount => Volatile.Read(ref _renewalCount);

        public bool IsShared => false;

        public bool SupportsFencing => false;
        public FencingGuarantee FencingGuarantee => FencingGuarantee.None;

        public Task<CacheLockLease?> AcquireAsync(
            string name,
            TimeSpan ttl,
            string? ownerToken = null,
            bool requireFencing = false,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (requireFencing) throw new NotSupportedException();

            return Task.FromResult<CacheLockLease?>(CacheLockLease.Create(
                this,
                name,
                ownerToken ?? "owner",
                null,
                ttl,
                timeProvider,
                timeProvider.GetTimestamp()));
        }

        public Task<bool> ReleaseAsync(string name, string ownerToken, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _releaseCount);
            return release is null ? Task.FromResult(true) : release(cancellationToken);
        }

        public Task<bool> RenewAsync(string name, string ownerToken, TimeSpan ttl, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _renewalCount);
            RenewalToken = cancellationToken;
            onRenewalStarted?.Invoke();
            // This signal means the renewal attempt has entered the provider boundary.
            // Keep it before invoking the scripted delegate: some tests deliberately block
            // synchronously inside that delegate to coordinate disposal races.
            RenewalStarted.TrySetResult();
            return renew(cancellationToken);
        }
    }

    private sealed class RenewalCountingLock(MemoryLock inner, TimeProvider timeProvider) : ICacheLock
    {
        private int _renewals;
        private readonly SemaphoreSlim _renewalSignal = new(0);

        public int Renewals => Volatile.Read(ref _renewals);

        public bool IsShared => false;

        public bool SupportsFencing => true;
        public FencingGuarantee FencingGuarantee => FencingGuarantee.MonotonicWithinProcess;

        public async Task<CacheLockLease?> AcquireAsync(
            string name,
            TimeSpan ttl,
            string? ownerToken = null,
            bool requireFencing = false,
            CancellationToken cancellationToken = default)
        {
            var acquisitionTimestamp = timeProvider.GetTimestamp();
            var innerLease = await inner.AcquireAsync(name, ttl, ownerToken, requireFencing, cancellationToken);
            if (innerLease is null) return null;

            await innerLease.StopRenewingWithoutReleaseAsync();
            return CacheLockLease.Create(
                this,
                name,
                innerLease.OwnerToken,
                innerLease.FencingToken,
                ttl,
                timeProvider,
                acquisitionTimestamp);
        }

        public Task<bool> ReleaseAsync(string name, string ownerToken, CancellationToken cancellationToken = default) =>
            inner.ReleaseAsync(name, ownerToken, cancellationToken);

        public Task<bool> RenewAsync(
            string name,
            string ownerToken,
            TimeSpan ttl,
            CancellationToken cancellationToken = default)
        {
            return RenewAndSignalAsync(name, ownerToken, ttl, cancellationToken);
        }

        public async Task WaitForRenewalAsync(int expected, CancellationToken cancellationToken)
        {
            while (Renewals < expected)
            {
                await _renewalSignal.WaitAsync(cancellationToken);
            }
        }

        private async Task<bool> RenewAndSignalAsync(
            string name,
            string ownerToken,
            TimeSpan ttl,
            CancellationToken cancellationToken)
        {
            var renewed = await inner.RenewAsync(name, ownerToken, ttl, cancellationToken);
            Interlocked.Increment(ref _renewals);
            _renewalSignal.Release();
            return renewed;
        }
    }

    [Fact]
    public async Task Memory_lease_renews_past_its_original_ttl()
    {
        var time = new FakeTimeProvider();
        var cacheLock = new RenewalCountingLock(new MemoryLock("renew-" + Guid.NewGuid().ToString("N"), time), time);
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        CacheLockLease? released = null;

        try
        {
            for (var renewal = 1; renewal <= 5; renewal++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await cacheLock.WaitForRenewalAsync(renewal, timeout.Token);
            }

            lease.IsLost.Should().BeFalse();
            var competitor = await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "competitor");
            competitor.Should().BeNull("automatic renewal keeps the original owner through the initial TTL");
            await lease.DisposeAsync();
            released = await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "competitor");
            released.Should().NotBeNull();
        }
        finally
        {
            // A mutation that starves or stops renewals must not leave the background lease loop running.
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (released is not null)
                await released.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Lease_reports_fencing_guarantee_and_compatibility_capability()
    {
        var time = new ControlledTimeProvider();
        var fencedLock = new MemoryLock("fencing-capability-" + Guid.NewGuid().ToString("N"), time);
        var fenced = (await fencedLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        fenced.FencingGuarantee.Should().Be(FencingGuarantee.MonotonicWithinProcess);
        fenced.SupportsFencing.Should().BeTrue();
        await fenced.DisposeAsync();

        var unfencedLock = new ScriptedLock(time, _ => Task.FromResult(true));
        var unfenced = (await unfencedLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        unfenced.FencingGuarantee.Should().Be(FencingGuarantee.None);
        unfenced.SupportsFencing.Should().BeFalse();
        await unfenced.DisposeAsync();
    }

    [Fact]
    public async Task Same_stable_owner_after_expiry_gets_a_new_generation_and_stale_lease_cannot_change_it()
    {
        var time = new ControlledTimeProvider();
        var cacheLock = new MemoryLock("generation-" + Guid.NewGuid().ToString("N"), time);
        var stale = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(1), "stable-owner"))!;
        await stale.StopRenewingWithoutReleaseAsync();

        time.Advance(TimeSpan.FromSeconds(1));
        var current = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(5), "stable-owner"))!;

        current.OwnerToken.Should().NotBe(stale.OwnerToken);
        current.FencingToken.Should().BeGreaterThan(stale.FencingToken!.Value);
        (await cacheLock.RenewAsync("job", stale.OwnerToken, TimeSpan.FromSeconds(5))).Should().BeFalse();
        (await cacheLock.ReleaseAsync("job", stale.OwnerToken)).Should().BeFalse();

        time.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
        (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(5), "competitor")).Should().BeNull();
        time.Advance(TimeSpan.FromTicks(1));
        var afterCurrentExpiry = await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(5), "competitor");
        afterCurrentExpiry.Should().NotBeNull();

        await stale.DisposeAsync();
        await current.DisposeAsync();
        await afterCurrentExpiry!.DisposeAsync();
    }

    [Fact]
    public async Task Disposing_during_an_in_flight_renewal_cancels_the_loop_and_releases_once()
    {
        var time = new ControlledTimeProvider();
        var cacheLock = new ScriptedLock(
            time,
            async cancellationToken =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return true;
            });
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        time.Advance(TimeSpan.FromSeconds(1));
        time.FireDueTimers();
        await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        cacheLock.RenewalCount.Should().Be(1);
        cacheLock.RenewalToken.IsCancellationRequested.Should().BeTrue();
        cacheLock.ReleaseCount.Should().Be(1);
        lease.IsLost.Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(10));
        time.FireDueTimers();
        cacheLock.RenewalCount.Should().Be(1);
    }

    [Fact]
    public async Task Hanging_renewal_loses_the_lease_at_its_confirmed_deadline()
    {
        var time = new ControlledTimeProvider();
        var renewal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheLock = new ScriptedLock(time, _ => renewal.Task);
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lease.CancellationToken.Register(lost.SetResult);

        time.Advance(TimeSpan.FromSeconds(1));
        time.FireDueTimers();
        await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromSeconds(2));
        time.FireDueTimers();
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));

        lease.IsLost.Should().BeTrue();
        cacheLock.RenewalToken.IsCancellationRequested.Should().BeTrue();
        renewal.TrySetResult(true);
        await lease.DisposeAsync();
        cacheLock.ReleaseCount.Should().Be(1);
    }

    [Fact]
    public async Task Disposal_cancels_deadline_wait_while_an_uncancellable_renewal_is_in_flight()
    {
        var time = new ControlledTimeProvider();
        var renewal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheLock = new ScriptedLock(time, _ => renewal.Task);
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        time.Advance(TimeSpan.FromSeconds(1));
        time.FireDueTimers();
        await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        lease.IsLost.Should().BeFalse();
        lease.CancellationToken.IsCancellationRequested.Should().BeFalse();
        cacheLock.RenewalToken.IsCancellationRequested.Should().BeTrue();
        cacheLock.ReleaseCount.Should().Be(1);
        renewal.TrySetResult(true);
    }

    [Fact]
    public async Task Renewal_completing_during_disposal_does_not_record_a_late_loss()
    {
        var time = new ControlledTimeProvider();
        var providerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRenewalToReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheLock = new ScriptedLock(
            time,
            _ => Task.FromResult(false),
            () =>
            {
                providerEntered.TrySetResult();
                allowRenewalToReturn.Task.GetAwaiter().GetResult();
            });
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            time.FireDueTimers();
            await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var disposing = lease.DisposeAsync().AsTask();
            cacheLock.RenewalToken.IsCancellationRequested.Should().BeTrue();
            allowRenewalToReturn.TrySetResult();
            await disposing.WaitAsync(TimeSpan.FromSeconds(5));

            lease.IsLost.Should().BeFalse();
            lease.CancellationToken.IsCancellationRequested.Should().BeFalse();
            cacheLock.ReleaseCount.Should().Be(1);
        }
        finally
        {
            allowRenewalToReturn.TrySetResult();
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Timer_creation_failure_marks_lease_lost_and_preserves_the_failure()
    {
        var time = new FailingTimerTimeProvider();
        var cacheLock = new ScriptedLock(time, _ => Task.FromResult(true));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        lease.IsLost.Should().BeTrue();
        lease.CancellationToken.IsCancellationRequested.Should().BeTrue();
        lease.CreateLostException(null).InnerException.Should().BeOfType<IOException>()
            .Which.Message.Should().Be("timer creation failed");
        await lease.DisposeAsync();
        cacheLock.ReleaseCount.Should().Be(1);
    }

    [Fact]
    public async Task Lost_renewal_cancels_the_lease_token()
    {
        var time = new FakeTimeProvider();
        var cacheLock = new MemoryLock("lost-" + Guid.NewGuid().ToString("N"), time);
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "old-owner"))!;

        (await cacheLock.ReleaseAsync("job", lease.OwnerToken)).Should().BeTrue();
        var replacement = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "new-owner"))!;
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => lease.CancellationToken.IsCancellationRequested);

        lease.IsLost.Should().BeTrue();
        replacement.FencingToken!.Value.Should().BeGreaterThan(lease.FencingToken!.Value);
        await lease.DisposeAsync();
        await replacement.DisposeAsync();
    }

    [Fact]
    public async Task Block_async_surfaces_lease_loss_after_renewal_fails()
    {
        var time = new FakeTimeProvider();
        var cacheLock = new ScriptedLock(time, _ => Task.FromResult(false));
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = cacheLock.BlockAsync(
            "job",
            TimeSpan.FromSeconds(3),
            TimeSpan.Zero,
            cancellationToken =>
            {
                callbackStarted.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            },
            timeProvider: time);

        await callbackStarted.Task;
        time.Advance(TimeSpan.FromSeconds(1));
        await cacheLock.RenewalStarted.Task;

        Func<Task> act = async () => await operation;
        await act.Should().ThrowAsync<CacheLockLostException>();
    }

    [Fact]
    public async Task Try_run_surfaces_lease_loss_after_renewal_fails()
    {
        var time = new FakeTimeProvider();
        var cacheLock = new ScriptedLock(time, _ => Task.FromResult(false));
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = cacheLock.TryRunAsync(
            "job",
            TimeSpan.FromSeconds(3),
            cancellationToken =>
            {
                callbackStarted.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            });

        await callbackStarted.Task;
        time.Advance(TimeSpan.FromSeconds(1));
        await cacheLock.RenewalStarted.Task;

        Func<Task> act = async () => await operation;
        await act.Should().ThrowAsync<CacheLockLostException>();
    }

    [Fact]
    public async Task Active_lease_is_lost_at_its_exact_confirmed_deadline()
    {
        var time = new ControlledTimeProvider();
        var cacheLock = new ScriptedLock(time, _ => Task.FromResult(true));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            time.Advance(TimeSpan.FromSeconds(3) - TimeSpan.FromTicks(1));
            lease.IsLost.Should().BeFalse();

            time.Advance(TimeSpan.FromTicks(1));
            lease.IsLost.Should().BeTrue();
            lease.CancellationToken.IsCancellationRequested.Should().BeTrue();
        }
        finally
        {
            await lease.DisposeAsync();
        }
    }

    [Fact]
    public async Task IsLost_remains_true_when_a_recorded_loss_races_with_disposal()
    {
        var time = new ControlledTimeProvider();
        var cacheLock = new ScriptedLock(time, _ => Task.FromResult(false));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        var (entered, releaseTimestamp) = time.BlockNextTimestamp();
        var observation = Task.Run(() => lease.IsLost);

        try
        {
            await entered.WaitAsync(TimeSpan.FromSeconds(5));
            time.Advance(TimeSpan.FromSeconds(1));
            time.FireDueTimers();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => lease.CancellationToken.IsCancellationRequested);

            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            time.Advance(TimeSpan.FromSeconds(2));
            releaseTimestamp();

            (await observation.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue(
                "once another operation has recorded lease loss, disposal must not make an in-flight observer report false");
            lease.IsLost.Should().BeTrue();
            lease.CancellationToken.IsCancellationRequested.Should().BeTrue();
            cacheLock.ReleaseCount.Should().Be(1);
        }
        finally
        {
            releaseTimestamp();
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Renewal_is_not_attempted_when_the_scheduler_wakes_at_the_lease_deadline()
    {
        var time = new ControlledTimeProvider();
        var cacheLock = new ScriptedLock(time, BlockRenewalUntilCancelledAsync);
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lostRegistration = lease.CancellationToken.Register(() => lost.TrySetResult());

        try
        {
            time.Advance(TimeSpan.FromSeconds(3));
            time.FireDueTimers();
            var outcome = await Task.WhenAny(lost.Task, cacheLock.RenewalStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));

            outcome.Should().BeSameAs(lost.Task);
            cacheLock.RenewalCount.Should().Be(0);
            lease.IsLost.Should().BeTrue();
        }
        finally
        {
            await lease.DisposeAsync();
        }
    }

    [Fact]
    public async Task Stopping_renewal_without_release_leaves_the_backend_lease_to_expire()
    {
        var time = new FakeTimeProvider();
        var cacheLock = new MemoryLock("dispatch-" + Guid.NewGuid().ToString("N"), time);
        var dispatchLease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "owner"))!;

        await dispatchLease.StopRenewingWithoutReleaseAsync();
        time.Advance(TimeSpan.FromSeconds(4));
        var next = await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "next-owner");

        dispatchLease.IsLost.Should().BeFalse();
        dispatchLease.CancellationToken.IsCancellationRequested.Should().BeFalse();
        next.Should().NotBeNull("a dispatch-time unique lock is only kept until its configured expiry unless a worker renews it");
        await next!.DisposeAsync();
    }

    [Fact]
    public async Task Release_that_is_not_confirmed_marks_the_lease_lost()
    {
        var time = new FakeTimeProvider();
        var cacheLock = new ScriptedLock(
            time,
            _ => Task.FromResult(true),
            release: _ => Task.FromResult(false));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        await lease.DisposeAsync();

        lease.IsLost.Should().BeTrue();
        lease.CancellationToken.IsCancellationRequested.Should().BeTrue();
        cacheLock.ReleaseCount.Should().Be(1);
    }

    [Fact]
    public async Task Release_failure_during_disposal_marks_a_healthy_lease_lost()
    {
        var time = new ControlledTimeProvider();
        var releaseFailure = new IOException("release failed");
        var cacheLock = new ScriptedLock(
            time,
            _ => Task.FromResult(true),
            release: _ => Task.FromException<bool>(releaseFailure));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            var disposing = lease.DisposeAsync().AsTask();
            (await Assert.ThrowsAsync<IOException>(() => disposing)).Should().BeSameAs(releaseFailure);

            lease.IsLost.Should().BeTrue();
            lease.CancellationToken.IsCancellationRequested.Should().BeTrue();
            var lostException = lease.CreateLostException(null);
            lostException.Message.Should().Contain("the lease could not be renewed before its confirmed deadline");
            lostException.InnerException.Should().BeSameAs(releaseFailure);
        }
        finally
        {
            try
            {
                await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (IOException exception) when (ReferenceEquals(exception, releaseFailure))
            {
            }
        }
    }

    [Fact]
    public async Task Renewal_exception_while_active_marks_the_lease_lost_and_preserves_the_cause()
    {
        var time = new FakeTimeProvider();
        var renewalFailure = new IOException("renewal failed");
        var cacheLock = new ScriptedLock(time, _ => Task.FromException<bool>(renewalFailure));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => lease.CancellationToken.IsCancellationRequested);

            lease.IsLost.Should().BeTrue();
            lease.CreateLostException(null).InnerException.Should().BeSameAs(renewalFailure);
        }
        finally
        {
            await lease.DisposeAsync();
        }
    }

    [Fact]
    public async Task Renewal_failure_reports_the_renewal_failure_reason_and_exception()
    {
        var time = new ControlledTimeProvider();
        var renewalFailure = new IOException("renewal failed");
        var cacheLock = new ScriptedLock(time, _ => Task.FromException<bool>(renewalFailure));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lostRegistration = lease.CancellationToken.Register(lost.SetResult);

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            time.FireDueTimers();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var exception = lease.CreateLostException(null);
            exception.Message.Should().Contain("the lease could not be renewed before its confirmed deadline");
            exception.Message.Should().NotContain("the lease ended before it could be renewed");
            exception.InnerException.Should().BeSameAs(renewalFailure);
        }
        finally
        {
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Lease_deadline_reports_the_ended_reason_without_a_renewal_failure()
    {
        var time = new ControlledTimeProvider();
        var renewal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineTimerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheLock = new ScriptedLock(
            time,
            _ => renewal.Task,
            () => time.ObserveNextTimerCreation(deadlineTimerCreated));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lostRegistration = lease.CancellationToken.Register(lost.SetResult);

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            time.FireDueTimers();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await deadlineTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            time.Advance(TimeSpan.FromSeconds(2));
            time.FireDueTimers();
            await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var exception = lease.CreateLostException(null);
            exception.Message.Should().Contain("the lease ended before it could be renewed");
            exception.Message.Should().NotContain("the lease could not be renewed before its confirmed deadline");
            exception.InnerException.Should().BeNull();
            cacheLock.RenewalToken.IsCancellationRequested.Should().BeTrue();

            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            cacheLock.ReleaseCount.Should().Be(1);
        }
        finally
        {
            renewal.TrySetResult(true);
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Recorded_deadline_reason_survives_release_failure_during_disposal()
    {
        var time = new ControlledTimeProvider();
        var renewal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineTimerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFailure = new IOException("release failed after lease expiry");
        var cacheLock = new ScriptedLock(
            time,
            _ => renewal.Task,
            () => time.ObserveNextTimerCreation(deadlineTimerCreated),
            _ => Task.FromException<bool>(releaseFailure));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lostRegistration = lease.CancellationToken.Register(lost.SetResult);

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            time.FireDueTimers();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await deadlineTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            time.Advance(TimeSpan.FromSeconds(2));
            time.FireDueTimers();
            await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var beforeDisposal = lease.CreateLostException(null);
            beforeDisposal.Message.Should().Contain("the lease ended before it could be renewed");
            beforeDisposal.InnerException.Should().BeNull();

            var disposing = lease.DisposeAsync().AsTask();
            (await Assert.ThrowsAsync<IOException>(() => disposing)).Should().BeSameAs(releaseFailure);

            var afterDisposal = lease.CreateLostException(null);
            afterDisposal.Message.Should().Contain("the lease ended before it could be renewed");
            afterDisposal.Message.Should().NotContain("the provider reports that this owner no longer holds the lock");
            afterDisposal.InnerException.Should().BeSameAs(releaseFailure);
            cacheLock.ReleaseCount.Should().Be(1);
        }
        finally
        {
            renewal.TrySetResult(true);
            try
            {
                await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (IOException exception) when (ReferenceEquals(exception, releaseFailure))
            {
            }
        }
    }

    [Fact]
    public async Task Renewal_failure_stops_the_loop_and_disposal_releases_once()
    {
        var time = new FakeTimeProvider();
        var renewals = 0;
        var cacheLock = new ScriptedLock(time, _ =>
        {
            Interlocked.Increment(ref renewals);
            return Task.FromException<bool>(new IOException("renewal failed"));
        });
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lostRegistration = lease.CancellationToken.Register(() => lost.TrySetResult());

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await lost.Task.WaitAsync(TimeSpan.FromSeconds(2));
            time.Advance(TimeSpan.FromSeconds(10));

            renewals.Should().Be(1);
        }
        finally
        {
            // A missing lost-state transition must fail this test without leaving the renewal loop alive.
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }

        cacheLock.ReleaseCount.Should().Be(1);
    }

    [Fact]
    public async Task Renewal_exception_after_disposal_starts_does_not_mark_a_released_lease_lost()
    {
        var time = new FakeTimeProvider();
        var allowRenewalToThrow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheLock = new ScriptedLock(time, _ =>
        {
            allowRenewalToThrow.Task.GetAwaiter().GetResult();
            throw new IOException("renewal failed during disposal");
        });
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var disposing = lease.DisposeAsync().AsTask();
            cacheLock.RenewalToken.IsCancellationRequested.Should().BeTrue();
            allowRenewalToThrow.TrySetResult();
            await disposing.WaitAsync(TimeSpan.FromSeconds(5));

            lease.IsLost.Should().BeFalse();
            lease.CancellationToken.IsCancellationRequested.Should().BeFalse();
            cacheLock.ReleaseCount.Should().Be(1);
        }
        finally
        {
            allowRenewalToThrow.TrySetResult();
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Release_failure_is_preserved_when_disposal_follows_a_lost_lease()
    {
        var time = new FakeTimeProvider();
        var releaseFailure = new IOException("release failed");
        var cacheLock = new ScriptedLock(
            time,
            _ => Task.FromResult(false),
            release: _ => Task.FromException<bool>(releaseFailure));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        time.Advance(TimeSpan.FromSeconds(1));
        await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => lease.IsLost);

        var disposing = lease.DisposeAsync().AsTask();
        (await Assert.ThrowsAsync<IOException>(() => disposing)).Should().BeSameAs(releaseFailure);
        var lostException = lease.CreateLostException(null);
        lostException.InnerException.Should().BeSameAs(releaseFailure);
        lostException.Message.Should().Contain("provider reports that this owner no longer holds the lock");

        var operationFailure = new InvalidOperationException("scheduled operation failed");
        lease.CreateLostException(operationFailure).InnerException.Should().BeSameAs(operationFailure,
            "the operation failure is more useful than a secondary cleanup failure");
    }

    [Fact]
    public async Task Renewal_completing_at_its_confirmed_deadline_does_not_restore_the_lease()
    {
        var time = new ControlledTimeProvider();
        var renewalResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineTimerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheLock = new ScriptedLock(
            time,
            _ => renewalResult.Task,
            () => time.ObserveNextTimerCreation(deadlineTimerCreated));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            time.FireDueTimers();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await deadlineTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            time.Advance(TimeSpan.FromSeconds(2));
            renewalResult.TrySetResult(true);
            await WaitUntilAsync(() => lease.CancellationToken.IsCancellationRequested);

            lease.IsLost.Should().BeTrue();
        }
        finally
        {
            renewalResult.TrySetResult(true);
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Renewal_deadline_waits_beyond_24_hours_for_a_long_lease()
    {
        var time = new ControlledTimeProvider();
        var renewalResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineTimerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheLock = new ScriptedLock(
            time,
            _ => renewalResult.Task,
            () => time.ObserveNextTimerCreation(deadlineTimerCreated));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromHours(72)))!;

        try
        {
            time.Advance(TimeSpan.FromHours(24));
            time.FireDueTimers();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await deadlineTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var nextDelayCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            time.ObserveNextTimerCreation(nextDelayCreated);
            using var lostRegistration = lease.CancellationToken.Register(() => lost.TrySetResult());
            time.Advance(TimeSpan.FromHours(24));
            time.FireDueTimers();
            var outcome = await Task.WhenAny(nextDelayCreated.Task, lost.Task).WaitAsync(TimeSpan.FromSeconds(5));

            outcome.Should().BeSameAs(nextDelayCreated.Task);
            lease.IsLost.Should().BeFalse("the confirmed lease still has 24 hours remaining");
            cacheLock.RenewalToken.IsCancellationRequested.Should().BeFalse();
        }
        finally
        {
            renewalResult.TrySetResult(true);
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }


    [Fact]
    public async Task The_first_renewal_waits_until_one_third_of_the_confirmed_ttl()
    {
        var time = new ControlledTimeProvider();
        var firstTimerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        time.ObserveNextTimerCreation(firstTimerCreated);
        var renewalCalls = 0;
        var cacheLock = new ScriptedLock(
            time,
            BlockRenewalUntilCancelledAsync,
            () => Interlocked.Increment(ref renewalCalls));
        // Task.Delay timers have millisecond resolution on CI hosts; use real timer-scale
        // durations so this manual-time test advances the scheduled timer rather than waiting forever.
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            var firstAction = await Task.WhenAny(firstTimerCreated.Task, cacheLock.RenewalStarted.Task)
                .WaitAsync(TimeSpan.FromSeconds(5));
            firstAction.Should().BeSameAs(firstTimerCreated.Task, "the lease must schedule its first renewal rather than renew immediately");
            await firstTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

            time.Advance(TimeSpan.FromMilliseconds(999));
            time.FireDueTimers();
            renewalCalls.Should().Be(0, "renewal must not start before one third of the TTL");

            time.Advance(TimeSpan.FromMilliseconds(1));
            time.FireDueTimers();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            renewalCalls.Should().Be(1, "the renewal-start hook records the attempt before the start signal is published");
        }
        finally
        {
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task A_synchronous_provider_renewal_exception_marks_the_lease_lost_and_preserves_the_cause()
    {
        var time = new ControlledTimeProvider();
        var renewalFailure = new IOException("renewal threw before returning a task");
        var cacheLock = new ScriptedLock(time, _ => throw renewalFailure);
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            time.FireDueTimers();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => lease.CancellationToken.IsCancellationRequested);

            lease.IsLost.Should().BeTrue();
            lease.CreateLostException(null).InnerException.Should().BeSameAs(renewalFailure);
        }
        finally
        {
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task A_lost_lease_does_not_attempt_another_renewal_when_the_next_interval_is_due()
    {
        var time = new ControlledTimeProvider();
        var firstRenewalResult = new TaskCompletionSource<bool>();
        var secondRenewalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineTimerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewalCalls = 0;
        var renewalStarts = 0;
        var cacheLock = new ScriptedLock(
            time,
            _ =>
            {
                if (Interlocked.Increment(ref renewalCalls) == 1) return firstRenewalResult.Task;
                secondRenewalStarted.TrySetResult();
                return Task.FromResult(true);
            },
            () =>
            {
                if (Interlocked.Increment(ref renewalStarts) == 1)
                    time.ObserveNextTimerCreation(deadlineTimerCreated);
            });
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            time.FireDueTimers();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await deadlineTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // The first attempt began at t=1s. Complete it only after t=2s, when
            // the next renewal interval is already due. A missing lost-state guard
            // would therefore invoke the provider a second time without another delay.
            time.Advance(TimeSpan.FromSeconds(1));
            firstRenewalResult.TrySetResult(false);

            await WaitUntilAsync(() => lease.CancellationToken.IsCancellationRequested);
            await Task.WhenAny(secondRenewalStarted.Task, Task.Delay(TimeSpan.FromSeconds(1)));

            secondRenewalStarted.Task.IsCompleted.Should().BeFalse(
                "a lost lease must stop renewal even when the next renewal interval is already due");
            renewalCalls.Should().Be(1);
        }
        finally
        {
            firstRenewalResult.TrySetResult(false);
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task<bool> BlockRenewalUntilCancelledAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return true;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }
    }
}
