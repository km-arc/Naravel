namespace Naravel.Queue.Batching;

internal sealed class LocalBatchDispatchLock : IBatchDispatchLock
{
    private readonly SemaphoreSlim[] _stripes = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public Task<IBatchDispatchLease?> TryAcquireAsync(string batchId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        cancellationToken.ThrowIfCancellationRequested();
        var semaphore = _stripes[(StringComparer.Ordinal.GetHashCode(batchId) & int.MaxValue) % _stripes.Length];
        if (!semaphore.Wait(0)) return Task.FromResult<IBatchDispatchLease?>(null);
        return Task.FromResult<IBatchDispatchLease?>(new Lease(semaphore));
    }

    private sealed class Lease(SemaphoreSlim semaphore) : IBatchDispatchLease
    {
        private int _disposed;

        public string OwnerToken { get; } = Guid.NewGuid().ToString("N");
        public long? FencingToken => null;
        public CancellationToken CancellationToken => CancellationToken.None;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) semaphore.Release();
            return ValueTask.CompletedTask;
        }
    }
}
