using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Naravel.Cache;
using Naravel.Cache.Abstractions;

namespace Naravel.Routing.Cache;

/// <summary>
/// An <see cref="IThrottleStore"/> over <see cref="ICacheStore.IncrementAsync(string, long, TimeSpan, CancellationToken)"/> (PDR-024).
/// </summary>
/// <remarks>
/// <para>
/// <b>Algorithm:</b> a fixed window aligned to the clock. The window index is <c>bucket = floor(UtcNow / window)</c> and goes into the
/// key, so one atomic increment is the whole attempt: <c>Allowed = count &lt;= limit</c>, <c>Remaining = limit - count</c>,
/// <c>RetryAfter = window - (UtcNow mod window)</c>. There is no stored window start, no read and no lock, so a burst from one
/// subject does not queue on anything. A rejected attempt is counted too (the counter says how many tried).
/// </para>
/// <para>
/// <b>Key:</b> <c>throttle:{lowercase hex SHA-256 of the partition key}:{bucket}</c>. The partition key contains the endpoint name and
/// the client address, so it is hashed: the key has a fixed length (at most 93 characters) and only characters that every
/// counter-capable cache provider accepts (Memcached is cache-only and does not support counters). The cache store adds its own prefix in front.
/// </para>
/// <para>Memcached cannot back shared throttling: its counter operations are unsupported under MCD-003. Use Memory or Redis.</para>
/// <para>
/// <b>Clock:</b> every instance computes the bucket from its own clock, so instances must keep their clocks within the usual NTP
/// skew; a skew of a few milliseconds moves the window boundary for that instance by that much and does nothing else. As with every
/// fixed window, a caller can use the limit at the end of one window and again at the start of the next, up to twice the limit in a
/// short time.
/// </para>
/// <para>
/// <b>Expiry:</b> the counter expires one window after its first increment (the cache sets an expiry only when it
/// creates the key), which is never before the bucket ends and at most one window after it. The key is already unreachable by then,
/// because the next bucket has another key.
/// </para>
/// </remarks>
internal sealed class CacheThrottleStore : IThrottleStore, IDisposable
{
    // Naravel.Cache creates a store on first use (and recreates it after a configuration reload), and a provider may connect
    // while doing that (Naravel.Redis opens the connection synchronously, and a second caller that asks for the same store
    // meanwhile waits for it on its own thread). Two things follow:
    //  - The throttle guard bounds a store call with StoreTimeout only from the moment the call returns a task, so the creation
    //    (both initial and after a configuration reload) must not run on the caller's thread: it runs once, on a pool thread, and
    //    every attempt that arrives meanwhile awaits that one task. A burst of requests therefore holds one pool thread (the one
    //    connecting), not one per request, and the thread that connecting needs is never queued behind waiting threads.
    //  - A failed creation is not remembered: the next attempt starts a new one (the breaker in front decides how often that is).
    // Once a store has been created, the lookup is a dictionary read and the request path has no extra hop until configuration reloads.
    private readonly CacheManager _caches;
    private readonly string _storeName;
    private readonly TimeProvider _time;
    private readonly IDisposable? _optionsSubscription;
    private readonly object _gate = new();
    private Task<ICacheStore>? _opening;
    private volatile bool _opened;
    private long _generation;

    public CacheThrottleStore(
        CacheManager caches,
        string storeName,
        TimeProvider time,
        IOptionsMonitor<CacheOptions>? cacheOptions = null)
    {
        _caches = caches;
        _storeName = storeName;
        _time = time;
        _optionsSubscription = cacheOptions?.OnChange((_, name) =>
        {
            if (string.IsNullOrEmpty(name))
            {
                OnCacheOptionsChanged();
            }
        });
    }

    public async ValueTask<ThrottleDecision> AttemptAsync(
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(partitionKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitLimit);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);

        // Read the clock once, before the store call: the bucket and the time left in it must describe the same window even when the
        // call is slow.
        var ticks = _time.GetUtcNow().UtcTicks;
        var bucket = ticks / window.Ticks;
        var untilNextWindow = TimeSpan.FromTicks(window.Ticks - (ticks % window.Ticks));

        var store = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var count = await store
            .IncrementAsync(BuildKey(partitionKey, bucket), 1, window, cancellationToken)
            .ConfigureAwait(false);

        var remaining = (int)Math.Clamp(permitLimit - count, 0L, permitLimit);
        return count <= permitLimit
            ? new ThrottleDecision(true, remaining, TimeSpan.Zero)
            : new ThrottleDecision(false, 0, untilNextWindow);
    }

    internal static string BuildKey(string partitionKey, long bucket)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(partitionKey));
        return string.Concat("throttle:", Convert.ToHexStringLower(hash), ":", bucket.ToString(CultureInfo.InvariantCulture));
    }

    public void Dispose() => _optionsSubscription?.Dispose();

    private void OnCacheOptionsChanged()
    {
        lock (_gate)
        {
            _generation++;
            _opened = false;
            _opening = null;
        }
    }

    private async ValueTask<ICacheStore> OpenAsync(CancellationToken cancellationToken)
    {
        if (_opened)
        {
            return _caches.Store(_storeName);
        }

        Task<ICacheStore> opening;
        long generation;
        lock (_gate)
        {
            if (_opened)
            {
                return _caches.Store(_storeName);
            }

            generation = _generation;
            opening = _opening ??= Task.Run(() => OpenOnce(generation), CancellationToken.None);
        }

        // WaitAsync lets a caller whose client went away stop waiting without cancelling the creation the others are waiting for.
        var store = await opening.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (generation == _generation && ReferenceEquals(_opening, opening))
            {
                _opened = true;
            }
        }

        return store;
    }

    private ICacheStore OpenOnce(long generation)
    {
        try
        {
            return _caches.Store(_storeName);
        }
        catch
        {
            // Every attempt waiting for this creation gets this failure; the next attempt starts a new one.
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _opening = null;
                }
            }

            throw;
        }
    }
}
