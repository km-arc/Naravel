using System.Diagnostics;
using Naravel.Cache.Redis;
using Naravel.Testing;
using StackExchange.Redis;

namespace Naravel.Cache.Tests;

public sealed class RedisLockCapabilityServerTests
{
    private static async Task WithLockAsync(Func<RedisLock, IConnectionMultiplexer, Task> scenario)
    {
        using var multiplexer = ConnectionMultiplexer.Connect(Environment.GetEnvironmentVariable("NARAVEL_TEST_REDIS")!);
        using var locks = new RedisLock(multiplexer, "naravel-test:" + Guid.NewGuid().ToString("N"), ownsConnection: false);
        await scenario(locks, multiplexer);
    }

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Same_owner_reacquire_keeps_the_fence_and_different_owner_is_rejected() => WithLockAsync(async (locks, _) =>
    {
        var first = (await locks.AcquireAsync("job", TimeSpan.FromSeconds(30), "owner-1"))!;
        var repeated = (await locks.AcquireAsync("job", TimeSpan.FromSeconds(30), "owner-1"))!;
        var different = await locks.AcquireAsync("job", TimeSpan.FromSeconds(30), "owner-2");

        repeated.FencingToken.Should().Be(first.FencingToken);
        repeated.OwnerToken.Should().Be(first.OwnerToken);
        different.Should().BeNull();
        await first.DisposeAsync();
        await repeated.DisposeAsync();
    });

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Fencing_token_increases_after_release() => WithLockAsync(async (locks, _) =>
    {
        var first = (await locks.AcquireAsync("job", TimeSpan.FromSeconds(30)))!;
        var firstFence = first.FencingToken;
        await first.DisposeAsync();

        var second = (await locks.AcquireAsync("job", TimeSpan.FromSeconds(30)))!;
        second.FencingToken!.Value.Should().BeGreaterThan(firstFence!.Value);
        await second.DisposeAsync();
    });

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Same_owner_reacquire_after_lease_deletion_uses_a_higher_persistent_fence() => WithLockAsync(async (locks, multiplexer) =>
    {
        var first = (await locks.AcquireAsync("expire-delete", TimeSpan.FromMinutes(5), "stable-owner"))!;
        var keys = locks.GetKeys("expire-delete");
        var database = multiplexer.GetDatabase();
        await database.KeyDeleteAsync(keys.Lease);

        var repeated = (await locks.AcquireAsync("expire-delete", TimeSpan.FromMinutes(5), "stable-owner"))!;

        repeated.OwnerToken.Should().NotBe(first.OwnerToken);
        repeated.FencingToken.Should().BeGreaterThan(first.FencingToken!.Value);
        repeated.FencingGuarantee.Should().Be(Naravel.Cache.Abstractions.FencingGuarantee.MonotonicWhileCounterPersists);
        repeated.SupportsFencing.Should().BeTrue();
        (await locks.RenewAsync("expire-delete", first.OwnerToken, TimeSpan.FromMinutes(5))).Should().BeFalse();
        (await locks.ReleaseAsync("expire-delete", first.OwnerToken)).Should().BeFalse();
        (await locks.AcquireAsync("expire-delete", TimeSpan.FromMinutes(5), "competitor")).Should().BeNull();
        await first.DisposeAsync();
        await repeated.DisposeAsync();
    });

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Legacy_lease_without_generation_token_fails_explicitly_until_expiry() => WithLockAsync(async (locks, multiplexer) =>
    {
        var keys = locks.GetKeys("legacy-generation");
        var database = multiplexer.GetDatabase();
        await database.HashSetAsync(keys.Lease, new HashEntry[]
        {
            new("owner", "stable-owner"),
            new("fence", "7"),
        });
        await database.KeyExpireAsync(keys.Lease, TimeSpan.FromMinutes(5));

        var act = () => locks.AcquireAsync("legacy-generation", TimeSpan.FromMinutes(5), "stable-owner");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*legacy lease without a generation token*");
        (await database.KeyExistsAsync(keys.Lease)).Should().BeTrue("the old holder's lease is not modified");
    });

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Deleted_or_lowered_fence_can_repeat_or_decrease_and_remains_not_failover_safe() => WithLockAsync(async (locks, multiplexer) =>
    {
        var name = "rollback-" + Guid.NewGuid().ToString("N");
        var first = (await locks.AcquireAsync(name, TimeSpan.FromMinutes(5), "first"))!;
        var firstFence = first.FencingToken!.Value;
        var keys = locks.GetKeys(name);
        var database = multiplexer.GetDatabase();
        await first.DisposeAsync();

        var second = (await locks.AcquireAsync(name, TimeSpan.FromMinutes(5), "second"))!;
        var secondFence = second.FencingToken!.Value;
        secondFence.Should().BeGreaterThan(firstFence);
        await second.DisposeAsync();

        await database.StringSetAsync(keys.Counter, firstFence);
        var lowered = (await locks.AcquireAsync(name, TimeSpan.FromMinutes(5), "lowered"))!;
        lowered.FencingToken.Should().Be(secondFence, "rolling the counter back can repeat an earlier fencing token");
        lowered.FencingGuarantee.Should().Be(Naravel.Cache.Abstractions.FencingGuarantee.MonotonicWhileCounterPersists);
        await lowered.DisposeAsync();

        await database.KeyDeleteAsync(keys.Counter);
        var reset = (await locks.AcquireAsync(name, TimeSpan.FromMinutes(5), "third"))!;
        reset.FencingToken.Should().BeLessThan(secondFence);
        reset.FencingGuarantee.Should().Be(Naravel.Cache.Abstractions.FencingGuarantee.MonotonicWhileCounterPersists);
        await reset.DisposeAsync();
    });

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Automatic_renewal_keeps_the_lock_past_the_original_ttl() => WithLockAsync(async (locks, _) =>
    {
        var lease = (await locks.AcquireAsync("job", TimeSpan.FromSeconds(1)))!;
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromMilliseconds(1300))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }

