using System.Globalization;
using System.Text;
using Naravel.Cache.Abstractions;

namespace Naravel.Cache.Tagging;

/// <summary>Invalidates keys through random, bounded per-tag generation tokens instead of scanning the backing store.</summary>
/// <remarks><b>Laravel equivalent:</b> <c>Cache::tags(...)</c>; works on stores without pattern-delete support.</remarks>
public sealed class TaggedCacheStore : ICacheStore
{
    private const string TagVersionPrefix = "__naravel_tag_version:";
    private readonly ICacheStore _inner;
    private readonly string[] _tags;
    private readonly Func<CacheOptions> _options;

    /// <summary>Creates a tagged view over an existing store or scope.</summary>
    public TaggedCacheStore(ICacheStore inner, IEnumerable<string> tags)
        : this(inner, tags, () => new CacheOptions())
    {
    }

    /// <summary>Creates a tagged view whose lifetime is read from live cache options.</summary>
    public TaggedCacheStore(ICacheStore inner, IEnumerable<string> tags, Func<CacheOptions> options)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(options);
        _inner = inner;
        _options = options;
        _tags = tags.Select(tag => tag?.Trim()).Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()!;
        if (_tags.Length == 0) throw new ArgumentException("At least one non-empty cache tag is required.", nameof(tags));
    }

    /// <inheritdoc />
    public string Name => _inner.Name;

    private async Task<string> BuildKeyAsync(string key, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var maxTaggedTtl = _options().MaxTaggedTtl;
        if (maxTaggedTtl <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("CacheOptions.MaxTaggedTtl must be positive.");
        }

        var builder = new StringBuilder();
        builder.Append('t').Append(_tags.Length.ToString(CultureInfo.InvariantCulture)).Append(':');
        for (var index = 0; index < _tags.Length; index++)
        {
            var tag = _tags[index];
            var versionKey = TagVersionPrefix + tag;
            var (found, version) = await _inner.TryGetAsync<string>(versionKey, cancellationToken).ConfigureAwait(false);
            var current = found && !string.IsNullOrWhiteSpace(version)
                ? version
                : Guid.NewGuid().ToString("N");
            if (!found)
            {
                await _inner.SetAsync(versionKey, current, maxTaggedTtl + TimeSpan.FromDays(1), cancellationToken).ConfigureAwait(false);
            }
            builder
                .Append(tag.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(tag)
                .Append('@')
                .Append(current)
                .Append(':');
        }

        return builder
            .Append(key.Length.ToString(CultureInfo.InvariantCulture))
            .Append(':')
            .Append(key)
            .ToString();
    }

    /// <inheritdoc />
    public async Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default) =>
        await _inner.TryGetAsync<T>(await BuildKeyAsync(key, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task SetAsync<T>(string key, T value, TimeSpan? ttl, CancellationToken cancellationToken = default)
    {
        var maxTaggedTtl = _options().MaxTaggedTtl;
        if (maxTaggedTtl <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("CacheOptions.MaxTaggedTtl must be positive.");
        }
        if (ttl is { } lifetime)
        {
            if (lifetime <= TimeSpan.Zero)
            {
                await _inner.RemoveAsync(await BuildKeyAsync(key, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                return;
            }
            if (lifetime > maxTaggedTtl)
            {
                throw new ArgumentOutOfRangeException(nameof(ttl), lifetime, "The tagged TTL exceeds CacheOptions.MaxTaggedTtl.");
            }
        }
        var builtKey = await BuildKeyAsync(key, cancellationToken).ConfigureAwait(false);
        foreach (var tag in _tags)
        {
            var versionKey = TagVersionPrefix + tag;
            var (found, version) = await _inner.TryGetAsync<string>(versionKey, cancellationToken).ConfigureAwait(false);
            if (found && !string.IsNullOrWhiteSpace(version))
            {
                await _inner.SetAsync(versionKey, version, maxTaggedTtl + TimeSpan.FromDays(1), cancellationToken).ConfigureAwait(false);
            }
        }
        await _inner.SetAsync(builtKey, value, ttl ?? maxTaggedTtl, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> RemoveAsync(string key, CancellationToken cancellationToken = default) =>
        await _inner.RemoveAsync(await BuildKeyAsync(key, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
        await _inner.ExistsAsync(await BuildKeyAsync(key, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<long> IncrementAsync(string key, long by, CancellationToken cancellationToken = default) =>
        await _inner.IncrementAsync(await BuildKeyAsync(key, cancellationToken).ConfigureAwait(false), by, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<long> IncrementAsync(string key, long by, TimeSpan ttl, CancellationToken cancellationToken = default) =>
        await _inner.IncrementAsync(await BuildKeyAsync(key, cancellationToken).ConfigureAwait(false), by, ttl, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<long> DecrementAsync(string key, long by, CancellationToken cancellationToken = default) =>
        await _inner.DecrementAsync(await BuildKeyAsync(key, cancellationToken).ConfigureAwait(false), by, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        foreach (var tag in _tags)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var maxTaggedTtl = _options().MaxTaggedTtl;
            await _inner.SetAsync(
                TagVersionPrefix + tag,
                Guid.NewGuid().ToString("N"),
                maxTaggedTtl + TimeSpan.FromDays(1),
                cancellationToken).ConfigureAwait(false);
        }
    }
}
