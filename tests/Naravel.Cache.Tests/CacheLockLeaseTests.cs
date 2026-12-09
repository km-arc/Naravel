using Microsoft.Extensions.Time.Testing;
using Naravel.Cache;
using Naravel.Cache.Abstractions;
using Naravel.Cache.Locks;

namespace Naravel.Cache.Tests;

public sealed class CacheLockLeaseTests
{
    private sealed class RenewalCountingLock(MemoryLock inner, TimeProvider timeProvider) : ICacheLock
    {
        private int _renewals;
        private readonly SemaphoreSlim _renewalSignal = new(0);

        public int Renewals => Volatile.Read(ref _renewals);

        public bool IsShared => false;

        public bool SupportsFencing => true;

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

        for (var renewal = 1; renewal <= 5; renewal++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await cacheLock.WaitForRenewalAsync(renewal, timeout.Token);
        }

        lease.IsLost.Should().BeFalse();
        var competitor = await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "competitor");
        competitor.Should().BeNull("automatic renewal keeps the original owner through the initial TTL");
        await lease.DisposeAsync();
        var released = await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "competitor");
        released.Should().NotBeNull();
        await released!.DisposeAsync();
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
    public async Task Stopping_renewal_without_release_leaves_the_backend_lease_to_expire()
    {
        var time = new FakeTimeProvider();
        var cacheLock = new MemoryLock("dispatch-" + Guid.NewGuid().ToString("N"), time);
        var dispatchLease = (await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "owner"))!;

        await dispatchLease.StopRenewingWithoutReleaseAsync();
        time.Advance(TimeSpan.FromSeconds(4));
        var next = await cacheLock.AcquireAsync("job", TimeSpan.FromSeconds(3), "next-owner");

        next.Should().NotBeNull("a dispatch-time unique lock is only kept until its configured expiry unless a worker renews it");
        await next!.DisposeAsync();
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
