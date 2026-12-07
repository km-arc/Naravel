using System.Diagnostics;
using Naravel.Cache.Redis;
using Naravel.Testing;
using StackExchange.Redis;

namespace Naravel.Cache.Tests;

public sealed class RedisLockCapabilityServerTests
{
    private static async Task WithLockAsync(Func<RedisLock, Task> scenario)
    {
        using var multiplexer = ConnectionMultiplexer.Connect(Environment.GetEnvironmentVariable("NARAVEL_TEST_REDIS")!);
        using var locks = new RedisLock(multiplexer, "naravel-test:" + Guid.NewGuid().ToString("N"), ownsConnection: false);
        await scenario(locks);
    }

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Same_owner_reacquire_keeps_the_fence_and_different_owner_is_rejected() => WithLockAsync(async locks =>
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
    public Task Fencing_token_increases_after_release() => WithLockAsync(async locks =>
    {
        var first = (await locks.AcquireAsync("job", TimeSpan.FromSeconds(30)))!;
        var firstFence = first.FencingToken;
        await first.DisposeAsync();

        var second = (await locks.AcquireAsync("job", TimeSpan.FromSeconds(30)))!;
        second.FencingToken!.Value.Should().BeGreaterThan(firstFence!.Value);
        await second.DisposeAsync();
    });

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Automatic_renewal_keeps_the_lock_past_the_original_ttl() => WithLockAsync(async locks =>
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
    public Task Old_owner_cannot_renew_or_release_the_replacement_lease() => WithLockAsync(async locks =>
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
