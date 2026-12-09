using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Queue.Drivers;
using Naravel.Queue.Extensions;
using Naravel.Redis;
using Naravel.Queue.Serialization;
using StackExchange.Redis;

namespace Naravel.Queue.Redis;

/// <summary>
/// Redis-backed driver - the closest equivalent to Laravel's "redis" queue driver.
/// Data layout per queue (all keys prefixed "netqueue:{queue}:"):
///   messages       HASH   id -> json envelope (source of truth for message content)
///   delayed        ZSET   id, score = AvailableAt (unix ms)          - jobs not due yet
///   ready:{0..9}   LIST   id                                          - one list per priority bucket, 9 = highest
///   reserved       ZSET   id, score = reservation deadline (unix ms)  - jobs currently being worked on
///
/// There is no failed list: a message that exhausted its attempts is removed from the keys above, and the record of the failure is the
/// worker's <c>IFailedJobStore</c> (owner decision AD-018, option B). Older versions also pushed the envelope onto a <c>failed</c> LIST
/// (<c>netqueue:{queue}:failed</c>) that nothing read or trimmed; those lists are not touched and can be deleted (see the CHANGELOG).
/// 
/// PopAsync first promotes any due delayed jobs and reclaims any reserved jobs whose visibility
/// timeout expired (e.g. because the worker crashed) back onto the ready lists - a bonus feature
/// on top of what Laravel's own redis driver does out of the box.
/// 
/// Fencing: every Pop stamps the message with a fresh <c>ReservationId</c>. Ack/Release/Fail only act while the stored
/// token still matches, and a reclaim clears it, so a worker whose reservation expired cannot delete or re-queue the
/// copy that another worker now owns. Messages without a token keep the previous unfenced behaviour.
/// </summary>
public class RedisQueueDriver : IQueueDriver, IDisposable
{
    private readonly Func<CancellationToken, Task<IConnectionMultiplexer>> _getMultiplexer;
    private readonly IConnectionMultiplexer? _ownedMultiplexer;
    private readonly int _databaseNumber;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _visibilityTimeout;
    /// <inheritdoc />
    public TimeSpan? VisibilityTimeout => _visibilityTimeout;

    /// <summary>Creates the driver.</summary>
    /// <param name="mux">The Redis connection.</param>
    /// <param name="timeProvider">The clock used for queue availability and reservation timestamps.</param>
    /// <param name="visibilityTimeout">How long a popped message stays reserved before it can be reclaimed. It must be greater than zero: with zero or a negative value
    /// every reservation would count as expired at once, and a second worker could take a message while the first still runs it.</param>
    /// <param name="ownsConnection">
    /// <see langword="true"/> when <see cref="Dispose"/> should dispose <paramref name="mux"/>; <see langword="false"/> (the default, as before: the driver never closed the connection it was
    /// given) when the caller or <c>Naravel.Redis</c> owns it. The leak of a connection the driver opened itself is fixed because <c>AddRedisDriver</c> now borrows it from <c>Naravel.Redis</c>.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="visibilityTimeout"/> is zero or negative. No driver is created, so <paramref name="mux"/> is not
    /// disposed even when <paramref name="ownsConnection"/> is <see langword="true"/>; the caller still owns it.</exception>
    public RedisQueueDriver(IConnectionMultiplexer mux, TimeSpan visibilityTimeout, bool ownsConnection = false, TimeProvider? timeProvider = null)
    {
        if (visibilityTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(visibilityTimeout), visibilityTimeout, "The visibility timeout must be greater than zero.");

        _ownedMultiplexer = ownsConnection ? mux : null;
        _getMultiplexer = _ => Task.FromResult(mux);
        _databaseNumber = -1;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _visibilityTimeout = visibilityTimeout;
    }

    internal RedisQueueDriver(
        Func<CancellationToken, Task<IConnectionMultiplexer>> getMultiplexer,
        TimeSpan visibilityTimeout,
        TimeProvider timeProvider)
    {
        if (visibilityTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(visibilityTimeout), visibilityTimeout, "The visibility timeout must be greater than zero.");

        ArgumentNullException.ThrowIfNull(getMultiplexer);
        _getMultiplexer = getMultiplexer;
        _databaseNumber = -1;
        _timeProvider = timeProvider;
        _visibilityTimeout = visibilityTimeout;
    }

