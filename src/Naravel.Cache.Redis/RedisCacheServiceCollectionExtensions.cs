using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Cache.Extensions;
using Naravel.Redis;
using StackExchange.Redis;

namespace Naravel.Cache.Redis;

/// <summary>Registration of Redis cache and lock stores.</summary>
public static class RedisCacheServiceCollectionExtensions
{
    /// <summary>The key of the optional <see cref="System.Text.Json.JsonSerializerOptions"/> that every Redis cache store uses for its JSON values (keyed service; register it for trimming or Native AOT).</summary>
    public const string SerializerOptionsKey = "Naravel.Cache.Redis.Json";

    /// <summary>
    /// Registers every Redis store configured under the Cache section. A store names a shared connection with <c>Connection</c> (a <c>Redis:Stores</c> name) or, as before,
    /// carries its own <c>ConnectionString</c>; equal strings share one connection. The store and its lock use the same connection, which <c>Naravel.Redis</c> owns.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The application configuration (also read for the <c>Redis</c> section).</param>
    /// <param name="sectionName">The cache section, <c>Cache</c> by default.</param>
    public static IServiceCollection AddNaravelRedisCache(this IServiceCollection services, IConfiguration configuration, string sectionName = "Cache")
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        services.AddNaravelRedis(configuration);
        return services.AddCacheDriver(configuration, "redis",
            (provider, store) =>
            {
                var database = ParseDatabase(store);
                return new RedisCacheStore(
                    store.Key,
                    Resolve(provider, store),
                    store["Prefix"] ?? store.Key,
                    database,
                    serializerOptions: provider.GetKeyedService<System.Text.Json.JsonSerializerOptions>(SerializerOptionsKey));
            },
            (provider, store) =>
            {
                var database = ParseDatabase(store);
                return new RedisLock(
                    Resolve(provider, store),
                    store["Prefix"] ?? store.Key,
                    database,
                    provider.GetService<TimeProvider>());
            },
            sectionName);
    }

    private static int ParseDatabase(IConfigurationSection store)
    {
        var raw = store["Database"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return -1;
        }

        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var database) && database >= -1)
        {
            return database;
        }

        throw new InvalidOperationException(
            $"Redis store '{store.Key}' has invalid Database '{raw}'; expected an integer greater than or equal to -1.");
    }

    private static Func<CancellationToken, Task<IConnectionMultiplexer>> Resolve(IServiceProvider provider, IConfigurationSection store)
    {
        var redis = provider.GetRequiredService<RedisManager>();
        var connection = store["Connection"] is { Length: > 0 } name
            ? redis.Connection(name)
            : redis.FromConnectionString(store["ConnectionString"] ?? throw new InvalidOperationException($"Redis store '{store.Key}' requires Connection or ConnectionString."));
        return cancellationToken => redis.GetMultiplexerAsync(connection.Name, cancellationToken);
    }
}
