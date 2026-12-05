using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Naravel.Foundation;
using Naravel.Redis;
using StackExchange.Redis;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration for <c>Naravel.Redis</c>.</summary>
public static class RedisServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="RedisManager"/> and one named connection for every <c>Redis:Stores:&lt;name&gt;</c>. The default connection is also injectable as <see cref="IRedisConnection"/>.
    /// </summary>
    /// <remarks>
    /// <para><b>Laravel equivalent:</b> the Redis service provider and <c>redis.*</c> connections.</para>
    /// <para><b>Why it exists:</b> named connections shared by Cache, Queue and your own code, with one owner for disposal (PDR-010). The multiplexer is opened asynchronously on
    /// first use; by default configured connections are warmed during host startup. Tests can replace the opener by registering a
    /// <c>Func&lt;ConfigurationOptions, Task&lt;IConnectionMultiplexer&gt;&gt;</c>.</para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <param name="sectionName">The configuration section, <c>Redis</c> by default.</param>
    public static IServiceCollection AddNaravelRedis(this IServiceCollection services, IConfiguration configuration, string sectionName = "Redis")
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        if (services.Any(descriptor => descriptor.ServiceType == typeof(RedisManager)))
        {
            return services; // already registered, for example by AddNaravelRedisCache
        }

        var section = configuration.GetSection(sectionName);
        services.Configure<RedisOptions>(section);
        services.AddNaravelManager<RedisManager, IRedisConnection, RedisOptions>();
        services.TryAddSingleton<Func<ConfigurationOptions, Task<IConnectionMultiplexer>>>(_ =>
            async options => await ConnectionMultiplexer.ConnectAsync(options).ConfigureAwait(false));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RedisConnectionWarmupService>());

        foreach (var store in section.GetSection("Stores").GetChildren())
        {
            if (store.Key.StartsWith(RedisManager.ImplicitPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Redis connection name '{store.Key}' is reserved: names starting with '{RedisManager.ImplicitPrefix}' belong to connections created from a connection string.");
            }

            services.AddNaravelDriver<IRedisConnection>(store.Key, provider => RedisManager.OpenConfigured(provider, store.Key));
        }

        return services;
    }
}

internal sealed class RedisConnectionWarmupService(
    RedisManager manager,
    IOptionsMonitor<RedisOptions> options,
    ILogger<RedisConnectionWarmupService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var current = options.CurrentValue;
        if (!current.ConnectOnStartup)
        {
            return;
        }

        try
        {
            await manager.WarmUpAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (current.FailFastOnStartup)
            {
                throw;
            }

            logger.LogWarning(
                "Redis startup warm-up failed with {ExceptionType}; the host will start and subsequent Redis operations will retry.",
                exception.GetType().Name);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
