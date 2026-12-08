using Microsoft.EntityFrameworkCore;
using Naravel.Queue.Dispatch;
using Naravel.Queue.Jobs;

namespace Naravel.Queue.Database;

/// <summary>
/// Adds a job to the caller's own <see cref="DbContext"/> so it commits (or rolls back) together with the business changes in the same
/// <c>SaveChanges</c> or transaction (PDR-023). The existing database queue worker is the relay: it already polls <c>QueueJobs</c>.
/// <para>
/// <b>Contract:</b> the context must map the jobs table (<c>ConfigureQueueJobs</c>); nothing is sent until the caller saves; delivery stays
/// at-least-once, so jobs stay idempotent. <see cref="IUniqueJob"/> is rejected (its gate lives in the cache and cannot join a database
/// transaction); chains and batches are not supported here. The selected Database store identity is persisted for chain and retry routing;
/// a conflicting job or dispatch connection override is rejected.
/// </para>
/// <para><b>Laravel equivalent:</b> dispatching after a database transaction commits, which Laravel supports with <c>afterCommit</c>.</para>
/// <para><b>Why it exists:</b> tracking the job row in the caller's context closes the lost-job and phantom-job gaps without a separate relay.</para>
/// <para><b>Not ported:</b> this is not a generic broker outbox and does not add transactional dispatch for Redis, Kafka, or RabbitMQ.</para>
/// </summary>
public sealed class DatabaseJobEnqueuer
{
    private readonly IJobMessageFactory _factory;
    private readonly string _storeName;

    /// <summary>Initializes the enqueuer with the message factory registered by <c>AddQueue</c> and its owning Database store.</summary>
    /// <param name="factory">Builds the message envelope exactly as the dispatcher does.</param>
    /// <param name="storeName">The configured Database queue store that owns the jobs table.</param>
    public DatabaseJobEnqueuer(IJobMessageFactory factory, string storeName)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        _factory = factory;
        _storeName = storeName;
    }

    /// <summary>Tracks the job in <paramref name="context"/>; it is sent when the caller commits. Performs no I/O.</summary>
    /// <param name="context">The caller's context, which maps the jobs table.</param>
    /// <param name="job">The job to enqueue.</param>
    /// <param name="configure">Optional per-dispatch options (queue, attempts, delay, priority).</param>
    /// <returns>The job id.</returns>
    /// <exception cref="ArgumentException">The job is an <see cref="IUniqueJob"/>.</exception>
    /// <exception cref="InvalidOperationException">The context does not map the jobs table, or the job/dispatch options select a different queue connection.</exception>
    public string Enqueue(DbContext context, IJob job, Action<DispatchOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(job);
        if (job is IUniqueJob)
            throw new ArgumentException($"{job.GetType().Name} implements IUniqueJob, whose gate cannot join a database transaction. Dispatch it with IJobDispatcher after the commit.", nameof(job));
        if (job is Job baseJob)
            EnsureConnectionMatches(baseJob.Connection);
        if (context.Model.FindEntityType(typeof(JobRecord)) is null)
            throw new InvalidOperationException($"{context.GetType().Name} does not map the queue jobs table. Call modelBuilder.ConfigureQueueJobs() in OnModelCreating.");

        var message = _factory.CreateMessage(job, options =>
        {
            configure?.Invoke(options);
            EnsureConnectionMatches(options.Connection);
            options.OnConnection(_storeName);
        });
        message.Connection = _storeName;
        context.Set<JobRecord>().Add(JobRecordMapper.ToRecord(message));
        return message.Id;
    }

    private void EnsureConnectionMatches(string? connectionName)
    {
        if (connectionName is not null && !string.Equals(connectionName, _storeName, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Transactional enqueue is bound to Database store '{_storeName}' and cannot use queue connection '{connectionName}'.");
    }
}
