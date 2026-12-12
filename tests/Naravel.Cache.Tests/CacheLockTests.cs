using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Time.Testing;
using Naravel.Cache.Abstractions;
using Naravel.Cache.Locks;

namespace Naravel.Cache.Tests;

public sealed class CacheLockTests
{
    [Fact]
    public async Task Fencing_tokens_increase_after_release_and_expiry()
    {
        var time = new FakeTimeProvider();
        var cacheLock = new MemoryLock("fence-" + Guid.NewGuid().ToString("N"), time);

        var first = (await cacheLock.AcquireAsync("resource", TimeSpan.FromSeconds(5)))!;
        await first.DisposeAsync();
        var second = (await cacheLock.AcquireAsync("resource", TimeSpan.FromSeconds(5)))!;
        second.FencingToken!.Value.Should().BeGreaterThan(first.FencingToken!.Value);
        await second.DisposeAsync();

        var expiring = (await cacheLock.AcquireAsync("expiring", TimeSpan.FromSeconds(1)))!;
        await expiring.StopRenewingWithoutReleaseAsync();
        time.Advance(TimeSpan.FromSeconds(2));
        var afterExpiry = (await cacheLock.AcquireAsync("expiring", TimeSpan.FromSeconds(5)))!;
        afterExpiry.FencingToken!.Value.Should().BeGreaterThan(expiring.FencingToken!.Value);
        await expiring.DisposeAsync();
        await afterExpiry.DisposeAsync();
    }

    [Fact]
    public async Task Memory_fencing_counter_does_not_reset_when_the_provider_is_recreated()
    {
        var time = new FakeTimeProvider();
        var prefix = "persistent-counter-" + Guid.NewGuid().ToString("N");
        var firstLock = new MemoryLock(prefix, time);
        var first = (await firstLock.AcquireAsync("resource", TimeSpan.FromSeconds(5)))!;
        await first.DisposeAsync();

        var secondLock = new MemoryLock(prefix, time);
        var second = (await secondLock.AcquireAsync("resource", TimeSpan.FromSeconds(5)))!;

        second.FencingToken.Should().BeGreaterThan(first.FencingToken!.Value);
        first.FencingGuarantee.Should().Be(FencingGuarantee.MonotonicWithinProcess);
        second.FencingGuarantee.Should().Be(FencingGuarantee.MonotonicWithinProcess);
        await second.DisposeAsync();
    }

