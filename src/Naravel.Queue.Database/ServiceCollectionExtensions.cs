using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Naravel.Queue.Batching;
using Naravel.Queue.Dispatch;
using Naravel.Queue.Drivers;
using Naravel.Queue.Extensions;
using Naravel.Queue.Failed;
using Naravel.Queue.Options;

namespace Naravel.Queue.Database;

/// <summary>Extension methods that register the database-backed queue services.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>Registers an EF Core-backed persistent batch repository using the application's context factory.</summary>
    public static IServiceCollection AddDatabaseBatchRepository<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        services.Replace(ServiceDescriptor.Singleton<IBatchRepository>(sp =>
            new DatabaseBatchRepository<TContext>(
                sp.GetRequiredService<IDbContextFactory<TContext>>(),
                sp.GetRequiredService<BatchCallbackRegistry>())));
        return services;
    }

    /// <summary>Registers an EF Core-backed persistent failed-job store using the application's context factory.</summary>
    public static IServiceCollection AddDatabaseFailedJobStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        services.TryAddSingleton(TimeProvider.System);
        services.Replace(ServiceDescriptor.Singleton<IFailedJobStore>(sp =>
            new DatabaseFailedJobStore<TContext>(
                sp.GetRequiredService<IDbContextFactory<TContext>>(),
                sp.GetRequiredService<TimeProvider>())));
        return services;
    }

    /// <summary>Registers <see cref="DatabaseJobEnqueuer"/> for transactional enqueue, bound to one configured Database store (PDR-023).</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="storeName">The Database store name. When omitted, the configured default must be the only Database store.</param>
    /// <returns>The same collection.</returns>
    /// <exception cref="InvalidOperationException">The selected store is missing, is not a Database store, or an unambiguous default cannot be selected.</exception>
    public static IServiceCollection AddNaravelDatabaseEnqueuer(this IServiceCollection services, string? storeName = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (storeName is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        if (services.Any(descriptor => descriptor.ServiceType == typeof(DatabaseJobEnqueuer)))
            throw new InvalidOperationException("AddNaravelDatabaseEnqueuer can be called only once; select one Database store.");

        services.AddSingleton<DatabaseJobEnqueuer>(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            var defaultStoreName = sp.GetRequiredService<IOptions<QueueOptions>>().Value.Default;
            var selectedStoreName = ResolveDatabaseStoreName(configuration, defaultStoreName, storeName);
            return new DatabaseJobEnqueuer(
                sp.GetRequiredService<IJobMessageFactory>(),
                selectedStoreName);
        });
        services.AddSingleton<IHostedService, DatabaseJobEnqueuerStartupValidator>();
        return services;
    }

    private static string ResolveDatabaseStoreName(
        IConfiguration configuration,
        string? defaultStoreName,
        string? requestedStoreName)
    {
        var stores = configuration.GetSection("NaravelQueue:Stores").GetChildren().ToArray();
        if (requestedStoreName is not null)
        {
            var selected = stores.SingleOrDefault(store => string.Equals(store.Key, requestedStoreName, StringComparison.Ordinal));
            if (selected is null)
                throw new InvalidOperationException(
                    $"Database queue store '{requestedStoreName}' is not configured under NaravelQueue:Stores.");
            if (!string.Equals(selected["Driver"], "database", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Queue store '{requestedStoreName}' is not a Database store; its Driver must be 'database'.");
            return selected.Key;
        }

        var databaseStores = stores
            .Where(store => string.Equals(store["Driver"], "database", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (databaseStores.Length > 1)
            throw new InvalidOperationException(
                "Several Database queue stores are configured; pass the intended store name to AddNaravelDatabaseEnqueuer.");

        var defaultStore = stores.SingleOrDefault(store => string.Equals(store.Key, defaultStoreName, StringComparison.Ordinal));
        if (defaultStore is null ||
            !string.Equals(defaultStore["Driver"], "database", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "The default queue store is not a configured Database store; pass a Database store name to AddNaravelDatabaseEnqueuer.");

        return defaultStore.Key;
    }

    /// <summary>
    /// Registers the "database" driver against the given DbContext type, for every configured store whose
    /// "Driver" is "database". You must separately register
    /// <c>services.AddDbContextFactory&lt;TContext&gt;(options => options.UseSqlServer/UseNpgsql/UseSqlite(...))</c>
    /// and add <c>modelBuilder.ConfigureQueueJobs();</c> to that context's OnModelCreating, then create a migration.
    /// Reads each matching store's own "VisibilityTimeoutSeconds" (default 300), which must be greater than zero. The connection string itself
    /// lives on your DbContext, not in this configuration.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the store is first resolved (not when this method runs) if its "VisibilityTimeoutSeconds" is zero, negative or NaN: the message names
    /// the store and the setting. A value that is not a number at all still throws <see cref="FormatException"/>, as before.
    /// </exception>
    /// <remarks>
    /// Known limitation: every store using the "database" driver against the same <typeparamref name="TContext"/>
    /// shares the same underlying table with no store/connection column, so two "database" stores are only
    /// useful if you also gave them different <c>DbContext</c> types (two calls to this method with different
    /// <typeparamref name="TContext"/>). See docs/en/queue.md "Limitations".
    /// </remarks>
    public static IServiceCollection AddDatabaseDriver<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] TContext>(this IServiceCollection services, IConfiguration configuration, string sectionName = "NaravelQueue")
        where TContext : DbContext
        => services.AddQueueDriver(configuration, "database", (sp, store) =>
        {
            var configured = store.GetOrDefault("VisibilityTimeoutSeconds", "300");
            var visibilitySeconds = double.Parse(configured);
            if (!(visibilitySeconds > 0)) // written this way so that NaN is refused too
                throw new InvalidOperationException(
                    $"The Database queue store '{store.Key}' has VisibilityTimeoutSeconds '{configured}', which is not greater than zero. " +
                    "Set it above the longest job; the default is 300.");
            var contextFactory = sp.GetRequiredService<IDbContextFactory<TContext>>();
            return new DatabaseQueueDriver<TContext>(contextFactory, TimeSpan.FromSeconds(visibilitySeconds), sp.GetRequiredService<TimeProvider>());
        }, sectionName);
}

internal sealed class DatabaseJobEnqueuerStartupValidator(DatabaseJobEnqueuer enqueuer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(enqueuer);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
