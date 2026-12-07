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
