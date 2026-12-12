using System.Security.Cryptography;
using System.Text;
using Naravel.Cache;
using Naravel.Cache.Abstractions;
using Naravel.Cache.Diagnostics;
using StackExchange.Redis;

namespace Naravel.Cache.Redis;

/// <summary>Redis lock using an atomic hash lease and persistent fencing counter.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the Redis implementation of <c>Cache::lock()</c>.</para>
/// <para><b>Why it exists:</b> it coordinates owners across Redis clients and issues per-name increasing fencing tokens.</para>
/// <para><b>What was intentionally not ported:</b> force release; ownership can only be changed with the matching owner token.</para>
/// </remarks>
public sealed class RedisLock : ICacheLock, IDisposable
{
    // RedisCacheStore skips keys in this namespace when flushing ordinary cache entries.
    internal const string KeyNamespace = "lock:";

    private const string AcquireScript = """
        local owner = redis.call('hget', KEYS[1], 'owner')
        if owner then
            if owner == ARGV[1] then
                local leaseOwner = redis.call('hget', KEYS[1], 'leaseOwner')
                if not leaseOwner then
                    return {-1, ''}
                end
                redis.call('pexpire', KEYS[1], ARGV[3])
                return {redis.call('hget', KEYS[1], 'fence'), leaseOwner}
            end
            return {0, ''}
        end
        local fence = redis.call('incr', KEYS[2])
        redis.call('hset', KEYS[1], 'owner', ARGV[1], 'leaseOwner', ARGV[2], 'fence', fence)
        redis.call('pexpire', KEYS[1], ARGV[3])
        return {fence, ARGV[2]}
        """;

    private const string ReleaseScript = """
        if redis.call('hget', KEYS[1], 'leaseOwner') == ARGV[1] then
            return redis.call('del', KEYS[1])
        end
        return 0
        """;

    private const string RenewScript = """
        if redis.call('hget', KEYS[1], 'leaseOwner') == ARGV[1] then
            return redis.call('pexpire', KEYS[1], ARGV[2])
        end
        return 0
        """;

