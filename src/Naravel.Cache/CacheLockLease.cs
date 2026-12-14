using Naravel.Cache.Abstractions;

namespace Naravel.Cache;

/// <summary>A held lock whose lease is renewed in the background until it is disposed or lost.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the held lease returned by <c>Cache::lock()</c>.</para>
/// <para><b>Why it exists:</b> it exposes owner and fencing identities and signals when ownership can no longer be proven.</para>
/// <para><b>What was intentionally not ported:</b> cancellation is not fencing; a protected resource must enforce the fencing token itself.</para>
/// </remarks>
public sealed class CacheLockLease : IAsyncDisposable
{
    private const string NotOwnerReason = "the provider reports that this owner no longer holds the lock";
    private const string RenewalFailedReason = "the lease could not be renewed before its confirmed deadline";
    private const string EndedReason = "the lease ended before it could be renewed";

    private static readonly TimeSpan LongestDelay = TimeSpan.FromHours(24);

    private readonly ICacheLock _cacheLock;
    private readonly string _name;
    private readonly TimeProvider _time;
    private readonly TimeSpan _ttl;
    private readonly long _renewIntervalTicks;
    private readonly long _origin;
    private readonly CancellationTokenSource _lostSource = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private bool _releaseOnDispose = true;
    private long _leaseEnd;
    private int _lost;
    private int _disposed;
    private string? _lossReason;
    private Exception? _renewalError;
    private Task _renewal = Task.CompletedTask;

    private CacheLockLease(
        ICacheLock cacheLock,
        string name,
        string ownerToken,
        long? fencingToken,
        TimeSpan ttl,
        TimeProvider timeProvider,
        long acquisitionTimestamp)
    {
        _cacheLock = cacheLock;
        _name = name;
        OwnerToken = ownerToken;
        FencingToken = fencingToken;
        FencingGuarantee = cacheLock.FencingGuarantee;
        _ttl = ttl;
        _time = timeProvider;
        _origin = acquisitionTimestamp;
        _renewIntervalTicks = Math.Max(1, ttl.Ticks / 3);
        _leaseEnd = ttl.Ticks;
    }

    /// <summary>The opaque, generation-specific token required to renew or release this lease. Do not log or expose it.</summary>
    public string OwnerToken { get; }

    /// <summary>The fencing token issued by a fencing-capable provider; otherwise null.</summary>
    public long? FencingToken { get; }

    /// <summary>The provider's guarantee for the monotonicity of <see cref="FencingToken"/>.</summary>
    public FencingGuarantee FencingGuarantee { get; }

    /// <summary>Compatibility capability true when this lease has a non-<see cref="FencingGuarantee.None"/> guarantee.</summary>
    public bool SupportsFencing => FencingGuarantee != FencingGuarantee.None;

    /// <summary>A cooperative token cancelled when renewal fails or ownership is lost.</summary>
    public CancellationToken CancellationToken => _lostSource.Token;

    /// <summary>Whether the lease can no longer be proven held. Once true, it remains true.</summary>
    public bool IsLost
    {
        get
        {
            if (Volatile.Read(ref _lost) != 0) return true;
            if (Volatile.Read(ref _disposed) != 0) return false;
            var leaseEnd = Volatile.Read(ref _leaseEnd);
            var elapsed = Elapsed();
            if (elapsed < leaseEnd) return false;
            return MarkLost(DeadlineLossReason());
        }
    }

    internal static CacheLockLease Create(
        ICacheLock cacheLock,
        string name,
        string ownerToken,
        long? fencingToken,
        TimeSpan ttl,
        TimeProvider timeProvider,
        long acquisitionTimestamp)
    {
        var lease = new CacheLockLease(cacheLock, name, ownerToken, fencingToken, ttl, timeProvider, acquisitionTimestamp);
        lease._renewal = lease.RenewAsync();
        return lease;
    }

    /// <summary>Stops renewal and releases the lock when this owner still holds it.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            if (_disposeTask is not null) return new ValueTask(_disposeTask);