    /// <summary>Disposes the connection when the driver owns it; a borrowed connection is left to its owner.</summary>
    public void Dispose()
    {
        _ownedMultiplexer?.Dispose();

        GC.SuppressFinalize(this);
    }

    internal Task<IConnectionMultiplexer> GetMultiplexerAsync(CancellationToken cancellationToken = default) =>
        _getMultiplexer(cancellationToken);

    private async Task<IDatabase> GetDatabaseAsync(CancellationToken cancellationToken) =>
        (await _getMultiplexer(cancellationToken).ConfigureAwait(false)).GetDatabase(_databaseNumber);

    private static string MessagesKey(string q) => $"netqueue:{q}:messages";
    private static string DelayedKey(string q) => $"netqueue:{q}:delayed";
    private static string ReadyKey(string q, int priority) => $"netqueue:{q}:ready:{Math.Clamp(priority, 0, 9)}";
    private static string ReservedKey(string q) => $"netqueue:{q}:reserved";

    private const string PushScript = """
        redis.call('HSET', KEYS[1], ARGV[1], ARGV[2])
        if tonumber(ARGV[3]) > tonumber(ARGV[4]) then
            redis.call('ZADD', KEYS[2], ARGV[3], ARGV[1])
        else
            redis.call('RPUSH', KEYS[3], ARGV[1])
        end
        return 1
        """;

    private const string PopScript = """
        local now = tonumber(ARGV[1])
        local expired = redis.call('ZRANGEBYSCORE', KEYS[2], '-inf', now, 'LIMIT', 0, 128)
        for _, id in ipairs(expired) do
            if redis.call('ZREM', KEYS[2], id) == 1 then
                local json = redis.call('HGET', KEYS[1], id)
                if json then
                    local message = cjson.decode(json)
                    local priority = math.max(0, math.min(9, tonumber(message.Priority) or 0))
                    redis.call('RPUSH', KEYS[13 - priority], id)
                end
            end
        end

        expired = redis.call('ZRANGEBYSCORE', KEYS[3], '-inf', now, 'LIMIT', 0, 128)
        for _, id in ipairs(expired) do
            if redis.call('ZREM', KEYS[3], id) == 1 then
                local json = redis.call('HGET', KEYS[1], id)
                if json then
                    local message = cjson.decode(json)
                        message.Attempts = (tonumber(message.Attempts) or 0) + 1
                        message.ReservationId = nil
                        redis.call('HSET', KEYS[1], id, cjson.encode(message))
                    local priority = math.max(0, math.min(9, tonumber(message.Priority) or 0))
                    redis.call('RPUSH', KEYS[13 - priority], id)
                end
            end
        end

        for index = 4, 13 do
            while true do
                local id = redis.call('LPOP', KEYS[index])
                if not id then break end
                local json = redis.call('HGET', KEYS[1], id)
                if json then
                    local message = cjson.decode(json)
                    message.ReservedAt = ARGV[3]
                    message.ReservationId = ARGV[4]
                    local updated = cjson.encode(message)
                    redis.call('HSET', KEYS[1], id, updated)
                    redis.call('ZADD', KEYS[3], ARGV[2], id)
                    return updated
                end
            end
        end
        return false
        """;

    // The ReservationId and live reserved deadline are checked with the terminal change in one script.
    private const string AckScript = """
        if ARGV[2] == '' then return 0 end
        local current = redis.call('HGET', KEYS[2], ARGV[1])
        if not current then return 0 end
        local stored = cjson.decode(current)
        local deadline = redis.call('ZSCORE', KEYS[1], ARGV[1])
        if stored.ReservationId ~= ARGV[2] or not deadline or tonumber(deadline) <= tonumber(ARGV[3]) then return 0 end
        redis.call('ZREM', KEYS[1], ARGV[1])
        redis.call('HDEL', KEYS[2], ARGV[1])
        return 1
        """;

