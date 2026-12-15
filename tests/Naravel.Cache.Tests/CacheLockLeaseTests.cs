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
        private Action? _nextTimerDisposed;
        private TimestampBlock? _timestampBlock;
        private int _timestampReads;
        private readonly TaskCompletionSource _timestampBudgetExceeded =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int TimestampReadLimit { get; set; } = 64;

        public bool TimestampReadBudgetExceeded => Volatile.Read(ref _timestampReads) > TimestampReadLimit;

        public Task TimestampBudgetExceeded => _timestampBudgetExceeded.Task;

        private sealed class TimestampBlock
        {
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public TimeSpan LastTimerDueTime { get; private set; }

        public int TimerCreationCount
        {
            get
            {
                lock (_gate) return _timers.Count;
            }
        }

        public int ActiveTimerCount
        {
            get
            {
                lock (_gate) return _timers.Count(timer => timer.IsActive);
            }
        }

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override long GetTimestamp()
        {
            if (Interlocked.Increment(ref _timestampReads) > TimestampReadLimit)
            {
                _timestampBudgetExceeded.TrySetResult();
                throw new InvalidOperationException("The controlled clock exceeded its timestamp-read budget.");
            }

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

        public async Task FireDueTimersAsync()
        {
            // Timer callbacks are dispatched independently (like real TimeProvider timers).
            // Give a scheduler mutation a short, deterministic window to exhaust the clock budget.
            FireDueTimers();
            var outcome = await Task.WhenAny(
                _timestampBudgetExceeded.Task,
                Task.Delay(TimeSpan.FromMilliseconds(100)));
            outcome.Should().NotBeSameAs(
                _timestampBudgetExceeded.Task,
                "a timer callback must not spin through timestamp reads without yielding");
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

        public void ObserveNextTimerDisposal(Action callback)
        {
            if (Interlocked.CompareExchange(ref _nextTimerDisposed, callback, null) is not null)
                throw new InvalidOperationException("A timer disposal is already being observed.");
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
            LastTimerDueTime = dueTime;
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

            public bool IsActive
            {
                get { lock (owner._gate) return _due is not null; }
            }

            public void Fire(DateTimeOffset now)
            {
                lock (owner._gate)
                {
                    if (_due is not { } due || due > now) return;
                    _due = _period > TimeSpan.Zero ? now + _period : null;
                }

                _ = Task.Run(() => callback(state));
            }

            public void Dispose()
            {
                lock (owner._gate) _due = null;
                Interlocked.Exchange(ref owner._nextTimerDisposed, null)?.Invoke();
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
        private int _renewalAttempts;
        private readonly SemaphoreSlim _renewalSignal = new(0);

        public int Renewals => Volatile.Read(ref _renewals);
        public int RenewalAttempts => Volatile.Read(ref _renewalAttempts);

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
            var attempt = Interlocked.Increment(ref _renewalAttempts);
            if (attempt > 5)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            var renewed = await inner.RenewAsync(name, ownerToken, ttl, cancellationToken);
            Interlocked.Increment(ref _renewals);
            _renewalSignal.Release();
            return renewed;
        }
    }

    [Fact]
    public async Task Memory_lease_renews_past_its_original_ttl()
    {
        var time = new ControlledTimeProvider();
        var cacheLock = new RenewalCountingLock(new MemoryLock("renew-" + Guid.NewGuid().ToString("N"), time), time);
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        CacheLockLease? released = null;

        try
        {
            await WaitUntilAsync(() => time.TimerCreationCount >= 1);
            for (var renewal = 1; renewal <= 5; renewal++)
            {
                var timersBeforeRenewal = time.TimerCreationCount;
                time.Advance(TimeSpan.FromSeconds(1));
                await time.FireDueTimersAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var renewalObserved = cacheLock.WaitForRenewalAsync(renewal, timeout.Token);
                var outcome = await Task.WhenAny(renewalObserved, time.TimestampBudgetExceeded)
                    .WaitAsync(timeout.Token);
                if (outcome != renewalObserved)
                {
                    timeout.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renewalObserved);
                }

                outcome.Should().BeSameAs(
                    renewalObserved,
                    "an unexpected busy renewal loop must fail this test instead of starving the expected interval");
                await renewalObserved;
                await WaitUntilAsync(() => time.TimerCreationCount >= timersBeforeRenewal + 2);
                cacheLock.RenewalAttempts.Should().Be(renewal,
                    "exactly one renewal attempt should occur for each elapsed one-third-TTL interval");
                time.TimestampReadBudgetExceeded.Should().BeFalse(
                    "renewal scheduling must wait for the next interval rather than spin on the clock");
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
        var fencedLock = new RenewalCountingLock(
            new MemoryLock("fencing-capability-" + Guid.NewGuid().ToString("N"), time),
            time);
        var fenced = (await fencedLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        fenced.FencingGuarantee.Should().Be(FencingGuarantee.MonotonicWithinProcess);
        fenced.SupportsFencing.Should().BeTrue();
        await fenced.DisposeAsync();

        var unfencedLock = new ScriptedLock(time, BlockRenewalUntilCancelledAsync);
        var unfenced = (await unfencedLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        unfenced.FencingGuarantee.Should().Be(FencingGuarantee.None);
        unfenced.SupportsFencing.Should().BeFalse();
        await unfenced.DisposeAsync();
    }

    [Fact]
    public async Task Same_stable_owner_after_expiry_gets_a_new_generation_and_stale_lease_cannot_change_it()
    {
        var time = new ControlledTimeProvider();
        var cacheLock = new RenewalCountingLock(
            new MemoryLock("generation-" + Guid.NewGuid().ToString("N"), time),
            time);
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
    public async Task IsLost_does_not_report_loss_when_disposal_wins_an_in_flight_deadline_check()
    {
        var time = new ControlledTimeProvider();
        var cacheLock = new ScriptedLock(time, BlockRenewalUntilCancelledAsync);
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        var (entered, releaseTimestamp) = time.BlockNextTimestamp();
        var observation = Task.Run(() => lease.IsLost);

        try
        {
            await entered.WaitAsync(TimeSpan.FromSeconds(5));
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            time.Advance(TimeSpan.FromSeconds(3));
            releaseTimestamp();

            (await observation.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeFalse(
                "an in-flight deadline observation must not turn a successfully disposed lease into a lost lease");
            lease.IsLost.Should().BeFalse();
            lease.CancellationToken.IsCancellationRequested.Should().BeFalse();
            cacheLock.ReleaseCount.Should().Be(1);
        }
        finally
        {
            releaseTimestamp();
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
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
            await time.FireDueTimersAsync();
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
    public async Task Disposing_during_an_in_flight_renewal_cancels_the_loop_and_releases_once()
    {
        var time = new ControlledTimeProvider();
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowProviderFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheLock = new ScriptedLock(
            time,
            async cancellationToken =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancellationObserved.TrySetResult();
                    await allowProviderFailure.Task;
                    throw new IOException("provider failed after lease disposal began");
                }
            });
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        time.Advance(TimeSpan.FromSeconds(1));
        await time.FireDueTimersAsync();
        await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var renewalToken = cacheLock.RenewalToken;
        var disposal = lease.DisposeAsync().AsTask();
        try
        {
            await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            allowProviderFailure.TrySetResult();
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));

            cacheLock.RenewalCount.Should().Be(1);
            cacheLock.RenewalToken.IsCancellationRequested.Should().BeTrue();
            cacheLock.ReleaseCount.Should().Be(1);
            lease.IsLost.Should().BeFalse("a provider failure observed after disposal must not turn a disposed lease into a lost lease");

            time.Advance(TimeSpan.FromSeconds(10));
            await time.FireDueTimersAsync();
            lease.IsLost.Should().BeFalse("a disposed lease remains terminal after its original deadline passes");
            lease.CancellationToken.IsCancellationRequested.Should().BeFalse(
                "disposal is not a lease-loss notification");
            await WaitUntilAsync(
                () => IsCancellationSourceDisposed(renewalToken),
                TimeSpan.FromMilliseconds(250));
        }
        finally
        {
            allowProviderFailure.TrySetResult();
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        }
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
        var stopToken = lease.StopToken;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            time.Advance(TimeSpan.FromSeconds(2));
            await time.FireDueTimersAsync();
            await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));

            lease.IsLost.Should().BeTrue();
            cacheLock.RenewalToken.IsCancellationRequested.Should().BeTrue();
            await lease.RenewalCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            time.TimestampReadBudgetExceeded.Should().BeFalse(
                "deadline loss must be reached through the deadline timer rather than a polling loop");
        }
        finally
        {
            // Complete the fake provider task even when a missing-return mutation leaves
            // the renewal state machine waiting for the uncancellable provider operation.
            renewal.TrySetResult(true);
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            cacheLock.ReleaseCount.Should().Be(1,
                "disposing a lease after deadline loss must still perform exactly one owner-checked release");
            await WaitUntilAsync(() => IsCancellationSourceDisposed(cacheLock.RenewalToken));
            Action accessDisposedStopHandle = () => _ = stopToken.WaitHandle;
            accessDisposedStopHandle.Should().Throw<ObjectDisposedException>(
                "disposing the lease must release its private stop cancellation source");
        }
    }

    [Fact]
    public async Task A_completed_renewal_cancels_its_deadline_timer()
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
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await deadlineTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var nextTimerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            time.ObserveNextTimerCreation(nextTimerCreated);
            renewalResult.TrySetResult(true);
            await nextTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

            time.ActiveTimerCount.Should().Be(1,
                "the completed renewal's deadline timer must be cancelled before the next renewal timer is scheduled");
            cacheLock.RenewalCount.Should().Be(1);
        }
        finally
        {
            renewalResult.TrySetResult(true);
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Synchronous_provider_cancellation_during_disposal_releases_linked_sources()
    {
        var time = new ControlledTimeProvider();
        CacheLockLease? lease = null;
        Task? disposal = null;
        var cacheLock = new ScriptedLock(
            time,
            _ => throw new OperationCanceledException("provider cancelled during disposal"),
            onRenewalStarted: () => disposal = lease!.DisposeAsync().AsTask());
        lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        var stopToken = lease.StopToken;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await disposal!.WaitAsync(TimeSpan.FromSeconds(5));
            await lease.RenewalCompletion.WaitAsync(TimeSpan.FromSeconds(5));

            lease.IsLost.Should().BeFalse("cancellation caused by disposal is not lease loss");
            lease.CancellationToken.IsCancellationRequested.Should().BeFalse();
            cacheLock.ReleaseCount.Should().Be(1);
            Action accessDisposedRenewalHandle = () => _ = cacheLock.RenewalToken.WaitHandle;
            accessDisposedRenewalHandle.Should().Throw<ObjectDisposedException>(
                "the synchronous cancellation path must dispose the linked renewal source");
            Action accessDisposedStopHandle = () => _ = stopToken.WaitHandle;
            accessDisposedStopHandle.Should().Throw<ObjectDisposedException>(
                "disposing the lease must dispose its stop source after the renewal loop exits");
            time.TimestampReadBudgetExceeded.Should().BeFalse();
        }
        finally
        {
            if (disposal is not null)
                await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            else
                await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Disposal_racing_with_a_completed_renewal_observes_and_releases_the_linked_source()
    {
        var time = new ControlledTimeProvider();
        var renewalResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineTimerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheLock = new ScriptedLock(
            time,
            _ => renewalResult.Task,
            () => time.ObserveNextTimerCreation(deadlineTimerCreated));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;
        var stopToken = lease.StopToken;
        Task? disposal = null;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await deadlineTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var renewalToken = cacheLock.RenewalToken;
            time.ObserveNextTimerDisposal(() => disposal = lease.DisposeAsync().AsTask());
            renewalResult.TrySetResult(true);

            await WaitUntilAsync(() => disposal is not null);
            await disposal!.WaitAsync(TimeSpan.FromSeconds(5));
            await lease.RenewalCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => IsCancellationSourceDisposed(renewalToken));

            lease.IsLost.Should().BeFalse("disposal racing with a successful provider result is not lease loss");
            lease.CancellationToken.IsCancellationRequested.Should().BeFalse();
            cacheLock.ReleaseCount.Should().Be(1);
            Action accessDisposedStopHandle = () => _ = stopToken.WaitHandle;
            accessDisposedStopHandle.Should().Throw<ObjectDisposedException>();
            time.TimestampReadBudgetExceeded.Should().BeFalse();
        }
        finally
        {
            renewalResult.TrySetResult(true);
            if (disposal is not null)
                await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            else
                await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Disposal_cancels_deadline_wait_while_an_uncancellable_renewal_is_in_flight()
    {
        var time = new ControlledTimeProvider();
        var renewal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineTimerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheLock = new ScriptedLock(
            time,
            _ => renewal.Task,
            () => time.ObserveNextTimerCreation(deadlineTimerCreated));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await deadlineTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            lease.IsLost.Should().BeFalse();
            lease.CancellationToken.IsCancellationRequested.Should().BeFalse();
            cacheLock.RenewalToken.IsCancellationRequested.Should().BeTrue();
            cacheLock.ReleaseCount.Should().Be(1);
        }
        finally
        {
            renewal.TrySetResult(true);
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(
                () => IsCancellationSourceDisposed(cacheLock.RenewalToken),
                TimeSpan.FromMilliseconds(250));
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
        var time = new ControlledTimeProvider { TimestampReadLimit = 64 };
        var cacheLock = new MemoryLock("lost-" + Guid.NewGuid().ToString("N"), time);
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "old-owner"))!;
        CacheLockLease? replacement = null;

        try
        {
            (await cacheLock.ReleaseAsync("job", lease.OwnerToken)).Should().BeTrue();
            replacement = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "new-owner"))!;
            time.Advance(TimeSpan.FromSeconds(1));
            await time.FireDueTimersAsync();
            await WaitUntilAsync(() => lease.CancellationToken.IsCancellationRequested);

            lease.IsLost.Should().BeTrue();
            replacement.FencingToken!.Value.Should().BeGreaterThan(lease.FencingToken!.Value);
        }
        finally
        {
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (replacement is not null)
                await replacement.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Block_async_surfaces_lease_loss_after_renewal_fails()
    {
        var time = new ControlledTimeProvider();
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
        await time.FireDueTimersAsync();
        await cacheLock.RenewalStarted.Task;

        Func<Task> act = async () => await operation;
        await act.Should().ThrowAsync<CacheLockLostException>();
        cacheLock.RenewalCount.Should().Be(1);
        time.TimestampReadBudgetExceeded.Should().BeFalse();
    }

    [Fact]
    public async Task Try_run_surfaces_lease_loss_after_renewal_fails()
    {
        var time = new ControlledTimeProvider();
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
        await time.FireDueTimersAsync();
        await cacheLock.RenewalStarted.Task;

        Func<Task> act = async () => await operation;
        await act.Should().ThrowAsync<CacheLockLostException>();
        cacheLock.RenewalCount.Should().Be(1);
        time.TimestampReadBudgetExceeded.Should().BeFalse();
    }

    [Fact]
    public async Task Active_lease_is_lost_at_its_exact_confirmed_deadline()
    {
        var time = new ControlledTimeProvider();
        var cacheLock = new ScriptedLock(time, BlockRenewalUntilCancelledAsync);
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
            await time.FireDueTimersAsync();
            var outcome = await Task.WhenAny(lost.Task, cacheLock.RenewalStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));

            outcome.Should().BeSameAs(lost.Task);
            lease.IsLost.Should().BeTrue();

            // Drain the renewal loop before asserting: a post-loss provider call must not
            // be hidden by the lost signal winning the initial Task.WhenAny race.
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            cacheLock.RenewalCount.Should().Be(0,
                "the scheduler must observe the elapsed deadline before invoking the provider");
        }
        finally
        {
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Initial_renewal_waits_for_one_third_of_the_ttl_without_spinning()
    {
        var time = new ControlledTimeProvider { TimestampReadLimit = 64 };
        var cacheLock = new ScriptedLock(time, BlockRenewalUntilCancelledAsync);
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            time.LastTimerDueTime.Should().Be(TimeSpan.FromSeconds(1),
                "the first renewal must be scheduled for one third of the confirmed TTL");
            cacheLock.RenewalCount.Should().Be(0,
                "creating a lease must yield until its first renewal interval rather than renewing immediately");
            lease.IsLost.Should().BeFalse(
                "the renewal scheduler must wait instead of spinning through timestamp reads");
            time.TimestampReadBudgetExceeded.Should().BeFalse(
                "the scheduler must not burn its timestamp budget before the initial interval");
        }
        finally
        {
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Renewal_waits_for_the_next_interval_before_starting_another_provider_call()
    {
        var time = new ControlledTimeProvider();
        var initialTimerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineTimerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextRenewalTimerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRenewalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstRenewalToComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRenewalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var cacheLock = new ScriptedLock(
            time,
            async cancellationToken =>
            {
                var call = Interlocked.Increment(ref calls);
                if (call == 1)
                {
                    firstRenewalStarted.TrySetResult();
                    await allowFirstRenewalToComplete.Task.WaitAsync(cancellationToken);
                    return true;
                }

                if (call == 2)
                {
                    secondRenewalStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return true;
                }

                throw new InvalidOperationException("The renewal loop started an unexpected third provider call.");
            });

        time.ObserveNextTimerCreation(initialTimerCreated);
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            await initialTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            time.ObserveNextTimerCreation(deadlineTimerCreated);

            time.Advance(TimeSpan.FromSeconds(1));
            await time.FireDueTimersAsync();
            await firstRenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await deadlineTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

            time.ObserveNextTimerCreation(nextRenewalTimerCreated);
            allowFirstRenewalToComplete.TrySetResult();

            var nextAction = await Task.WhenAny(nextRenewalTimerCreated.Task, secondRenewalStarted.Task)
                .WaitAsync(TimeSpan.FromSeconds(5));
            nextAction.Should().BeSameAs(
                nextRenewalTimerCreated.Task,
                "a completed renewal must schedule the next interval before another provider call begins");
            time.LastTimerDueTime.Should().Be(TimeSpan.FromSeconds(1),
                "a three-second lease renews after one second, not one tick or immediately");

            time.Advance(TimeSpan.FromSeconds(1));
            await time.FireDueTimersAsync();
            await secondRenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cacheLock.RenewalCount.Should().Be(2);
            time.TimestampReadBudgetExceeded.Should().BeFalse(
                "the scheduler must wait between provider calls rather than poll the clock");
        }
        finally
        {
            allowFirstRenewalToComplete.TrySetResult();
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Stopping_renewal_without_release_leaves_the_backend_lease_to_expire()
    {
        var time = new ControlledTimeProvider();
        var cacheLock = new MemoryLock("dispatch-" + Guid.NewGuid().ToString("N"), time);
        var dispatchLease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "owner"))!;

        await dispatchLease.StopRenewingWithoutReleaseAsync();

        var beforeExpiry = await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "too-early");
        beforeExpiry.Should().BeNull("stopping renewal must not release the still-live backend lease");

        time.Advance(TimeSpan.FromSeconds(4));
        dispatchLease.IsLost.Should().BeFalse("stopping renewal without release leaves the inner lease terminal after its TTL elapses");
        dispatchLease.CancellationToken.IsCancellationRequested.Should().BeFalse(
            "stopping renewal is not a lease-loss notification");

        var next = await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "next-owner");

        next.Should().NotBeNull("a dispatch-time unique lock is only kept until its configured expiry unless a worker renews it");
        await next!.DisposeAsync();
    }

    [Fact]
    public async Task Release_that_is_not_confirmed_marks_the_lease_lost()
    {
        var time = new ControlledTimeProvider();
        var cacheLock = new ScriptedLock(
            time,
            BlockRenewalUntilCancelledAsync,
            release: _ => Task.FromResult(false));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        await lease.DisposeAsync();

        lease.IsLost.Should().BeTrue();
        lease.CancellationToken.IsCancellationRequested.Should().BeTrue();
        cacheLock.ReleaseCount.Should().Be(1);
    }

    [Fact]
    public async Task Renewal_exception_while_active_marks_the_lease_lost_and_preserves_the_cause()
    {
        var time = new ControlledTimeProvider();
        var renewalFailure = new IOException("renewal failed");
        var cacheLock = new ScriptedLock(time, _ => Task.FromException<bool>(renewalFailure));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var loopOutcome = await Task.WhenAny(
                lease.RenewalCompletion,
                Task.Delay(TimeSpan.FromMilliseconds(500)));
            loopOutcome.Should().BeSameAs(
                lease.RenewalCompletion,
                "a synchronous renewal exception must mark the lease lost and stop the renewal loop immediately");
            await lease.RenewalCompletion;

            lease.IsLost.Should().BeTrue();
            cacheLock.RenewalCount.Should().Be(1,
                "the provider must not be called again after a synchronous renewal exception");
            lease.CreateLostException(null).InnerException.Should().BeSameAs(renewalFailure);
            await lease.RenewalCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Action accessDisposedRenewalHandle = () => _ = cacheLock.RenewalToken.WaitHandle;
            accessDisposedRenewalHandle.Should().Throw<ObjectDisposedException>(
                "a completed failed renewal must dispose its linked cancellation source");
            time.TimestampReadBudgetExceeded.Should().BeFalse();
        }
        finally
        {
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Renewal_failure_stops_the_loop_and_disposal_releases_once()
    {
        var time = new ControlledTimeProvider();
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
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await lost.Task.WaitAsync(TimeSpan.FromSeconds(2));
            time.Advance(TimeSpan.FromSeconds(10));

            renewals.Should().Be(1);
            time.TimestampReadBudgetExceeded.Should().BeFalse();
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
        var time = new ControlledTimeProvider();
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
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var disposing = lease.DisposeAsync().AsTask();
            cacheLock.RenewalToken.IsCancellationRequested.Should().BeTrue();
            allowRenewalToThrow.TrySetResult();
            await disposing.WaitAsync(TimeSpan.FromSeconds(5));

            lease.IsLost.Should().BeFalse();
            lease.CancellationToken.IsCancellationRequested.Should().BeFalse();
            cacheLock.ReleaseCount.Should().Be(1);
            await WaitUntilAsync(() => IsCancellationSourceDisposed(cacheLock.RenewalToken));
            time.TimestampReadBudgetExceeded.Should().BeFalse();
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
        var time = new ControlledTimeProvider { TimestampReadLimit = 64 };
        var releaseFailure = new IOException("release failed");
        var renewalCalls = 0;
        var cacheLock = new ScriptedLock(
            time,
            cancellationToken =>
            {
                if (Interlocked.Increment(ref renewalCalls) == 1) return Task.FromResult(false);
                return BlockRenewalUntilCancelledAsync(cancellationToken);
            },
            release: _ => Task.FromException<bool>(releaseFailure));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await time.FireDueTimersAsync();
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
            renewalCalls.Should().Be(1);
        }
        finally
        {
            try
            {
                await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (IOException ex) when (ReferenceEquals(ex, releaseFailure))
            {
                // Disposal's owner-checked release failure is the behavior asserted above.
            }
        }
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
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await deadlineTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            time.Advance(TimeSpan.FromSeconds(2));
            renewalResult.TrySetResult(true);
            await WaitUntilAsync(() => lease.CancellationToken.IsCancellationRequested);
            await lease.RenewalCompletion.WaitAsync(TimeSpan.FromSeconds(5));

            lease.IsLost.Should().BeTrue();
            cacheLock.RenewalCount.Should().Be(1,
                "a renewal completing at the confirmed deadline must not be followed by another provider renewal");
            time.TimestampReadBudgetExceeded.Should().BeFalse(
                "deadline loss must be recorded before the renewal loop can spin");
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
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await deadlineTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var nextDelayCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            time.ObserveNextTimerCreation(nextDelayCreated);
            using var lostRegistration = lease.CancellationToken.Register(() => lost.TrySetResult());
            time.Advance(TimeSpan.FromHours(24));
            await time.FireDueTimersAsync();
            var outcome = await Task.WhenAny(nextDelayCreated.Task, lost.Task).WaitAsync(TimeSpan.FromSeconds(5));

            outcome.Should().BeSameAs(nextDelayCreated.Task);
            lease.IsLost.Should().BeFalse("the confirmed lease still has 24 hours remaining");
            cacheLock.RenewalToken.IsCancellationRequested.Should().BeFalse();
            time.TimestampReadBudgetExceeded.Should().BeFalse(
                "long-deadline chunking must yield instead of polling the clock");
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
            await time.FireDueTimersAsync();
            renewalCalls.Should().Be(0, "renewal must not start before one third of the TTL");

            time.Advance(TimeSpan.FromMilliseconds(1));
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            renewalCalls.Should().Be(1, "the renewal-start hook records the attempt before the start signal is published");
        }
        finally
        {
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Provider_cancellation_while_active_marks_the_lease_lost_and_preserves_the_cause()
    {
        var time = new ControlledTimeProvider();
        var renewalFailure = new OperationCanceledException("provider cancelled while the lease was active");
        var cacheLock = new ScriptedLock(time, _ => Task.FromException<bool>(renewalFailure));
        var lease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3)))!;

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await lease.RenewalCompletion.WaitAsync(TimeSpan.FromSeconds(5));

            lease.IsLost.Should().BeTrue(
                "provider cancellation without a stop request means the lease can no longer be proven held");
            lease.CancellationToken.IsCancellationRequested.Should().BeTrue();
            lease.CreateLostException(null).InnerException.Should().BeSameAs(renewalFailure);
            cacheLock.RenewalCount.Should().Be(1);
            IsCancellationSourceDisposed(cacheLock.RenewalToken).Should().BeTrue(
                "an active provider cancellation must dispose the linked renewal source");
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
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var loopOutcome = await Task.WhenAny(
                lease.RenewalCompletion,
                Task.Delay(TimeSpan.FromMilliseconds(500)));
            loopOutcome.Should().BeSameAs(
                lease.RenewalCompletion,
                "a synchronous provider exception must mark the lease lost and stop the renewal loop immediately");
            await lease.RenewalCompletion;

            lease.IsLost.Should().BeTrue();
            cacheLock.RenewalCount.Should().Be(1,
                "the provider must not be called again after a synchronous renewal exception");
            lease.CreateLostException(null).InnerException.Should().BeSameAs(renewalFailure);
            Action accessDisposedRenewalHandle = () => _ = cacheLock.RenewalToken.WaitHandle;
            accessDisposedRenewalHandle.Should().Throw<ObjectDisposedException>(
                "a synchronous provider failure must dispose its linked cancellation source");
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
            cancellationToken =>
            {
                if (Interlocked.Increment(ref renewalCalls) == 1) return firstRenewalResult.Task;
                secondRenewalStarted.TrySetResult();
                return BlockRenewalUntilCancelledAsync(cancellationToken);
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
            await time.FireDueTimersAsync();
            await cacheLock.RenewalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await deadlineTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // The first attempt began at t=1s. Complete it only after t=2s, when
            // the next renewal interval is already due. A missing lost-state guard
            // would therefore invoke the provider a second time without another delay.
            time.Advance(TimeSpan.FromSeconds(1));
            firstRenewalResult.TrySetResult(false);

            await WaitUntilAsync(() => lease.CancellationToken.IsCancellationRequested);

            // The loss transition must finish the renewal loop. If the loop continues,
            // the second provider call blocks until cancellation and this bounded wait fails.
            await lease.RenewalCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            secondRenewalStarted.Task.IsCompleted.Should().BeFalse(
                "a lost lease must stop renewal even when the next renewal interval is already due");
            renewalCalls.Should().Be(1);
            cacheLock.RenewalCount.Should().Be(1);
        }
        finally
        {
            firstRenewalResult.TrySetResult(false);
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static bool IsCancellationSourceDisposed(CancellationToken token)
    {
        try
        {
            _ = token.WaitHandle;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static async Task<bool> BlockRenewalUntilCancelledAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return true;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeoutDuration = null)
    {
        using var timeout = new CancellationTokenSource(timeoutDuration ?? TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }
    }
}