        var other = await locks.AcquireAsync("job", TimeSpan.FromSeconds(10), "other-owner");
        other.Should().BeNull("the lease is renewed beyond its original one-second TTL");
        await lease.DisposeAsync();
    });

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Old_owner_cannot_renew_or_release_the_replacement_lease() => WithLockAsync(async (locks, _) =>
    {
        var stale = (await locks.AcquireAsync("job", TimeSpan.FromMilliseconds(150), "stale"))!;
        await stale.StopRenewingWithoutReleaseAsync();
        await WaitUntilAsync(() => locks.AcquireAsync("job", TimeSpan.FromSeconds(30), "current"));
        var current = (await locks.AcquireAsync("job", TimeSpan.FromSeconds(30), "current"))!;

        (await locks.RenewAsync("job", stale.OwnerToken, TimeSpan.FromSeconds(30))).Should().BeFalse();
        (await locks.ReleaseAsync("job", stale.OwnerToken)).Should().BeFalse();
        (await locks.AcquireAsync("job", TimeSpan.FromSeconds(30), "third")).Should().BeNull();
        await current.DisposeAsync();
    });

    [Fact]
    public void Redis_lock_and_counter_share_one_hash_tag()
    {
        var (lease, counter) = RedisLock.GetKeys("key-layout:lock:v2:", "customer:42");
        var leaseTag = HashTag(lease.ToString());
        var counterTag = HashTag(counter.ToString());

        leaseTag.Should().NotBeNullOrWhiteSpace();
        counterTag.Should().Be(leaseTag);
        lease.ToString().Should().EndWith(":lease");
        counter.ToString().Should().EndWith(":fence");
    }

    private static string? HashTag(string key)
    {
        var start = key.IndexOf('{');
        var end = key.IndexOf('}', start + 1);
        return start >= 0 && end > start + 1 ? key[(start + 1)..end] : null;
    }

    private static async Task WaitUntilAsync(Func<Task<Naravel.Cache.CacheLockLease?>> acquire)
    {
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(5))
        {
            var lease = await acquire();
            if (lease is not null)
            {
                await lease.DisposeAsync();
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }

        throw new TimeoutException("The Redis lock did not expire within the test timeout.");
    }
}