    private const string ReleaseScript = """
        if ARGV[6] == '' then return 0 end
        local current = redis.call('HGET', KEYS[2], ARGV[1])
        if not current then return 0 end
        local stored = cjson.decode(current)
        local deadline = redis.call('ZSCORE', KEYS[1], ARGV[1])
        if stored.ReservationId ~= ARGV[6] or not deadline or tonumber(deadline) <= tonumber(ARGV[7]) then return 0 end
        redis.call('ZREM', KEYS[1], ARGV[1])
        redis.call('HSET', KEYS[2], ARGV[1], ARGV[2])
        if tonumber(ARGV[4]) > tonumber(ARGV[5]) then
            redis.call('ZADD', KEYS[3], ARGV[4], ARGV[1])
        else
            redis.call('RPUSH', KEYS[4], ARGV[1])
        end
        return 1
        """;

    private const string FailScript = """
        if ARGV[2] == '' then return 0 end
        local current = redis.call('HGET', KEYS[2], ARGV[1])
        if not current then return 0 end
        local stored = cjson.decode(current)
        local deadline = redis.call('ZSCORE', KEYS[1], ARGV[1])
        if stored.ReservationId ~= ARGV[2] or not deadline or tonumber(deadline) <= tonumber(ARGV[3]) then return 0 end
        redis.call('ZREM', KEYS[1], ARGV[1])
        redis.call('HDEL', KEYS[2], ARGV[1])
        return 1
        """;

    /// <inheritdoc />
    public async Task PushAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        if (message.CreatedAt == default) message.CreatedAt = now;
        if (message.AvailableAt == default) message.AvailableAt = now;

        var db = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        var nowMs = now.ToUnixTimeMilliseconds();
        await db.ScriptEvaluateAsync(PushScript,
            [MessagesKey(message.Queue), DelayedKey(message.Queue), ReadyKey(message.Queue, message.Priority)],
            [message.Id, QueueEnvelopeJson.Serialize(message), message.AvailableAt.ToUnixTimeMilliseconds(), nowMs]);
    }

    /// <inheritdoc />
    public async Task<QueuedMessage?> PopAsync(string queue, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var db = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        var reservationDurationMs = Math.Max(1L, (long)Math.Ceiling(_visibilityTimeout.TotalMilliseconds));
        var result = await db.ScriptEvaluateAsync(PopScript,
            [MessagesKey(queue), DelayedKey(queue), ReservedKey(queue),
                ReadyKey(queue, 9), ReadyKey(queue, 8), ReadyKey(queue, 7), ReadyKey(queue, 6), ReadyKey(queue, 5),
                ReadyKey(queue, 4), ReadyKey(queue, 3), ReadyKey(queue, 2), ReadyKey(queue, 1), ReadyKey(queue, 0)],
            [nowMs, nowMs + reservationDurationMs, now.ToString("O"),
                Guid.NewGuid().ToString("N")]);
        if (result.IsNull) return null;
        return QueueEnvelopeJson.Deserialize((string)result!);
    }

    /// <inheritdoc />
    public async Task AckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => await TryAckAsync(message, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> TryAckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var db = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var result = await db.ScriptEvaluateAsync(AckScript,
            [ReservedKey(message.Queue), MessagesKey(message.Queue)],
            [message.Id, message.ReservationId ?? string.Empty, nowMs]);
        return (long)result == 1;
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
        => await TryReleaseAsync(message, delay, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> TryReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var db = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        message.ReservedAt = null;
        var now = _timeProvider.GetUtcNow();
        message.AvailableAt = now + delay;
        var nowMs = now.ToUnixTimeMilliseconds();
        var (reservationId, envelope) = SerializeWithoutReservation(message);
        var result = await db.ScriptEvaluateAsync(ReleaseScript,
            [ReservedKey(message.Queue), MessagesKey(message.Queue), DelayedKey(message.Queue), ReadyKey(message.Queue, message.Priority)],
            [message.Id, envelope, message.AvailableAt.ToUnixTimeMilliseconds(), message.AvailableAt.ToUnixTimeMilliseconds(), nowMs, reservationId, nowMs]);
        return (long)result == 1;
    }

    /// <inheritdoc />
    public async Task FailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => await TryFailAsync(message, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> TryFailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var db = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var result = await db.ScriptEvaluateAsync(FailScript,
            [ReservedKey(message.Queue), MessagesKey(message.Queue)],
            [message.Id, message.ReservationId ?? string.Empty, nowMs]);
        return (long)result == 1;
    }

    // The stored envelope of a released message must not carry the old token, but the caller's object keeps it:
    // a stale worker that releases and then fails the same instance must stay fenced for both calls.
    private static (string ReservationId, string Envelope) SerializeWithoutReservation(QueuedMessage message)
    {
        var reservationId = message.ReservationId;
        message.ReservationId = null;
        try { return (reservationId ?? string.Empty, QueueEnvelopeJson.Serialize(message)); }
        finally { message.ReservationId = reservationId; }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Like the other methods of this driver, it checks the token before it sends a command: a token that is already cancelled throws
    /// <see cref="OperationCanceledException"/> before any request is made, and the token is checked before each read-only count,
    /// so a cancelled caller stops the loop between requests. StackExchange.Redis takes no token, so a request that has already been sent is not
    /// interrupted: its answer is awaited and the caller learns the outcome even if the token is cancelled meanwhile (owner decision AD-020, option A).
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before a request was sent.</exception>
    public async Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var db = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        long ready = 0;
        for (var p = 0; p <= 9; p++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ready += await db.ListLengthAsync(ReadyKey(queue, p));
        }
        var delayedKey = DelayedKey(queue);
        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        cancellationToken.ThrowIfCancellationRequested();
        var dueDelayed = await db.SortedSetLengthAsync(
            delayedKey, double.NegativeInfinity, nowMs);
        cancellationToken.ThrowIfCancellationRequested();
        var delayed = await db.SortedSetLengthAsync(
            delayedKey, nowMs, double.PositiveInfinity, Exclude.Start);
        ready += dueDelayed;
        cancellationToken.ThrowIfCancellationRequested();
        var reserved = await db.SortedSetLengthAsync(ReservedKey(queue));
        return new QueueSizes(ready, delayed, reserved);
    }

    /// <inheritdoc />
    public async Task<long> SizeAsync(string queue, CancellationToken cancellationToken = default)
    {
        var sizes = await GetSizesAsync(queue, cancellationToken).ConfigureAwait(false);
        return sizes.Ready + sizes.Delayed;
    }
}

