namespace Naravel.Cache.Abstractions;

/// <summary>A named cache store supporting values, provider-dependent counters, expiry and store-scoped flush.</summary>
/// <remarks><b>Laravel equivalent:</b> <c>Illuminate\Contracts\Cache\Store</c>.</remarks>
public interface ICacheStore
{
    /// <summary>The registered store name.</summary>
    string Name { get; }

    /// <summary>Gets a value and reports whether the key exists.</summary>
    Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default);

    /// <summary>Stores a value, optionally with a time-to-live.</summary>
    /// <remarks>
    /// A <c>null</c> <paramref name="ttl"/> means the value never expires. A <paramref name="ttl"/> of zero or less means the value is already expired:
    /// nothing is stored and any value that was under the key is removed, in every store. A lifetime worked out as "time until a deadline" therefore
    /// ends in "not cached" once the deadline has passed, and a configured lifetime of zero switches caching off for that key without an error.
    /// </remarks>
    Task SetAsync<T>(string key, T value, TimeSpan? ttl, CancellationToken cancellationToken = default);

    /// <summary>Removes a value.</summary>
    Task<bool> RemoveAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Checks whether a key exists.</summary>
    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Atomically increments an integer value by the given amount.</summary>
    /// <remarks>Memcached does not support counters under MCD-003 because its client cannot guarantee atomic TTL-bounded counter creation. Cache-backed rate limiting and shared routing throttles also require counters; use Memory or Redis.</remarks>
    /// <exception cref="NotSupportedException">The selected provider does not support counter operations.</exception>
    Task<long> IncrementAsync(string key, long by, CancellationToken cancellationToken = default);

    /// <summary>Atomically increments an integer value and sets its expiry only when the key is first created.</summary>
    /// <remarks>Memcached does not support counters under MCD-003 because its client cannot guarantee atomic TTL-bounded counter creation. Cache-backed rate limiting and shared routing throttles also require counters; use Memory or Redis.</remarks>
    /// <exception cref="NotSupportedException">The selected provider does not support counter operations.</exception>
    Task<long> IncrementAsync(string key, long by, TimeSpan ttl, CancellationToken cancellationToken = default);

    /// <summary>Atomically decrements an integer value by the given amount.</summary>
    /// <exception cref="NotSupportedException">The selected provider does not support counter operations.</exception>
    Task<long> DecrementAsync(string key, long by, CancellationToken cancellationToken = default);

    /// <summary>Flushes this store's configured namespace. Provider limitations may apply.</summary>
    /// <exception cref="NotSupportedException">The store cannot flush only its own namespace and refuses to clear more than that; the Memcached store does.</exception>
    Task FlushAsync(CancellationToken cancellationToken = default);
}
