using Microsoft.Extensions.Options;
using Naravel.Cache;
using Naravel.Cache.Abstractions;
using Naravel.Queue.Batching;

namespace Naravel.Queue.Coordination;

internal sealed class CacheBatchDispatchLock(
    ICacheLock cacheLock,
    IOptions<BatchReconcilerOptions> options) : IBatchDispatchLock
{
    public async Task<IBatchDispatchLease?> TryAcquireAsync(string batchId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        var ownerToken = Guid.NewGuid().ToString("N");
        var lease = await cacheLock.AcquireAsync(
            $"naravel:queue:batch:{batchId}",
            options.Value.LockLeaseDuration,
            ownerToken,
            requireFencing: cacheLock.SupportsFencing,
            cancellationToken);
        return lease is null ? null : new Lease(lease);
    }

    private sealed class Lease(CacheLockLease lease) : IBatchDispatchLease
    {
        public string OwnerToken => lease.OwnerToken;
        public long? FencingToken => lease.FencingToken;
        public CancellationToken CancellationToken => lease.CancellationToken;
        public ValueTask DisposeAsync() => lease.DisposeAsync();
    }
}