            _ = IsLost;
            lock (_gate) Volatile.Write(ref _disposed, 1);
            _disposeTask = DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    internal ValueTask StopRenewingWithoutReleaseAsync()
    {
        lock (_disposeGate)
        {
            if (_disposeTask is not null) return new ValueTask(_disposeTask);

            _ = IsLost;
            _releaseOnDispose = false;
            lock (_gate) Volatile.Write(ref _disposed, 1);
            _disposeTask = DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    internal CacheLockLostException CreateLostException(Exception? cause)
    {
        var reason = Volatile.Read(ref _lossReason) ?? EndedReason;
        return new CacheLockLostException(
            $"The lock lease was lost: {reason}. The protected operation may no longer be exclusive.",
            cause ?? Volatile.Read(ref _renewalError));
    }

    // Internal lifecycle observations used by the friend test assembly; no public contract is added.
    internal Task RenewalCompletion => _renewal;

    internal CancellationToken StopToken => _stop.Token;

    private long Elapsed() => _time.GetElapsedTime(_origin).Ticks;

    private async Task DisposeCoreAsync()
    {
        try
        {
            CancelSafely(_stop);
            await _renewal.ConfigureAwait(false);
            if (_releaseOnDispose
                && !await _cacheLock.ReleaseAsync(_name, OwnerToken, CancellationToken.None).ConfigureAwait(false))
                MarkLost(NotOwnerReason, allowAfterDispose: true);
        }
        catch (Exception exception)
        {
            MarkLost(RenewalFailedReason, exception, allowAfterDispose: true);
            throw;
        }
        finally
        {
            _stop.Dispose();
        }
    }

    private bool MarkLost(string reason, Exception? renewalError = null, bool allowAfterDispose = false)
    {
        lock (_gate)
        {
            // Once loss has been recorded, every concurrent observer must continue to see it,
            // even if disposal wins the race before this caller reaches the state gate.
            if (Volatile.Read(ref _lost) != 0)
            {
                if (renewalError is not null) Volatile.Write(ref _renewalError, renewalError);
                return true;
            }

            if (!allowAfterDispose && Volatile.Read(ref _disposed) != 0) return false;

            if (renewalError is not null) Volatile.Write(ref _renewalError, renewalError);
            Volatile.Write(ref _lossReason, reason);
            Volatile.Write(ref _lost, 1);
        }

        CancelSafely(_lostSource);
        return true;
    }

    private async Task RenewAsync()
    {
        var stop = _stop.Token;
        var lastAttempt = 0L;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (Volatile.Read(ref _lost) != 0) return;

                var now = Elapsed();
                var leaseEnd = Volatile.Read(ref _leaseEnd);
                if (now >= leaseEnd)
                {
                    MarkLost(DeadlineLossReason());
                    return;
                }

                var nextRenewal = lastAttempt + _renewIntervalTicks;
                if (now < nextRenewal)
                {
                    await DelayUntilAsync(Math.Min(nextRenewal, leaseEnd), stop).ConfigureAwait(false);
                    continue;
                }

                lastAttempt = now;
                await RenewOnceAsync(now, leaseEnd, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            MarkLost(RenewalFailedReason, exception);
        }
    }

    private async Task RenewOnceAsync(long startedAt, long confirmedLeaseEnd, CancellationToken stop)
    {
        var renewalCancellation = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Task<bool> renewalTask;
        try
        {
            renewalTask = _cacheLock.RenewAsync(_name, OwnerToken, _ttl, renewalCancellation.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            renewalCancellation.Dispose();
            throw;
        }
        catch (Exception exception)
        {
            renewalCancellation.Dispose();
            MarkLost(RenewalFailedReason, exception);
            return;
        }

        using var deadlineStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var deadlineTask = DelayUntilAsync(confirmedLeaseEnd, deadlineStop.Token);
        var completed = await Task.WhenAny(renewalTask, deadlineTask).ConfigureAwait(false);
        if (completed != renewalTask)
        {
            if (stop.IsCancellationRequested)
            {
                ObserveLateRenewal(renewalTask, renewalCancellation);
                try
                {
                    await deadlineTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }

                return;
            }

            CancelSafely(renewalCancellation);
            MarkLost(DeadlineLossReason());
            ObserveLateRenewal(renewalTask, renewalCancellation);
            return;
        }

        deadlineStop.Cancel();
        try
        {
            await deadlineTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadlineStop.IsCancellationRequested)
        {
        }

        if (stop.IsCancellationRequested)
        {
            ObserveLateRenewal(renewalTask, renewalCancellation);
            return;
        }

        try
        {
            var renewed = await renewalTask.ConfigureAwait(false);
            if (Elapsed() >= confirmedLeaseEnd)
            {
                MarkLost(DeadlineLossReason());
                return;
            }

            if (!renewed)
            {
                MarkLost(NotOwnerReason);
                return;
            }

            Volatile.Write(ref _leaseEnd, startedAt + _ttl.Ticks);
            Volatile.Write(ref _renewalError, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            MarkLost(RenewalFailedReason, exception);
        }
        finally
        {
            renewalCancellation.Dispose();
        }
    }

    private string DeadlineLossReason() =>
        Volatile.Read(ref _renewalError) is not null ? RenewalFailedReason : EndedReason;

    private async Task DelayUntilAsync(long offsetTicks, CancellationToken cancellationToken)
    {
        while (true)
        {
            var remainingTicks = offsetTicks - Elapsed();
            if (remainingTicks <= 0) return;

            var delayTicks = Math.Min(remainingTicks, LongestDelay.Ticks);
            await Task.Delay(TimeSpan.FromTicks(delayTicks), _time, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void CancelSafely(CancellationTokenSource cancellation)
    {
        try
        {
            cancellation.Cancel();
        }
        catch (AggregateException)
        {
        }
    }

    private static void ObserveLateRenewal(Task renewalTask, CancellationTokenSource renewalCancellation)
    {
        _ = renewalTask.ContinueWith(
            static (completed, state) =>
            {
                // Reading Exception is harmless for successful tasks and observes late faults.
                _ = completed.Exception;
                ((CancellationTokenSource)state!).Dispose();
            },
            renewalCancellation,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