    [Fact]
    public async Task Same_owner_reacquire_after_expiry_uses_a_higher_fencing_token()
    {
        var time = new FakeTimeProvider();
        var cacheLock = new MemoryLock("expired-same-owner-" + Guid.NewGuid().ToString("N"), time);
        var original = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(2), "stable-owner"))!;
        await original.StopRenewingWithoutReleaseAsync();

        time.Advance(TimeSpan.FromSeconds(2));
        var reacquired = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(5), "stable-owner"))!;

        reacquired.OwnerToken.Should().NotBe(original.OwnerToken);
        reacquired.FencingToken.Should().BeGreaterThan(original.FencingToken!.Value);
        (await cacheLock.ReleaseAsync("job", original.OwnerToken)).Should().BeFalse();
        (await cacheLock.RenewAsync("job", original.OwnerToken, TimeSpan.FromSeconds(5))).Should().BeFalse();
        (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(5), "competitor")).Should().BeNull();
        await original.DisposeAsync();
        await reacquired.DisposeAsync();
    }

    [Fact]
    public async Task A_same_owner_reacquire_is_idempotent_and_a_different_owner_is_rejected()
    {
        var cacheLock = new MemoryLock("idempotent-" + Guid.NewGuid().ToString("N"));
        var original = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(30), "owner-1"))!;

        var repeated = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(30), "owner-1"))!;
        var different = await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(30), "owner-2");

        repeated.OwnerToken.Should().Be(original.OwnerToken);
        repeated.FencingToken.Should().Be(original.FencingToken);
        different.Should().BeNull();
        await original.DisposeAsync();
        await repeated.DisposeAsync();
    }

    [Fact]
    public async Task A_stale_owner_cannot_release_or_renew_a_new_owners_lock()
    {
        var time = new FakeTimeProvider();
        var cacheLock = new MemoryLock("stale-" + Guid.NewGuid().ToString("N"), time);
        var stale = (await cacheLock.AcquireAsync("job", TimeSpan.FromMilliseconds(20), "stale"))!;
        await stale.StopRenewingWithoutReleaseAsync();
        time.Advance(TimeSpan.FromMilliseconds(60));
        var current = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(30), "current"))!;

        (await cacheLock.ReleaseAsync("job", stale.OwnerToken)).Should().BeFalse();
        (await cacheLock.RenewAsync("job", stale.OwnerToken, TimeSpan.FromSeconds(30))).Should().BeFalse();
        var stillCurrent = await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(30), "third");

        stillCurrent.Should().BeNull();
        current.FencingToken!.Value.Should().BeGreaterThan(stale.FencingToken!.Value);
        await stale.DisposeAsync();
        await current.DisposeAsync();
    }

    [Fact]
    public async Task A_fencing_resource_rejects_a_stale_token()
    {
        var cacheLock = new MemoryLock("resource-" + Guid.NewGuid().ToString("N"));
        var first = (await cacheLock.AcquireAsync("invoice", TimeSpan.FromSeconds(10)))!;
        var resource = new FencedResource();
        resource.TryWrite(first.FencingToken!.Value).Should().BeTrue();
        await first.DisposeAsync();

        var second = (await cacheLock.AcquireAsync("invoice", TimeSpan.FromSeconds(10)))!;
        resource.TryWrite(second.FencingToken!.Value).Should().BeTrue();
        resource.TryWrite(first.FencingToken.Value).Should().BeFalse();
        await second.DisposeAsync();
    }

    [Fact]
    public async Task Cancellation_does_not_fence_an_already_started_write()
    {
        var time = new FakeTimeProvider();
        var cacheLock = new MemoryLock("cancel-is-not-fencing-" + Guid.NewGuid().ToString("N"), time);
        var resource = new FencedResource();
        var stale = (await cacheLock.AcquireAsync("invoice", TimeSpan.FromSeconds(3), "owner-a"))!;
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleWrite = Task.Run(async () =>
        {
            writeStarted.TrySetResult();
            await allowWrite.Task;
            return resource.TryWrite(stale.FencingToken!.Value);
        });
        await writeStarted.Task;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lostRegistration = stale.CancellationToken.Register(() => lost.TrySetResult());

        (await cacheLock.ReleaseAsync("invoice", stale.OwnerToken)).Should().BeTrue();
        time.Advance(TimeSpan.FromSeconds(1));
        await lost.Task;
        stale.CancellationToken.IsCancellationRequested.Should().BeTrue();
        var current = (await cacheLock.AcquireAsync("invoice", TimeSpan.FromSeconds(3), "owner-b"))!;
        resource.TryWrite(current.FencingToken!.Value).Should().BeTrue();

        allowWrite.TrySetResult();
        (await staleWrite).Should().BeFalse("the protected resource, not cancellation, rejects stale work");
        await stale.DisposeAsync();
        await current.DisposeAsync();
    }

    [Fact]
    public async Task One_hundred_contending_callbacks_never_overlap()
    {
        var cacheLock = new MemoryLock("contention-" + Guid.NewGuid().ToString("N"));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = 100;
        var active = 0;
        var maximum = 0;

        var attempts = Enumerable.Range(0, 100).Select(async _ =>
        {
            if (Interlocked.Decrement(ref waiting) == 0) ready.TrySetResult();
            await start.Task;
            return await cacheLock.TryRunAsync("hot", TimeSpan.FromMinutes(1), async _ =>
            {
                var nowActive = Interlocked.Increment(ref active);
                Interlocked.Exchange(ref maximum, Math.Max(maximum, nowActive));
                entered.TrySetResult();
                await release.Task;
                Interlocked.Decrement(ref active);
            });
        }).ToArray();

        await ready.Task;
        start.TrySetResult();
        await entered.Task;
        release.TrySetResult();
        var outcomes = await Task.WhenAll(attempts);

        outcomes.Count(result => result).Should().Be(1);
        maximum.Should().Be(1);
    }

    [Fact]
    public async Task Concurrent_stale_operations_never_change_a_new_owner_lease()
    {
        var time = new FakeTimeProvider();
        var cacheLock = new MemoryLock("hammer-" + Guid.NewGuid().ToString("N"), time);
        var old = (await cacheLock.AcquireAsync("hot", TimeSpan.FromMilliseconds(20), "old"))!;
        await old.StopRenewingWithoutReleaseAsync();
        time.Advance(TimeSpan.FromMilliseconds(60));
        var current = (await cacheLock.AcquireAsync("hot", TimeSpan.FromSeconds(30), "new"))!;

        await Task.WhenAll(Enumerable.Range(0, 100).Select(async _ =>
        {
            (await cacheLock.ReleaseAsync("hot", old.OwnerToken)).Should().BeFalse();
            (await cacheLock.RenewAsync("hot", old.OwnerToken, TimeSpan.FromSeconds(30))).Should().BeFalse();
        }));

        (await cacheLock.AcquireAsync("hot", TimeSpan.FromSeconds(30), "third")).Should().BeNull();
        await old.DisposeAsync();
        await current.DisposeAsync();
    }

    [Fact]
    public async Task Try_run_releases_the_lease_when_the_callback_fails()
    {
        var cacheLock = new MemoryLock("callback-" + Guid.NewGuid().ToString("N"));

        var act = () => cacheLock.TryRunAsync("failing", TimeSpan.FromSeconds(5), () => throw new InvalidOperationException("expected"));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("expected");
        var acquired = await cacheLock.AcquireAsync("failing", TimeSpan.FromSeconds(5));
        acquired.Should().NotBeNull();
        await acquired!.DisposeAsync();
    }

    [Fact]
    public async Task Lock_metrics_and_spans_cover_acquire_renew_release_and_failure_without_lock_names()
    {
        var measurements = new List<string>();
        var activities = new List<Activity>();
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == "naravel.cache.lock.operations")
                    listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            measurements.Add(tags.ToArray().Single(tag => tag.Key == "naravel.cache.outcome").Value!.ToString()!));
        meterListener.Start();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Naravel.Cache",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activities.Add
        };
        ActivitySource.AddActivityListener(activityListener);

        var cacheLock = new MemoryLock("telemetry-" + Guid.NewGuid().ToString("N"));
        var lease = (await cacheLock.AcquireAsync("secret-lock-name", TimeSpan.FromSeconds(5)))!;
        (await cacheLock.RenewAsync("secret-lock-name", lease.OwnerToken, TimeSpan.FromSeconds(5))).Should().BeTrue();
        (await cacheLock.ReleaseAsync("secret-lock-name", "not-owner")).Should().BeFalse();
        await lease.DisposeAsync();

        measurements.Should().Contain(new[] { "acquired", "renewed", "not-owner", "released" });
        activities.Select(activity => activity.OperationName).Should().Contain(new[]
        {
            "cache.lock.acquire",
            "cache.lock.renew",
            "cache.lock.release"
        });
        activities.SelectMany(activity => activity.TagObjects).Select(tag => tag.Value)
            .Should().NotContain("secret-lock-name");
    }

    private sealed class FencedResource
    {
        private long _lastSeen;

        public bool TryWrite(long fencingToken)
        {
            while (true)
            {
                var previous = Volatile.Read(ref _lastSeen);
                if (fencingToken <= previous) return false;
                if (Interlocked.CompareExchange(ref _lastSeen, fencingToken, previous) == previous) return true;
            }
        }
    }
}
