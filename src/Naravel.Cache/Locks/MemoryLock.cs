using System.Collections.Concurrent;
using Naravel.Cache.Abstractions;

namespace Naravel.Cache.Locks;

/// <summary>Process-local token-owned lock implementation.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the array cache lock; locks are not shared between processes.</para>
/// <para><b>Lifetime:</b> a lock's state is dropped when it is released, and states whose time-to-live has passed without a release
/// (a holder that crashed or ran too long) are swept every 1,024 acquisitions, so the table holds the locks that are
/// held now rather than every name ever used. A name used once per client address, such as a rate-limit bucket, therefore does not
/// grow it without bound.</para>
/// </remarks>
public sealed class MemoryLock : ICacheLock, IRefreshableCacheLock, IForceReleasableCacheLock
{
    private const int SweepInterval = 1024;

    private sealed class LockState
    {
        public object Gate { get; } = new();
        public string? Token { get; set; }
        public DateTime ExpiresAtUtc { get; set; }

        // Set under Gate when the state leaves the table. A caller that fetched the state just before it was removed sees this
        // and fetches or creates the current state, so two callers can never hold the same name through two different states.
        public bool Retired { get; set; }
    }

    private static readonly ConcurrentDictionary<string, LockState> Locks = new(StringComparer.Ordinal);
    private static int _acquisitions;
    private readonly string _prefix;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates a process-local lock provider with an optional key prefix.</summary>
    /// <param name="timeProvider">The clock used for lock expiry.</param>
    /// <param name="prefix">An optional key prefix.</param>
    public MemoryLock(string? prefix = null, TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _prefix = string.IsNullOrWhiteSpace(prefix) ? string.Empty : prefix.TrimEnd(':') + ":";
    }

    /// <summary>Always <c>false</c>: the lock lives in this process only.</summary>
    public bool IsShared => false;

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
    public Task<string?> AcquireAsync(string name, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        if (Interlocked.Increment(ref _acquisitions) % SweepInterval == 0) SweepExpired();

        var key = _prefix + name;
        while (true)
        {
            var state = Locks.GetOrAdd(key, static _ => new LockState());
            lock (state.Gate)
            {
                if (state.Retired) continue;
                var now = _timeProvider.GetUtcNow().UtcDateTime;
                if (state.Token is not null && state.ExpiresAtUtc > now) return Task.FromResult<string?>(null);
                var token = Guid.NewGuid().ToString("N");
                state.Token = token;
                state.ExpiresAtUtc = now + ttl;
                return Task.FromResult<string?>(token);
            }
        }
    }

    /// <inheritdoc />
    public Task<bool> ReleaseAsync(string name, string token, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var key = _prefix + name;
        if (!Locks.TryGetValue(key, out var state)) return Task.FromResult(false);
        lock (state.Gate)
        {
            if (state.Retired || !string.Equals(state.Token, token, StringComparison.Ordinal)) return Task.FromResult(false);
            state.Token = null;
            state.ExpiresAtUtc = default;
            Retire(key, state);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<bool> RefreshAsync(string name, string token, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        var key = _prefix + name;
        if (!Locks.TryGetValue(key, out var state)) return Task.FromResult(false);
        lock (state.Gate)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;

            // A lease that has already ended is not revived, even when nobody took the lock since. That matches Redis, where the key is already gone.
            if (state.Retired || !string.Equals(state.Token, token, StringComparison.Ordinal) || state.ExpiresAtUtc <= now) return Task.FromResult(false);
            state.ExpiresAtUtc = now + ttl;
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<bool> ForceReleaseAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var key = _prefix + name;
        if (!Locks.TryGetValue(key, out var state)) return Task.FromResult(false);
        lock (state.Gate)
        {
            if (state.Retired) return Task.FromResult(false);

            // Only a lock that is still held counts as deleted, like a Redis key that has not expired.
            var existed = state.Token is not null && state.ExpiresAtUtc > _timeProvider.GetUtcNow().UtcDateTime;
            state.Token = null;
            state.ExpiresAtUtc = default;
            Retire(key, state);
            return Task.FromResult(existed);
        }
    }

    private void SweepExpired()
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        foreach (var entry in Locks)
        {
            lock (entry.Value.Gate)
            {
                if (!entry.Value.Retired && (entry.Value.Token is null || entry.Value.ExpiresAtUtc <= now)) Retire(entry.Key, entry.Value);
            }
        }
    }

    // Call with state.Gate held.
    private static void Retire(string key, LockState state)
    {
        state.Retired = true;
        Locks.TryRemove(new KeyValuePair<string, LockState>(key, state));
    }
}
