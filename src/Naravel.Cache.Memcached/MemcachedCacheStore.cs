using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Aer.Memcached.Client.Commands.Enums;
using Aer.Memcached.Client.Interfaces;
using Aer.Memcached.Client.Models;
using Naravel.Cache.Abstractions;

namespace Naravel.Cache.Memcached;

/// <summary>Memcached value cache store using native asynchronous client operations.</summary>
/// <remarks>
/// <b>Laravel equivalent:</b> the Memcached cache store.
/// <b>Why it exists:</b> it adapts Naravel's typed store contract to Memcached key/value operations.
/// <b>Not ported:</b> Laravel's cluster-wide flush; this store throws instead of clearing keys outside its namespace.
/// Counter operations are unsupported because Aerx cannot safely prevent its native counter commands from creating keys.
/// Values are stored as raw bytes so existence checks do not depend on Aerx's typed deserializer.
/// </remarks>
public sealed class MemcachedCacheStore : ICacheStore
{
    private readonly IMemcachedClient _client;
    private readonly string _keyPrefix;
    private readonly TimeProvider _timeProvider;

    private JsonTypeInfo<T> TypeInfo<T>() =>
        (JsonTypeInfo<T>)DefaultOptions().GetTypeInfo(typeof(T));

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The default reflection resolver is used as before; Native AOT without a resolver fails loudly when metadata is requested.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "See IL2026.")]
    private static JsonSerializerOptions DefaultOptions() => JsonSerializerOptions.Default;

    /// <summary>Creates a named Memcached store.</summary>
    /// <param name="name">The store name.</param>
    /// <param name="client">The shared Memcached client.</param>
    /// <param name="prefix">The key prefix for this store.</param>
    public MemcachedCacheStore(string name, IMemcachedClient client, string prefix)
        : this(name, client, prefix, TimeProvider.System)
    {
    }

    internal MemcachedCacheStore(string name, IMemcachedClient client, string prefix, TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ArgumentNullException.ThrowIfNull(timeProvider);
        Name = name;
        _client = client;
        _keyPrefix = prefix.TrimEnd(':') + ":";
        _timeProvider = timeProvider;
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
        var stored = await ReadBytesAsync(Key(key), cancellationToken).ConfigureAwait(false);
        if (stored.IsEmptyResult)
        {
            return (false, default);
        }

        var data = stored.Result;
        if (data is null)
        {
            return (false, default);
        }

        if (TryGetIntegralType(typeof(T), out var type))
        {
            var text = Encoding.UTF8.GetString(data);
            return text == "null"
                ? (true, default)
                : (true, (T?)Convert.ChangeType(text, type, CultureInfo.InvariantCulture));
        }

        return (true, JsonSerializer.Deserialize(data, TypeInfo<T>()));
    }

    /// <inheritdoc />
    public async Task SetAsync<T>(string key, T value, TimeSpan? ttl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullKey = Key(key);
        if (ttl is { } lifetime && lifetime <= TimeSpan.Zero)
        {
            await RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            return;
        }

        var expiration = ttl is { } positive ? NormalizeExpiry(positive, _timeProvider.GetUtcNow()) : (TimeSpan?)null;
        var result = await _client.StoreAsync(
            fullKey,
            Serialize(value),
            expiration,
            cancellationToken,
            StoreMode.Set).ConfigureAwait(false);
        EnsureSuccess(result, "write", cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullKey = Key(key);
        var before = await ReadBytesAsync(fullKey, cancellationToken).ConfigureAwait(false);
        if (before.IsEmptyResult)
        {
            return false;
        }

        var result = await _client.DeleteAsync(fullKey, cancellationToken).ConfigureAwait(false);
        if (result.Success)
        {
            return true;
        }

        EnsureNotCancelled(result, "delete", cancellationToken);
        var after = await ReadBytesAsync(fullKey, cancellationToken).ConfigureAwait(false);
        if (after.IsEmptyResult)
        {
            return false;
        }

        throw new InvalidOperationException("Memcached delete failed.");
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await ReadBytesAsync(Key(key), cancellationToken).ConfigureAwait(false);
        return !result.IsEmptyResult && result.Result is not null;
    }

    /// <inheritdoc />
    public Task<long> IncrementAsync(string key, long by, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(by);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        throw CounterOperationsNotSupported();
    }

    /// <inheritdoc />
    public Task<long> IncrementAsync(string key, long by, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(by);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        throw CounterOperationsNotSupported();
    }

    /// <inheritdoc />
    public Task<long> DecrementAsync(string key, long by, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(by);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        throw CounterOperationsNotSupported();
    }

    /// <summary>Always throws: Memcached cannot remove only the keys of this store.</summary>
    /// <param name="cancellationToken">Not used.</param>
    /// <exception cref="NotSupportedException">The only Memcached flush clears the entire cluster.</exception>
    public Task FlushAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            $"The Memcached store '{Name}' cannot be flushed: Memcached cannot remove only the keys of one store, and its only flush, flush_all, " +
            "clears every key on every node of the cluster, including other applications. Invalidate a group of keys with Tags(...).FlushAsync().");

    private async Task<MemcachedClientValueResult<byte[]>> ReadBytesAsync(string key, CancellationToken cancellationToken)
    {
        var result = await _client.GetAsync<byte[]>(key, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result, "read", cancellationToken);
        return result;
    }

    private byte[] Serialize<T>(T value)
    {
        if (value is not null && TryGetIntegralType(typeof(T), out _))
        {
            return Encoding.UTF8.GetBytes(Convert.ToString(value, CultureInfo.InvariantCulture)!);
        }

        return JsonSerializer.SerializeToUtf8Bytes(value, TypeInfo<T>());
    }

    internal static TimeSpan NormalizeExpiry(TimeSpan ttl, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        if (ttl == TimeSpan.MaxValue)
        {
            return ttl;
        }

        var lifetime = ttl < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : ttl;
        var requestedExpiry = now + lifetime;
        var expiryUnixSeconds = requestedExpiry.ToUnixTimeSeconds();
        if (requestedExpiry.UtcDateTime.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            expiryUnixSeconds = checked(expiryUnixSeconds + 1);
        }

        // Aerx converts this duration to an absolute Unix-second deadline; ceiling it avoids early expiry.
        return DateTimeOffset.FromUnixTimeSeconds(expiryUnixSeconds) - now;
    }

    private static NotSupportedException CounterOperationsNotSupported() =>
        new("Memcached cache counter operations are not supported. Use a Memory or Redis store.");

    private static void EnsureSuccess(MemcachedClientResult result, string operation, CancellationToken cancellationToken)
    {
        EnsureNotCancelled(result, operation, cancellationToken);
        if (result.OperationDisabled)
        {
            throw new InvalidOperationException($"Memcached {operation} is disabled.");
        }

        if (!result.Success)
        {
            throw new InvalidOperationException($"Memcached {operation} failed.");
        }
    }

    private static void EnsureSuccess<T>(
        MemcachedClientValueResult<T> result,
        string operation,
        CancellationToken cancellationToken)
    {
        EnsureNotCancelled(result, operation, cancellationToken);
        if (result.OperationDisabled)
        {
            throw new InvalidOperationException($"Memcached {operation} is disabled.");
        }

        if (!result.Success)
        {
            throw new InvalidOperationException($"Memcached {operation} failed: {result.ErrorMessage}");
        }
    }

    private static void EnsureNotCancelled(MemcachedClientResult result, string operation, CancellationToken cancellationToken)
    {
        if (result.RequestCancelled || cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException($"Memcached {operation} was cancelled.", cancellationToken);
        }
    }

    private static void EnsureNotCancelled<T>(
        MemcachedClientValueResult<T> result,
        string operation,
        CancellationToken cancellationToken)
    {
        if (result.RequestCancelled || cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException($"Memcached {operation} was cancelled.", cancellationToken);
        }
    }

    private static bool TryGetIntegralType(Type type, out Type integralType)
    {
        integralType = Nullable.GetUnderlyingType(type) ?? type;
        return integralType == typeof(long) || integralType == typeof(int) || integralType == typeof(short)
            || integralType == typeof(sbyte) || integralType == typeof(ulong) || integralType == typeof(uint)
            || integralType == typeof(ushort) || integralType == typeof(byte);
    }
}
