using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Naravel.Queue.Drivers;
using Naravel.Queue.Extensions;
using Naravel.Queue.Failed;
using Naravel.Queue.Batching;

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

    /// <summary>Registers <see cref="DatabaseJobEnqueuer"/> for transactional enqueue (PDR-023). Needs <c>AddQueue</c> (it provides the message factory).</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddTransactionalEnqueue(this IServiceCollection services)
    {
        services.TryAddSingleton<DatabaseJobEnqueuer>();
        return services;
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
