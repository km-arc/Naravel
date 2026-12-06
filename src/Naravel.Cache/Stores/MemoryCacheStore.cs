using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Naravel.Cache.Abstractions;

namespace Naravel.Cache.Stores;

/// <summary>Single-process cache store backed by <see cref="IMemoryCache"/>.</summary>
/// <remarks><b>Laravel equivalent:</b> the array cache driver; entries are shared only within this process. Increment-window expiry decisions use the injected clock; physical entry cleanup uses the relative expiration behavior of <see cref="IMemoryCache"/>.</remarks>
public sealed class MemoryCacheStore : ICacheStore, IPrefixFlushableCacheStore
{
    private readonly IMemoryCache _cache;
    private readonly string _prefix;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, byte> _trackedKeys = new(StringComparer.Ordinal);
    // A fixed set of gates chosen by key hash, not one lock object per key: a dictionary of per-key locks is never pruned and grows
    // with every distinct key ever incremented (a counter per client address and window, say). Two keys that share a gate only wait
    // for each other for the few instructions an increment takes; no code path holds two gates.
    private const int GateCount = 256;
    private readonly object[] _gates = CreateGates();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _incrementExpirations = new(StringComparer.Ordinal);

    /// <summary>Creates a named memory store.</summary>
    /// <param name="name">The store name.</param>
    /// <param name="cache">The memory cache backing this store.</param>
    /// <param name="timeProvider">The clock used to calculate counter expirations.</param>
    /// <param name="prefix">An optional key prefix.</param>
    public MemoryCacheStore(string name, IMemoryCache cache, string? prefix = null, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(cache);
        Name = name;
        _cache = cache;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _prefix = string.IsNullOrWhiteSpace(prefix) ? string.Empty : prefix.TrimEnd(':') + ":";
    }

    /// <inheritdoc />
    public string Name { get; }

