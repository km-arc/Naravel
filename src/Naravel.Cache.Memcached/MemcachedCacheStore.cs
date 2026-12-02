using System.Globalization;
using Enyim.Caching;
using Naravel.Cache.Abstractions;

namespace Naravel.Cache.Memcached;

/// <summary>Memcached cache store using the configured Enyim transcoder and store key prefix.</summary>
/// <remarks><b>Laravel equivalent:</b> the Memcached cache store. <b>Different on purpose:</b> Laravel's <c>Cache::flush()</c> on Memcached clears the whole cluster; <see cref="FlushAsync"/> throws <see cref="NotSupportedException"/> instead, because Memcached has no way to remove only the keys of one store.</remarks>
public sealed class MemcachedCacheStore : ICacheStore
{
    private readonly IMemcachedClient _client;
    private readonly string _keyPrefix;

    /// <summary>Creates a named Memcached store.</summary>
    public MemcachedCacheStore(string name, IMemcachedClient client, string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        Name = name;
        _client = client;
        _keyPrefix = prefix.TrimEnd(':') + ":";
    }

    /// <inheritdoc />
    public string Name { get; }

    private string Key(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return _keyPrefix + key;
    }

    /// <inheritdoc />
    public async Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullKey = Key(key);
        if (TryGetIntegralType(typeof(T), out var integralType))
        {
            // Integral values are stored as decimal text so that memcached INCR/DECR can operate on them.
            var text = await _client.GetAsync<string>(fullKey).ConfigureAwait(false);
            if (text.HasValue && text.Value is not null)
            {
                return (true, (T)Convert.ChangeType(text.Value, integralType, CultureInfo.InvariantCulture));
            }
        }

        if (TryGetTextType(typeof(T), out var textType))
        {
            // Guid, DateTimeOffset and decimal are not round-tripped by Enyim's transcoder (a hit came back as the
            // default value), so they are stored as culture-invariant text and parsed back.
            var text = await _client.GetAsync<string>(fullKey).ConfigureAwait(false);
            if (text.HasValue && text.Value is not null)
            {
                return (true, (T)DecodeText(text.Value, textType));
            }

            return (false, default);
        }

        var result = await _client.GetAsync<T>(fullKey).ConfigureAwait(false);
        return result.HasValue ? (true, result.Value) : (false, default);
    }

    /// <inheritdoc />
    public async Task SetAsync<T>(string key, T value, TimeSpan? ttl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ttl is { } lifetime && lifetime <= TimeSpan.Zero)
        {
            // Memcached reads an expiry of zero as "never expires", so a zero or negative lifetime must not reach the client as a Set.
            await _client.RemoveAsync(Key(key)).ConfigureAwait(false);
            return;
        }

        object stored = TryGetIntegralType(typeof(T), out _)
            ? Convert.ToString(value, CultureInfo.InvariantCulture)!
            : value is not null && TryGetTextType(typeof(T), out _)
                ? EncodeText(value)
                : value!;
        var expiration = ttl is { } positive ? NormalizeExpiry(positive) : TimeSpan.Zero;
        await _client.SetAsync(Key(key), stored, expiration).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _client.RemoveAsync(Key(key));
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExistsCoreAsync(Key(key));
    }

    /// <inheritdoc />
    public async Task<long> IncrementAsync(string key, long by, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(by);
        var fullKey = Key(key);
        if (await _client.AddAsync(fullKey, Counter(by), TimeSpan.Zero).ConfigureAwait(false)) return by;
        return await Task.Run(() => (long)_client.Increment(fullKey, (ulong)by, (ulong)by), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<long> IncrementAsync(string key, long by, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(by);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        var fullKey = Key(key);
        var effectiveTtl = NormalizeExpiry(ttl);
        if (await _client.AddAsync(fullKey, Counter(by), effectiveTtl).ConfigureAwait(false)) return by;
        // The key may expire between the add and the increment. Increment then creates it, and without a ttl the
        // new counter would never expire (a permanently rejected rate-limit subject), so pass the same ttl here.
        return await Task.Run(() => (long)_client.Increment(fullKey, (ulong)by, (ulong)by, effectiveTtl), cancellationToken).ConfigureAwait(false);
    }

    // EnyimMemcachedCore converts a TimeSpan expiry via (uint)validFor.TotalSeconds, which truncates any positive
    // sub-second duration to 0 (no expiry in Memcached). Clamp positive durations below 1s up to 1s.
    private static TimeSpan NormalizeExpiry(TimeSpan ttl) =>
        ttl < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : ttl;

    /// <inheritdoc />
    public async Task<long> DecrementAsync(string key, long by, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(by);
        var fullKey = Key(key);
        await _client.AddAsync(fullKey, Counter(0), TimeSpan.Zero).ConfigureAwait(false);
        return await Task.Run(() => (long)_client.Decrement(fullKey, 0UL, (ulong)by), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Always throws: Memcached cannot remove only the keys of this store.</summary>
    /// <param name="cancellationToken">Not used.</param>
    /// <exception cref="NotSupportedException">Always. The only flush Memcached has, <c>flush_all</c>, removes every key on every node of the cluster, including the keys of other stores and of other applications that share it. Invalidate a group of keys with <c>Tags(...).FlushAsync()</c> instead.</exception>
    public Task FlushAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            $"The Memcached store '{Name}' cannot be flushed: Memcached cannot remove only the keys of one store, and its only flush, flush_all, " +
            "clears every key on every node of the cluster, including other applications. Invalidate a group of keys with Tags(...).FlushAsync().");

    // memcached INCR/DECR only work on values stored as decimal ASCII text. Enyim serializes numbers
    // (for example a boxed long) as typed binary, which the server rejects as non-numeric, so every
    // counter is created and written as text.
    private static string Counter(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static bool TryGetIntegralType(Type type, out Type integralType)
    {
        integralType = Nullable.GetUnderlyingType(type) ?? type;
        return integralType == typeof(long) || integralType == typeof(int) || integralType == typeof(short)
            || integralType == typeof(sbyte) || integralType == typeof(ulong) || integralType == typeof(uint)
            || integralType == typeof(ushort) || integralType == typeof(byte);
    }

    private static bool TryGetTextType(Type type, out Type textType)
    {
        textType = Nullable.GetUnderlyingType(type) ?? type;
        return textType == typeof(Guid) || textType == typeof(DateTimeOffset) || textType == typeof(decimal);
    }

    private static string EncodeText(object value) => value switch
    {
        Guid guid => guid.ToString("D", CultureInfo.InvariantCulture),
        DateTimeOffset moment => moment.ToString("O", CultureInfo.InvariantCulture),
        decimal number => number.ToString(CultureInfo.InvariantCulture),
        _ => throw new NotSupportedException($"Type {value.GetType()} is not text-encoded.")
    };

    private static object DecodeText(string text, Type type)
    {
        if (type == typeof(Guid)) return Guid.Parse(text);
        if (type == typeof(DateTimeOffset))
            return DateTimeOffset.ParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture);
    }

    // The non-generic Get reports presence for any stored value type; Enyim's GetAsync<object> reports a miss
    // for items that exist, so it must not be used for existence checks.
    private async Task<bool> ExistsCoreAsync(string key)
    {
#pragma warning disable CS0618 // Obsolete in favour of GetAsync<T>, which cannot express "any type" (see above).
        var result = await _client.GetAsync(key).ConfigureAwait(false);
#pragma warning restore CS0618
        return result.Success && result.HasValue;
    }
}
