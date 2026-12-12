using System.Collections.Concurrent;
using Naravel.Cache;
using Naravel.Cache.Abstractions;
using Naravel.Queue.Dispatch;

namespace Naravel.Queue.Coordination;

/// <summary>Implements unique-job ownership directly with the cache lock's owner token.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the cache lock used by unique queued jobs.</para>
/// <para><b>Why it exists:</b> the queued envelope carries the exact opaque token needed to release its unique lock, without a second metadata key.</para>
/// <para><b>What was intentionally not ported:</b> ownership is not inferred from a job type or payload; only the persisted opaque token is used.</para>
/// </remarks>
internal sealed class CacheUniqueJobGate(ICacheLock locks) : IUniqueJobGate
{
    private sealed class LeaseEntry(string lockName, CacheLockLease lease)
    {
        public string LockName { get; } = lockName;
        public CacheLockLease Lease { get; } = lease;
    }

    private readonly ConcurrentDictionary<string, LeaseEntry> _leases = new(StringComparer.Ordinal);

    public async Task<string?> TryAcquireForDispatchAsync(
        string key,
        string ownerToken,
        TimeSpan ttl,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerToken);
        if (ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl), "The unique lock lifetime must be positive.");

        var lockName = CoordinationKeys.Unique(key);
        var lease = await locks.AcquireAsync(
            lockName,
            ttl,
            ownerToken,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (lease is null) return null;

        await lease.StopRenewingWithoutReleaseAsync().ConfigureAwait(false);
        return lease.OwnerToken;
    }

    public async Task<bool> TryAcquireAsync(
        string key,
        string ownerToken,
        TimeSpan ttl,
        bool renewWhileHeld,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerToken);
        if (ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl), "The unique lock lifetime must be positive.");

        var lockName = CoordinationKeys.Unique(key);
        if (renewWhileHeld
            && _leases.TryGetValue(ownerToken, out var existing)
            && string.Equals(existing.LockName, lockName, StringComparison.Ordinal)
            && !existing.Lease.IsLost)
            return true;

        var lease = await locks.AcquireAsync(
            lockName,
            ttl,
            ownerToken,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (lease is null) return false;

        if (!renewWhileHeld)
        {
            await lease.StopRenewingWithoutReleaseAsync().ConfigureAwait(false);
            return true;
        }

        var entry = new LeaseEntry(lockName, lease);
        if (!_leases.TryAdd(ownerToken, entry))
        {
            await lease.StopRenewingWithoutReleaseAsync().ConfigureAwait(false);
            return _leases.TryGetValue(ownerToken, out existing)
                && string.Equals(existing.LockName, lockName, StringComparison.Ordinal)
                && !existing.Lease.IsLost;
        }

        _ = lease.CancellationToken.Register(() =>
            _leases.TryRemove(new KeyValuePair<string, LeaseEntry>(ownerToken, entry)));
        return true;
    }

    public async Task ReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken)
        => _ = await TryReleaseAsync(key, ownerToken, cancellationToken).ConfigureAwait(false);

    public async Task<bool> TryReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerToken);
        cancellationToken.ThrowIfCancellationRequested();

        var lockName = CoordinationKeys.Unique(key);
        if (_leases.TryGetValue(ownerToken, out var entry)
            && string.Equals(entry.LockName, lockName, StringComparison.Ordinal)
            && _leases.TryRemove(new KeyValuePair<string, LeaseEntry>(ownerToken, entry)))
        {
            await entry.Lease.DisposeAsync().ConfigureAwait(false);
            return !entry.Lease.IsLost;
        }

        return await locks.ReleaseAsync(lockName, ownerToken, cancellationToken).ConfigureAwait(false);
    }
}