    private readonly Func<CancellationToken, Task<IConnectionMultiplexer>> _getMultiplexer;
    private readonly IConnectionMultiplexer? _ownedMultiplexer;
    private readonly int _databaseNumber;
    private readonly string _keyPrefix;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates a Redis lock provider.</summary>
    /// <param name="multiplexer">The Redis connection.</param>
    /// <param name="prefix">The key prefix.</param>
    /// <param name="database">The Redis database number, or -1 for the connection default.</param>
    /// <param name="ownsConnection"><see langword="true"/> when this instance disposes <paramref name="multiplexer"/>.</param>
    /// <param name="timeProvider">The clock used for background lease renewal.</param>
    public RedisLock(
        IConnectionMultiplexer multiplexer,
        string prefix,
        int database = -1,
        bool ownsConnection = true,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(multiplexer);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        _ownedMultiplexer = ownsConnection ? multiplexer : null;
        _getMultiplexer = _ => Task.FromResult(multiplexer);
        _databaseNumber = database;
        _keyPrefix = prefix.TrimEnd(':') + ":" + KeyNamespace + "v2:";
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal RedisLock(
        Func<CancellationToken, Task<IConnectionMultiplexer>> getMultiplexer,
        string prefix,
        int database = -1,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(getMultiplexer);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        _getMultiplexer = getMultiplexer;
        _databaseNumber = database;
        _keyPrefix = prefix.TrimEnd(':') + ":" + KeyNamespace + "v2:";
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Always <see langword="true"/> because Redis coordinates clients that share the same database.</summary>
    public bool IsShared => true;

    /// <summary>Tokens are monotonic while the Redis counter persists; failover or rollback can regress it.</summary>
    public FencingGuarantee FencingGuarantee => FencingGuarantee.MonotonicWhileCounterPersists;

    /// <inheritdoc />
    public bool SupportsFencing => FencingGuarantee != FencingGuarantee.None;

    /// <inheritdoc />
    public async Task<CacheLockLease?> AcquireAsync(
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
            var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
            var keys = GetKeys(name);
            var milliseconds = Math.Max(1L, (long)Math.Ceiling(ttl.TotalMilliseconds));
            var candidateLeaseOwner = Guid.NewGuid().ToString("N");
            var result = (RedisResult[]?)await database.ScriptEvaluateAsync(
                AcquireScript,
                new RedisKey[] { keys.Lease, keys.Counter },
                new RedisValue[] { ownerToken, candidateLeaseOwner, milliseconds }).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Redis returned no result for the lock acquisition script.");
            var fence = (long)result[0];

            if (fence == -1)
                throw new InvalidOperationException(
                    "This Redis lock has a legacy lease without a generation token; retry after its existing TTL expires.");

            if (fence <= 0)
            {
                activity?.SetTag("naravel.cache.outcome", "contended");
                CacheTelemetry.RecordLockOperation("acquire", "contended");
                return null;
            }

            var leaseOwnerToken = (string?)result[1]
                ?? throw new InvalidOperationException("Redis acquired a lock without returning its lease generation token.");
            activity?.SetTag("naravel.cache.outcome", "acquired");
            CacheTelemetry.RecordLockOperation("acquire", "acquired");
            return CacheLockLease.Create(this, name, leaseOwnerToken, fence, ttl, _timeProvider, acquisitionTimestamp);
        }
        catch
        {
            RecordFailure(activity, "acquire");
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<bool> ReleaseAsync(string name, string ownerToken, CancellationToken cancellationToken = default)
    {
        using var activity = CacheTelemetry.StartLockActivity("release");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentException.ThrowIfNullOrWhiteSpace(ownerToken);
            var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
            var keys = GetKeys(name);
            var result = (long)await database.ScriptEvaluateAsync(
                ReleaseScript,
                new RedisKey[] { keys.Lease },
                new RedisValue[] { ownerToken }).ConfigureAwait(false);
            var released = result == 1;
            RecordResult(activity, "release", released ? "released" : "not-owner");
            return released;
        }
        catch
        {
            RecordFailure(activity, "release");
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<bool> RenewAsync(string name, string ownerToken, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        using var activity = CacheTelemetry.StartLockActivity("renew");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateNameAndTtl(name, ttl);
            ArgumentException.ThrowIfNullOrWhiteSpace(ownerToken);
            var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
            var keys = GetKeys(name);
            var milliseconds = Math.Max(1L, (long)Math.Ceiling(ttl.TotalMilliseconds));
            var result = (long)await database.ScriptEvaluateAsync(
                RenewScript,
                new RedisKey[] { keys.Lease },
                new RedisValue[] { ownerToken, milliseconds }).ConfigureAwait(false);
            var renewed = result == 1;
            RecordResult(activity, "renew", renewed ? "renewed" : "not-owner");
            return renewed;
        }
        catch
        {
            RecordFailure(activity, "renew");
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _ownedMultiplexer?.Dispose();
    }

    private async Task<IDatabase> GetDatabaseAsync(CancellationToken cancellationToken) =>
        (await _getMultiplexer(cancellationToken).ConfigureAwait(false)).GetDatabase(_databaseNumber);

    internal (RedisKey Lease, RedisKey Counter) GetKeys(string name)
        => GetKeys(_keyPrefix, name);

    internal static (RedisKey Lease, RedisKey Counter) GetKeys(string keyPrefix, string name)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))).ToLowerInvariant();
        var hashTag = "{" + digest + "}";
        return (keyPrefix + hashTag + ":lease", keyPrefix + hashTag + ":fence");
    }

    private static void ValidateNameAndTtl(string name, TimeSpan ttl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
    }

    private static void RecordResult(System.Diagnostics.Activity? activity, string operation, string outcome)
    {
        activity?.SetTag("naravel.cache.outcome", outcome);
        CacheTelemetry.RecordLockOperation(operation, outcome);
    }

    private static void RecordFailure(System.Diagnostics.Activity? activity, string operation)
    {
        activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
        activity?.SetTag("naravel.cache.outcome", "failure");
        CacheTelemetry.RecordLockOperation(operation, "failure");
    }
}
