using Aer.Memcached.Client.Interfaces;

namespace Naravel.Cache.Memcached;

internal sealed class MemcachedExpirationCalculator(TimeProvider timeProvider) : IExpirationCalculator
{
    private const long MaximumRelativeExpirySeconds = 30L * 24 * 60 * 60;
    private const uint ExpiredExpiry = (uint)(MaximumRelativeExpirySeconds + 1);
    private static readonly TimeSpan SafetyMargin = TimeSpan.FromSeconds(1);

    public uint GetExpiration(string key, TimeSpan? expirationTime) =>
        GetExpiration(expirationTime, timeProvider.GetUtcNow());

    public Dictionary<string, uint> GetExpiration(IEnumerable<string> keys, TimeSpan? expirationTime)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var expiration = GetExpiration(expirationTime, timeProvider.GetUtcNow());
        return keys.ToDictionary(key => key, _ => expiration);
    }

    public Dictionary<string, uint> GetExpiration(IDictionary<string, TimeSpan?> expirationMap)
    {
        ArgumentNullException.ThrowIfNull(expirationMap);
        var now = timeProvider.GetUtcNow();
        return expirationMap.ToDictionary(entry => entry.Key, entry => GetExpiration(entry.Value, now));
    }

    public Dictionary<string, uint> GetExpiration(IEnumerable<string> keys, DateTimeOffset? expirationTime)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var expiration = GetExpiration(expirationTime, timeProvider.GetUtcNow());
        return keys.ToDictionary(key => key, _ => expiration);
    }

    public Dictionary<string, uint> GetExpiration(IDictionary<string, DateTimeOffset?> expirationMap)
    {
        ArgumentNullException.ThrowIfNull(expirationMap);
        var now = timeProvider.GetUtcNow();
        return expirationMap.ToDictionary(entry => entry.Key, entry => GetExpiration(entry.Value, now));
    }

    private uint GetExpiration(TimeSpan? expirationTime, DateTimeOffset now)
    {
        if (expirationTime is null || expirationTime == TimeSpan.Zero || expirationTime == TimeSpan.MaxValue)
        {
            return 0;
        }

        if (expirationTime <= TimeSpan.Zero)
        {
            return ExpiredExpiry;
        }

        var roundedSeconds = CeilingSeconds(expirationTime.Value);
        if (roundedSeconds < MaximumRelativeExpirySeconds)
        {
            return checked((uint)(roundedSeconds + 1));
        }

        var maximumDuration = DateTimeOffset.MaxValue - now - SafetyMargin;
        if (expirationTime.Value > maximumDuration)
        {
            throw UnrepresentableExpiry(nameof(expirationTime));
        }

        return ToAbsoluteExpiry(now + expirationTime.Value + SafetyMargin, nameof(expirationTime));
    }

    private uint GetExpiration(DateTimeOffset? expirationTime, DateTimeOffset now)
    {
        if (expirationTime is null || expirationTime == DateTimeOffset.MaxValue)
        {
            return 0;
        }

        if (expirationTime <= now)
        {
            return ExpiredExpiry;
        }

        var roundedSeconds = CeilingSeconds(expirationTime.Value - now);
        if (roundedSeconds < MaximumRelativeExpirySeconds)
        {
            return checked((uint)(roundedSeconds + 1));
        }

        if (expirationTime.Value > DateTimeOffset.MaxValue - SafetyMargin)
        {
            throw UnrepresentableExpiry(nameof(expirationTime));
        }

        return ToAbsoluteExpiry(expirationTime.Value + SafetyMargin, nameof(expirationTime));
    }

    private static long CeilingSeconds(TimeSpan duration)
    {
        var seconds = duration.Ticks / TimeSpan.TicksPerSecond;
        return duration.Ticks % TimeSpan.TicksPerSecond == 0 ? seconds : seconds + 1;
    }

    private static uint ToAbsoluteExpiry(DateTimeOffset expirationTime, string parameterName)
    {
        var unixSeconds = expirationTime.ToUnixTimeSeconds();
        if (expirationTime.UtcDateTime.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            unixSeconds++;
        }

        if (unixSeconds > uint.MaxValue)
        {
            throw UnrepresentableExpiry(parameterName);
        }

        if (unixSeconds <= MaximumRelativeExpirySeconds)
        {
            return ExpiredExpiry;
        }

        return (uint)unixSeconds;
    }

    private static ArgumentOutOfRangeException UnrepresentableExpiry(string parameterName) =>
        new(parameterName, "The Memcached expiry protocol cannot represent this absolute deadline.");
}
