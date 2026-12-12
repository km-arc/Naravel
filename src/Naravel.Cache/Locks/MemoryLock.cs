using System.Collections.Concurrent;
using Naravel.Cache.Abstractions;
using Naravel.Cache.Diagnostics;

namespace Naravel.Cache.Locks;

/// <summary>Process-local fenced lock implementation.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the array cache lock; locks are not shared between processes.</para>
/// <para><b>Why it exists:</b> it provides atomic owner checks and process-lifetime fencing for tests and single-process work.</para>
/// <para><b>What was intentionally not ported:</b> force release; lock state and its fencing counter remain for the process lifetime.</para>
/// </remarks>
public sealed class MemoryLock : ICacheLock
{
    private sealed class LockState
    {
        public object Gate { get; } = new();
        public string? AcquisitionOwnerToken { get; set; }
        public string? LeaseOwnerToken { get; set; }
        public long FencingToken { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
    }

    private static readonly ConcurrentDictionary<string, LockState> Locks = new(StringComparer.Ordinal);
    private readonly string _prefix;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates a process-local lock provider with an optional key prefix.</summary>
    /// <param name="timeProvider">The clock used for lock expiry and lease renewal.</param>
    /// <param name="prefix">An optional key prefix.</param>
    public MemoryLock(string? prefix = null, TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _prefix = string.IsNullOrWhiteSpace(prefix) ? string.Empty : prefix.TrimEnd(':') + ":";
    }

    /// <summary>Always <see langword="false"/>: the lock lives in this process only.</summary>
    public bool IsShared => false;

    /// <summary>Tokens are monotonic while this process and its counter state remain alive.</summary>
    public FencingGuarantee FencingGuarantee => FencingGuarantee.MonotonicWithinProcess;

    /// <inheritdoc />
    public bool SupportsFencing => FencingGuarantee != FencingGuarantee.None;

    /// <summary>Number of lock states kept for names that start with <paramref name="prefix"/> (tests).</summary>
    internal static int TrackedCount(string prefix)
    {
        var count = 0;
        foreach (var key in Locks.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal)) count++;
        }

        return count;
    }

    /// <inheritdoc />
    public Task<CacheLockLease?> AcquireAsync(
        string name,
        TimeSpan ttl,
        string? ownerToken = null,
        bool requireFencing = false,
        CancellationToken cancellationToken = default)
    {
        using var activity = CacheTelemetry.StartLockActivity("acquire");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateNameAndTtl(name, ttl);
            if (requireFencing && !SupportsFencing) throw new NotSupportedException("This lock provider does not support fencing.");

            ownerToken ??= Guid.NewGuid().ToString("N");
            ArgumentException.ThrowIfNullOrWhiteSpace(ownerToken);
            var acquisitionTimestamp = _timeProvider.GetTimestamp();
            var now = _timeProvider.GetUtcNow();
            var key = _prefix + name;
            var state = Locks.GetOrAdd(key, static _ => new LockState());
            lock (state.Gate)
            {
                if (state.AcquisitionOwnerToken is not null && state.ExpiresAt > now)
                {
                    if (!string.Equals(state.AcquisitionOwnerToken, ownerToken, StringComparison.Ordinal))
                    {
                        activity?.SetTag("naravel.cache.outcome", "contended");
                        CacheTelemetry.RecordLockOperation("acquire", "contended");
                        return Task.FromResult<CacheLockLease?>(null);
                    }

                    state.ExpiresAt = now + ttl;
                    activity?.SetTag("naravel.cache.outcome", "acquired");
                    CacheTelemetry.RecordLockOperation("acquire", "acquired");
                    return Task.FromResult<CacheLockLease?>(CacheLockLease.Create(
                        this, name, state.LeaseOwnerToken!, state.FencingToken, ttl, _timeProvider, acquisitionTimestamp));
                }

                state.FencingToken = checked(state.FencingToken + 1);
                state.AcquisitionOwnerToken = ownerToken;
                state.LeaseOwnerToken = Guid.NewGuid().ToString("N");
                state.ExpiresAt = now + ttl;
                activity?.SetTag("naravel.cache.outcome", "acquired");
                CacheTelemetry.RecordLockOperation("acquire", "acquired");
                return Task.FromResult<CacheLockLease?>(CacheLockLease.Create(
                    this, name, state.LeaseOwnerToken!, state.FencingToken, ttl, _timeProvider, acquisitionTimestamp));
            }
        }
        catch
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
            activity?.SetTag("naravel.cache.outcome", "failure");
            CacheTelemetry.RecordLockOperation("acquire", "failure");
            throw;
        }
    }

    /// <inheritdoc />
    public Task<bool> ReleaseAsync(string name, string ownerToken, CancellationToken cancellationToken = default)
    {
        using var activity = CacheTelemetry.StartLockActivity("release");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentException.ThrowIfNullOrWhiteSpace(ownerToken);
            var key = _prefix + name;
            if (!Locks.TryGetValue(key, out var state)) return RecordRelease(activity, false);

            lock (state.Gate)
            {
                var released = state.LeaseOwnerToken is not null
                    && state.ExpiresAt > _timeProvider.GetUtcNow()
                    && string.Equals(state.LeaseOwnerToken, ownerToken, StringComparison.Ordinal);
                if (released)
                {
                    state.AcquisitionOwnerToken = null;
                    state.LeaseOwnerToken = null;
                    state.ExpiresAt = default;
                }

                return RecordRelease(activity, released);
            }
        }
        catch
        {
            RecordFailure(activity, "release");
            throw;
        }
    }

    /// <inheritdoc />
    public Task<bool> RenewAsync(string name, string ownerToken, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        using var activity = CacheTelemetry.StartLockActivity("renew");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateNameAndTtl(name, ttl);
            ArgumentException.ThrowIfNullOrWhiteSpace(ownerToken);
            var key = _prefix + name;
            if (!Locks.TryGetValue(key, out var state)) return RecordRenewal(activity, false);

            lock (state.Gate)
            {
                var renewed = state.LeaseOwnerToken is not null
                    && state.ExpiresAt > _timeProvider.GetUtcNow()
                    && string.Equals(state.LeaseOwnerToken, ownerToken, StringComparison.Ordinal);
                if (renewed) state.ExpiresAt = _timeProvider.GetUtcNow() + ttl;
                return RecordRenewal(activity, renewed);
            }
        }
        catch
        {
            RecordFailure(activity, "renew");
            throw;
        }
    }

    private static Task<bool> RecordRelease(System.Diagnostics.Activity? activity, bool released)
    {
        var outcome = released ? "released" : "not-owner";
        activity?.SetTag("naravel.cache.outcome", outcome);
        CacheTelemetry.RecordLockOperation("release", outcome);
        return Task.FromResult(released);
    }

    private static Task<bool> RecordRenewal(System.Diagnostics.Activity? activity, bool renewed)
    {
        var outcome = renewed ? "renewed" : "not-owner";
        activity?.SetTag("naravel.cache.outcome", outcome);
        CacheTelemetry.RecordLockOperation("renew", outcome);
        return Task.FromResult(renewed);
    }

    private static void RecordFailure(System.Diagnostics.Activity? activity, string operation)
    {
        activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
        activity?.SetTag("naravel.cache.outcome", "failure");
        CacheTelemetry.RecordLockOperation(operation, "failure");
    }

    private static void ValidateNameAndTtl(string name, TimeSpan ttl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
    }
}
