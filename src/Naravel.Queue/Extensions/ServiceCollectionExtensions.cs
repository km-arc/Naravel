using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Hosting;
using Naravel.Foundation;
using Naravel.Queue.Batching;
using Naravel.Queue.Dispatch;
using Naravel.Queue.Drivers;
using Naravel.Queue.Failed;
using Naravel.Queue.Options;
using Naravel.Queue.Serialization;
using System.Text.Json;
using Naravel.Queue.Worker;

namespace Naravel.Queue.Extensions;

/// <summary>Dependency injection registration extensions for Naravel.Queue.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>Registers a hosted service that reconciles persisted batches left in Dispatching state.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional scan, age-threshold and lock-lease settings.</param>
    /// <returns>The same collection.</returns>
    /// <remarks>
    /// <para><b>Laravel equivalent:</b> background recovery of partially published queue batches.</para>
    /// <para><b>Why it exists:</b> a process can stop after persisting a batch or publishing only some of its members.</para>
    /// <para><b>What was intentionally not ported:</b> the service cannot make independent broker writes atomic.</para>
    /// </remarks>
    public static IServiceCollection AddQueueBatchReconciler(
        this IServiceCollection services,
        Action<BatchReconcilerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IBatchDispatchLock, LocalBatchDispatchLock>();
        if (configure is not null) services.Configure(configure);
        services.AddHostedService<BatchReconcilerHostedService>();
        return services;
    }

    /// <summary>
    /// Registers Naravel.Queue core services (manager, driver registry, dispatcher, serializer, batch
    /// tracking) bound from the "NaravelQueue" configuration section. Chain .AddMemoryDriver(configuration)/
    /// .AddRedisDriver(configuration)/... afterwards to register the drivers your stores actually use.
    /// </summary>
    public static IServiceCollection AddQueue(this IServiceCollection services, IConfiguration configuration, string sectionName = "NaravelQueue")
    {
        services.Configure<QueueOptions>(configuration.GetSection(sectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.AddNaravelManager<QueueManager, IQueueDriver, QueueOptions>();
        services.TryAddSingleton(configuration);
        services.TryAddSingleton<IJobTypeRegistry>(sp => new JobTypeRegistry(sp.GetRequiredService<IOptions<JobTypeRegistryOptions>>()));
        services.TryAddSingleton(_ => new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        services.TryAddSingleton<IJobSerializer, JsonJobSerializer>();
        services.TryAddSingleton<IJobDispatcher, JobDispatcher>();
        services.TryAddSingleton<IBatchMemberDispatcher>(sp => sp.GetRequiredService<IJobDispatcher>() as IBatchMemberDispatcher
            ?? throw new InvalidOperationException("The registered IJobDispatcher does not implement IBatchMemberDispatcher; batch reconciliation requires a publisher."));
        services.TryAddSingleton<IBatchDispatchLock, LocalBatchDispatchLock>();
        services.TryAddSingleton<IJobMessageFactory>(sp => sp.GetRequiredService<IJobDispatcher>() as IJobMessageFactory
            ?? throw new InvalidOperationException("The registered IJobDispatcher does not implement IJobMessageFactory; register an IJobMessageFactory yourself to use transactional enqueue."));
        services.TryAddSingleton<IFailedJobStore, InMemoryFailedJobStore>();
        services.TryAddSingleton<FailedJobManager>();
        services.TryAddSingleton<BatchCallbackRegistry>();
        services.TryAddSingleton<IBatchRepository>(sp => new InMemoryBatchRepository(sp.GetRequiredService<BatchCallbackRegistry>()));
        return services;
    }

    /// <summary>
    /// Registers a background worker (queue:work equivalent) as a hosted service. Call this once per
    /// worker you want running in this process - e.g. once per connection, or with different queue
    /// lists for priority separation.
    /// </summary>
    public static IServiceCollection AddQueueWorker(this IServiceCollection services, Action<QueueWorkerOptions>? configure = null)
    {
        var options = new QueueWorkerOptions();
        configure?.Invoke(options);

        // Use a factory + ActivatorUtilities (instead of a plain DI-registered options singleton) so that
        // calling AddQueueWorker(...) multiple times - e.g. one worker per connection/priority - correctly
        // gives each worker its own options instance, rather than every worker resolving the last one registered.
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
            ActivatorUtilities.CreateInstance<QueueWorkerService>(sp, options));

        return services;
    }
}
