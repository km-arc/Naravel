using System.Globalization;
using Enyim.Caching;
using Enyim.Caching.Memcached;
using Naravel.Cache.Abstractions;

namespace Naravel.Cache.Memcached;

/// <summary>Memcached cache store using the configured client transcoder and store key prefix.</summary>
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
            var value = await _client.GetAsync(fullKey, cancellationToken).ConfigureAwait(false);
            if (value is string text)
            {
                return (true, (T)Convert.ChangeType(text, integralType, CultureInfo.InvariantCulture));
            }
        }

        if (TryGetTextType(typeof(T), out var textType))
        {
            // Guid, DateTimeOffset and decimal are not round-tripped by Enyim's transcoder (a hit came back as the
            // default value), so they are stored as culture-invariant text and parsed back.
            var value = await _client.GetAsync(fullKey, cancellationToken).ConfigureAwait(false);
            if (value is string text)
            {
                return (true, (T)DecodeText(text, textType));
            }

            return (false, default);
        }

        var stored = await _client.GetAsync(fullKey, cancellationToken).ConfigureAwait(false);
        return stored is T typed ? (true, typed) : (false, default);
    }

    /// <inheritdoc />
    public async Task SetAsync<T>(string key, T value, TimeSpan? ttl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ttl is { } lifetime && lifetime <= TimeSpan.Zero)
        {
            // Memcached reads an expiry of zero as "never expires", so a zero or negative lifetime must not reach the client as a Set.
            await _client.RemoveAsync(Key(key), cancellationToken).ConfigureAwait(false);
            return;
        }

        object stored = TryGetIntegralType(typeof(T), out _)
            ? Convert.ToString(value, CultureInfo.InvariantCulture)!
            : value is not null && TryGetTextType(typeof(T), out _)
                ? EncodeText(value)
                : value!;
        var expiration = ttl is { } positive ? NormalizeExpiry(positive) : TimeSpan.Zero;
        await _client.StoreAsync(StoreMode.Set, Key(key), stored, expiration, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _client.RemoveAsync(Key(key), cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExistsCoreAsync(Key(key), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<long> IncrementAsync(string key, long by, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(by);
        var fullKey = Key(key);
        if (await _client.StoreAsync(StoreMode.Add, fullKey, Counter(by), TimeSpan.Zero, cancellationToken).ConfigureAwait(false)) return by;
        return (long)await _client.IncrementAsync(fullKey, (ulong)by, (ulong)by, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<long> IncrementAsync(string key, long by, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(by);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        var fullKey = Key(key);
        var effectiveTtl = NormalizeExpiry(ttl);
        if (await _client.StoreAsync(StoreMode.Add, fullKey, Counter(by), effectiveTtl, cancellationToken).ConfigureAwait(false)) return by;
        // The key may expire between the add and the increment. Increment then creates it, and without a ttl the
        // new counter would never expire (a permanently rejected rate-limit subject), so pass the same ttl here.
        return (long)await _client.IncrementAsync(fullKey, (ulong)by, (ulong)by, effectiveTtl, cancellationToken).ConfigureAwait(false);
    }

    // The client converts a TimeSpan expiry via (uint)validFor.TotalSeconds, which truncates any positive
    // sub-second duration to 0 (no expiry in Memcached). Clamp positive durations below 1s up to 1s.
    private static TimeSpan NormalizeExpiry(TimeSpan ttl) =>
        ttl < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : ttl;

    /// <inheritdoc />
    public async Task<long> DecrementAsync(string key, long by, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(by);
        var fullKey = Key(key);
        await _client.StoreAsync(StoreMode.Add, fullKey, Counter(0), TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
        return (long)await _client.DecrementAsync(fullKey, 0UL, (ulong)by, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Always throws: Memcached cannot remove only the keys of this store.</summary>
    /// <param name="cancellationToken">Not used.</param>
    /// <exception cref="NotSupportedException">Always. The only flush Memcached has, <c>flush_all</c>, removes every key on every node of the cluster, including the keys of other stores and of other applications that share it. Invalidate a group of keys with <c>Tags(...).FlushAsync()</c> instead.</exception>
    public Task FlushAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            $"The Memcached store '{Name}' cannot be flushed: Memcached cannot remove only the keys of one store, and its only flush, flush_all, " +
            "clears every key on every node of the cluster, including other applications. Invalidate a group of keys with Tags(...).FlushAsync().");

    // memcached INCR/DECR only work on values stored as decimal ASCII text. The client serializes numbers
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

    private async Task<bool> ExistsCoreAsync(string key, CancellationToken cancellationToken)
    {
        return await _client.GetAsync(key, cancellationToken).ConfigureAwait(false) is not null;
    }
}