    private string BuildKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return _prefix + key;
    }

    /// <inheritdoc />
    public Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullKey = BuildKey(key);
        ExpireIncrementIfNeeded(fullKey);
        if (_cache.TryGetValue(fullKey, out var value))
        {
            if (value is T typed) return Task.FromResult((true, (T?)typed));
            if (value is null && default(T) is null) return Task.FromResult((true, default(T)));
        }

        return Task.FromResult((false, default(T)));
    }

    /// <inheritdoc />
    public Task SetAsync<T>(string key, T value, TimeSpan? ttl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ttl is { } lifetime && lifetime <= TimeSpan.Zero) return RemoveAsync(key, cancellationToken); // already expired: store nothing, drop the old value
        var fullKey = BuildKey(key);
        lock (GateFor(fullKey))
        {
            _incrementExpirations.TryRemove(fullKey, out _);
            var entryOptions = new MemoryCacheEntryOptions();
            if (ttl.HasValue) entryOptions.AbsoluteExpirationRelativeToNow = ttl.Value;
            RegisterTrackingCallback(entryOptions);
            _cache.Set(fullKey, value, entryOptions);
            _trackedKeys[fullKey] = 0;
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullKey = BuildKey(key);
        bool existed;
        lock (GateFor(fullKey))
        {
            existed = _cache.TryGetValue(fullKey, out _);
            _cache.Remove(fullKey);
            _trackedKeys.TryRemove(fullKey, out _);
            _incrementExpirations.TryRemove(fullKey, out _);
        }
        return Task.FromResult(existed);
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullKey = BuildKey(key);
        ExpireIncrementIfNeeded(fullKey);
        return Task.FromResult(_cache.TryGetValue(fullKey, out _));
    }

    /// <inheritdoc />
    public Task<long> IncrementAsync(string key, long by, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(by);
        var fullKey = BuildKey(key);
        var gate = GateFor(fullKey);
        lock (gate)
        {
            ExpireIncrementIfNeeded(fullKey);
            var current = _cache.TryGetValue(fullKey, out var value) && value is long number ? number : 0L;
            var next = checked(current + by);
            _incrementExpirations.TryRemove(fullKey, out _);
            _cache.Set(fullKey, next, new MemoryCacheEntryOptions());
            RegisterTrackingCallback(fullKey);
            _trackedKeys[fullKey] = 0;
            return Task.FromResult(next);
        }
    }

    /// <inheritdoc />
    public Task<long> IncrementAsync(string key, long by, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(by);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        var fullKey = BuildKey(key);
        var gate = GateFor(fullKey);
        lock (gate)
        {
            var now = _timeProvider.GetUtcNow();
            var hasValue = _cache.TryGetValue(fullKey, out var value) && value is long;
            var hasLiveExpiry = _incrementExpirations.TryGetValue(fullKey, out var currentExpiry) && currentExpiry > now;
            var current = hasValue && (!hasLiveExpiry && !_incrementExpirations.ContainsKey(fullKey) || hasLiveExpiry)
                ? (long)value!
                : 0L;
            var expiresAt = hasLiveExpiry ? currentExpiry : now + ttl;
            var next = checked(current + by);
            var options = new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = expiresAt - now };
            RegisterTrackingCallback(options);
            _cache.Set(fullKey, next, options);
            _incrementExpirations[fullKey] = expiresAt;
            _trackedKeys[fullKey] = 0;
            return Task.FromResult(next);
        }
    }

    /// <inheritdoc />
    public Task<long> DecrementAsync(string key, long by, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(by);
        var fullKey = BuildKey(key);
        lock (GateFor(fullKey))
        {
            ExpireIncrementIfNeeded(fullKey);
            var current = _cache.TryGetValue(fullKey, out var value) && value is long number ? number : 0L;
            var next = current <= 0L ? 0L : Math.Max(0L, current - by);
            _incrementExpirations.TryRemove(fullKey, out _);
            _cache.Set(fullKey, next, new MemoryCacheEntryOptions());
            RegisterTrackingCallback(fullKey);
            _trackedKeys[fullKey] = 0;
            return Task.FromResult(next);
        }
    }

    /// <inheritdoc />
    public Task FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RemoveTrackedKeys(static _ => true);
        return Task.CompletedTask;
    }

    /// <summary>Removes every entry of this store whose key starts with <paramref name="keyPrefix"/>.</summary>
    /// <param name="keyPrefix">The key prefix, relative to the store; matched literally.</param>
    /// <param name="cancellationToken">Cancels the call before any entry is removed.</param>
    /// <exception cref="ArgumentException"><paramref name="keyPrefix"/> is <see langword="null"/>, empty or white space.</exception>
    public Task FlushPrefixAsync(string keyPrefix, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPrefix);
        var fullPrefix = _prefix + keyPrefix;
        RemoveTrackedKeys(key => key.StartsWith(fullPrefix, StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private void RemoveTrackedKeys(Func<string, bool> matches)
    {
        foreach (var key in _trackedKeys.Keys)
        {
            if (!matches(key)) continue;
            lock (GateFor(key))
            {
                _cache.Remove(key);
                _trackedKeys.TryRemove(key, out _);
                _incrementExpirations.TryRemove(key, out _);
            }
        }
    }

    private static object[] CreateGates()
    {
        var gates = new object[GateCount];
        for (var i = 0; i < gates.Length; i++) gates[i] = new object();
        return gates;
    }

    private object GateFor(string fullKey) => _gates[(int)((uint)StringComparer.Ordinal.GetHashCode(fullKey) % (uint)GateCount)];

    private void ExpireIncrementIfNeeded(string fullKey)
    {
        if (!_incrementExpirations.TryGetValue(fullKey, out var expiresAt) || expiresAt > _timeProvider.GetUtcNow())
            return;

        lock (GateFor(fullKey))
        {
            if (!_incrementExpirations.TryGetValue(fullKey, out expiresAt) || expiresAt > _timeProvider.GetUtcNow())
                return;

            _cache.Remove(fullKey);
            _trackedKeys.TryRemove(fullKey, out _);
            _incrementExpirations.TryRemove(fullKey, out _);
        }
    }

    private void RegisterTrackingCallback(MemoryCacheEntryOptions options) =>
        options.RegisterPostEvictionCallback((evictedKey, _, _, _) => RegisterTrackingCallback(evictedKey));

    private void RegisterTrackingCallback(object? evictedKey)
    {
        if (evictedKey is string key && !_cache.TryGetValue(key, out _))
        {
            _trackedKeys.TryRemove(key, out _);
            _incrementExpirations.TryRemove(key, out _);
        }
    }
}