/// <summary>Dependency injection registration for the Redis queue driver.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the "redis" driver for every configured store whose "Driver" is "redis". A store names a shared connection with "Connection" (a <c>Redis:Stores</c> name) or, as before,
    /// carries its own "ConnectionString"; equal strings share one connection, which <c>Naravel.Redis</c> owns and disposes. Reads "VisibilityTimeoutSeconds" (default 300), which must be greater than zero.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the store is first resolved (not when this method runs) if its "VisibilityTimeoutSeconds" is zero, negative or NaN: the message names the store
    /// and the setting, and no connection is opened for it. A value that is not a number at all still throws <see cref="FormatException"/>, as before.
    /// </exception>
    public static IServiceCollection AddRedisDriver(this IServiceCollection services, IConfiguration configuration, string sectionName = "NaravelQueue")
    {
        services.AddNaravelRedis(configuration);
        return services.AddQueueDriver(configuration, "redis", (provider, store) =>
        {
            var configured = store.GetOrDefault("VisibilityTimeoutSeconds", "300");
            var visibilitySeconds = double.Parse(configured);
            if (!(visibilitySeconds > 0)) // written this way so that NaN is refused too; checked before a connection is opened
                throw new InvalidOperationException(
                    $"The Redis queue store '{store.Key}' has VisibilityTimeoutSeconds '{configured}', which is not greater than zero. " +
                    "Set it above the longest job; the default is 300.");
            var redis = provider.GetRequiredService<RedisManager>();
            var connection = store["Connection"] is { Length: > 0 } name
                ? redis.Connection(name)
                : redis.FromConnectionString(store.GetRequired("ConnectionString"));
            return new RedisQueueDriver(
                cancellationToken => redis.GetMultiplexerAsync(connection.Name, cancellationToken),
                TimeSpan.FromSeconds(visibilitySeconds),
                provider.GetRequiredService<TimeProvider>());
        }, sectionName);
    }
}
