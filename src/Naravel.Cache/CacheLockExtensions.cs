using System.Runtime.ExceptionServices;
using Naravel.Cache.Abstractions;

namespace Naravel.Cache;

/// <summary>Convenience operations for token-owned cache locks.</summary>
public static class CacheLockExtensions
{
    /// <summary>Attempts to acquire a lock immediately and runs the callback only when acquired.</summary>
    public static Task<bool> TryRunAsync(
        this ICacheLock cacheLock,
        string name,
        TimeSpan ttl,
        Func<Task> callback,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return cacheLock.TryRunAsync(name, ttl, _ => callback(), cancellationToken);
    }

    /// <summary>Waits for a lock, runs the cancellable callback, and releases the lock when the callback finishes.</summary>
    /// <param name="cacheLock">The lock provider.</param>
    /// <param name="name">The lock name.</param>
    /// <param name="ttl">The lease duration; the lease renews until disposed or lost.</param>
    /// <param name="wait">The maximum time to wait for the lock.</param>
    /// <param name="callback">The work run while holding the lease.</param>
    /// <param name="cancellationToken">Cancels waiting and the callback.</param>
    /// <param name="timeProvider">The clock used for waiting; defaults to <see cref="TimeProvider.System"/>.</param>
    public static Task<bool> BlockAsync(
        this ICacheLock cacheLock,
        string name,
        TimeSpan ttl,
        TimeSpan wait,
        Func<Task> callback,
        CancellationToken cancellationToken = default,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return cacheLock.BlockAsync(name, ttl, wait, _ => callback(), cancellationToken, timeProvider);
    }

    /// <summary>Waits for a lock, runs cancellable work, and releases the lock when the callback finishes.</summary>
    /// <param name="cacheLock">The lock provider.</param>
    /// <param name="name">The lock name.</param>
    /// <param name="ttl">The lease duration; the lease renews until disposed or lost.</param>
    /// <param name="wait">The maximum time to wait for the lock.</param>
    /// <param name="callback">The work; its token is cancelled if caller cancellation or lease loss occurs.</param>
    /// <param name="cancellationToken">Cancels waiting and the callback.</param>
    /// <param name="timeProvider">The clock used for waiting; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <returns><see langword="true"/> if the callback ran, otherwise <see langword="false"/>.</returns>
    public static Task<bool> BlockAsync(
        this ICacheLock cacheLock,
        string name,
        TimeSpan ttl,
        TimeSpan wait,
        Func<CancellationToken, Task> callback,
        CancellationToken cancellationToken = default,
        TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero);
        return RunWithLeaseAsync(cacheLock, name, ttl, wait, callback, cancellationToken, timeProvider ?? TimeProvider.System);
    }

    /// <summary>Runs cancellable work only when the lock can be acquired immediately.</summary>
    public static async Task<bool> TryRunAsync(
        this ICacheLock cacheLock,
        string name,
        TimeSpan ttl,
        Func<CancellationToken, Task> callback,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cacheLock);
        ArgumentNullException.ThrowIfNull(callback);
        ValidateNameAndTtl(name, ttl);
        var lease = await cacheLock.AcquireAsync(name, ttl, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (lease is null) return false;
        await RunWithLeaseAsync(lease, callback, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task<bool> RunWithLeaseAsync(
        ICacheLock cacheLock,
        string name,
        TimeSpan ttl,
        TimeSpan wait,
        Func<CancellationToken, Task> callback,
        CancellationToken cancellationToken,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(cacheLock);
        ArgumentNullException.ThrowIfNull(callback);
        ValidateNameAndTtl(name, ttl);

        var startedWaiting = timeProvider.GetTimestamp();
        CacheLockLease? lease;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lease = await cacheLock.AcquireAsync(name, ttl, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (lease is not null) break;

            var remaining = wait - timeProvider.GetElapsedTime(startedWaiting);
            if (remaining <= TimeSpan.Zero) return false;
            var pause = TimeSpan.FromMilliseconds(150);
            await Task.Delay(remaining < pause ? remaining : pause, timeProvider, cancellationToken).ConfigureAwait(false);
        }

        await RunWithLeaseAsync(lease, callback, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task RunWithLeaseAsync(
        CacheLockLease lease,
        Func<CancellationToken, Task> callback,
        CancellationToken cancellationToken)
    {
        if (lease.IsLost)
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw lease.CreateLostException(null);
        }

        using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.CancellationToken);
        ExceptionDispatchInfo? failure = null;
        try
        {
            await callback(work.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = ExceptionDispatchInfo.Capture(exception);
        }

        var lost = lease.IsLost;
        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch when (failure is not null || lost)
        {
        }

        lost |= lease.IsLost;
        if (failure is not null)
        {
            if (lost && failure.SourceException is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw lease.CreateLostException(failure.SourceException);
            failure.Throw();
        }

        if (lost) throw lease.CreateLostException(null);
    }

    private static void ValidateNameAndTtl(string name, TimeSpan ttl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
    }
}
