using System.Text.Json;
using System.Diagnostics;
using Naravel.Queue.Batching;
using Naravel.Queue.Diagnostics;
using Naravel.Queue.Drivers;
using Naravel.Queue.Jobs;
using Naravel.Queue.Serialization;

namespace Naravel.Queue.Dispatch;

/// <summary>Wire format for a single link in a chain, stored inside QueuedMessage.ChainedJobPayload.</summary>
/// <param name="JobType">The serializer type name used to reconstruct the job.</param>
/// <param name="Payload">The serialized job payload.</param>
public record ChainLink(string JobType, string Payload);

/// <summary>Default <see cref="IJobDispatcher"/> that serializes jobs into <see cref="QueuedMessage"/> envelopes and pushes them to the selected queue connection.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the queue bus dispatcher.</para>
/// <para><b>Why it exists:</b> it centralizes job serialization, routing, batching and queue publication.</para>
/// <para><b>What was intentionally not ported:</b> it does not make publication across queue drivers transactional.</para>
/// </remarks>
public class JobDispatcher : IJobDispatcher, IJobMessageFactory, IBatchMemberDispatcher
{
    private readonly QueueManager _manager;
    private readonly IJobSerializer _serializer;
    private readonly IJobTypeRegistry _jobTypes;
    private readonly IBatchRepository _batchRepository;
    private readonly IUniqueJobGate? _uniqueGate;
    private readonly TimeProvider _timeProvider;
    private readonly IBatchDispatchLock? _batchDispatchLock;

    /// <summary>Initializes a new instance of the <see cref="JobDispatcher"/> class from the queue manager, serializer, job type registry, batch repository, clock and optional unique-job gate.</summary>
    public JobDispatcher(
        QueueManager manager,
        IJobSerializer serializer,
        IJobTypeRegistry jobTypes,
        IBatchRepository batchRepository,
        IUniqueJobGate? uniqueGate = null,
        TimeProvider? timeProvider = null,
        IBatchDispatchLock? batchDispatchLock = null)
    {
        _uniqueGate = uniqueGate;
        _manager = manager;
        _serializer = serializer;
        _jobTypes = jobTypes;
        _batchRepository = batchRepository;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _batchDispatchLock = batchDispatchLock;
    }

    /// <inheritdoc />
    public async Task<string?> DispatchAsync(IJob job, Action<DispatchOptions>? configure = null, CancellationToken cancellationToken = default)
    {
        var options = BuildOptions(job, configure);
        var message = BuildMessage(job, options);
        var driver = _manager.Connection(options.Connection);

        if (job is not IUniqueJob unique)
        {
            await driver.PushAsync(message, cancellationToken);
            return message.Id;
        }

        var gate = _uniqueGate ?? throw new InvalidOperationException(
            $"{job.GetType().Name} implements IUniqueJob, but no IUniqueJobGate is registered, so uniqueness cannot be enforced. " +
            "Call services.AddQueueCoordination() (package Naravel.Queue.Coordination, which needs AddNaravelCache()).");

        var ownerToken = message.UniqueOwnerToken
            ?? throw new InvalidOperationException("A unique job was created without its owner token.");
        var releaseOwnerToken = await gate.TryAcquireForDispatchAsync(
            unique.UniqueKey, ownerToken, unique.UniqueFor, cancellationToken).ConfigureAwait(false);
        if (releaseOwnerToken is null)
            return null;

        try
        {
            await driver.PushAsync(message, cancellationToken);
        }
        catch
        {
            // The job never reached the queue, so nothing would ever release this key: free it now instead of
            // blocking every later dispatch until the TTL runs out.
            try { await gate.ReleaseAsync(unique.UniqueKey, releaseOwnerToken, CancellationToken.None); }
            catch { /* the original push failure is the error the caller needs; the TTL is the fallback */ }
            throw;
        }
        return message.Id;
    }

    /// <inheritdoc />
    public JobChain Chain(params IJob[] jobs)
    {
        RejectUniqueJobs(jobs, "a chain");
        return new(this, jobs);
    }

    private static void RejectUniqueJobs(IEnumerable<IJob> jobs, string container)
    {
        var unique = jobs.OfType<IUniqueJob>().FirstOrDefault();
        if (unique is not null)
            throw new ArgumentException(
                $"{unique.GetType().Name} implements IUniqueJob and cannot be part of {container}: a rejected duplicate would stall the sequence. Dispatch it on its own.",
                "jobs");
    }

    /// <inheritdoc />
    public async Task<string> DispatchChainAsync(IReadOnlyList<IJob> remainingJobs, Action<DispatchOptions>? configure, CancellationToken cancellationToken)
    {
        if (remainingJobs.Count == 0)
            throw new ArgumentException("Chain has no jobs left to dispatch.", nameof(remainingJobs));
        RejectUniqueJobs(remainingJobs, "a chain");

        var head = remainingJobs[0];
        var options = BuildOptions(head, configure);
        var message = BuildMessage(head, options);

        if (remainingJobs.Count > 1)
        {
            var rest = remainingJobs.Skip(1)
                .Select(CreateChainLink)
                .ToList();
            message.ChainedJobPayload = JsonSerializer.Serialize(rest, QueueJsonContext.Default.ChainLinks);
        }

        var driver = _manager.Connection(options.Connection);
        await driver.PushAsync(message, cancellationToken);
        return message.Id;
    }

    /// <inheritdoc />
    public async Task<QueueBatch> BatchAsync(
        IEnumerable<IJob> jobs,
        Action<DispatchOptions>? configure = null,
        Action<BatchOptions>? batchConfigure = null,
        CancellationToken cancellationToken = default)
    {
        var jobList = jobs.ToList();
        if (jobList.Count == 0)
            throw new ArgumentException("A batch needs at least one job.", nameof(jobs));
        var batchOptions = new BatchOptions();
        batchConfigure?.Invoke(batchOptions);

        var batch = new QueueBatch { TotalJobs = jobList.Count, AllowFailures = batchOptions.AllowFailures };
        var messages = new List<QueuedMessage>(jobList.Count);
        for (var index = 0; index < jobList.Count; index++)
        {
            var options = BuildOptions(jobList[index], configure);
            var message = BuildMessage(jobList[index], options);
            message.Id = string.Concat(batch.Id, "-", index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            message.BatchId = batch.Id;
            messages.Add(message);
        }

        using var activity = QueueTelemetry.ActivitySource.StartActivity("queue.batch.dispatch", ActivityKind.Producer);
        activity?.SetTag("messaging.batch.id", batch.Id);
        var dispatchStartedAt = _timeProvider.GetUtcNow();
        await _batchRepository.RegisterDispatchAsync(batch, batchOptions, messages, dispatchStartedAt, cancellationToken);

        var lease = _batchDispatchLock is null
            ? null
            : await _batchDispatchLock.TryAcquireAsync(batch.Id, cancellationToken);
        if (_batchDispatchLock is not null && lease is null)
        {
            var persisted = await _batchRepository.GetAsync(batch.Id, cancellationToken);
            activity?.SetStatus(ActivityStatusCode.Error);
            activity?.SetTag("error.type", nameof(PartialBatchDispatchException));
            QueueTelemetry.BatchReconciliationFailures.Add(1, new KeyValuePair<string, object?>("failure", "lock_unavailable"));
            throw new PartialBatchDispatchException(batch.Id, persisted?.DispatchMembers ?? Array.Empty<BatchDispatchMember>());
        }

        using var leaseCancellation = lease is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.CancellationToken);
        try
        {
            await _batchRepository.ReconcileAsync(
                batch.Id,
                lease?.FencingToken,
                PublishAsync,
                leaseCancellation?.Token ?? cancellationToken);
            QueueTelemetry.BatchReconciliations.Add(1, new KeyValuePair<string, object?>("operation", "initial"));
            return await _batchRepository.GetAsync(batch.Id, cancellationToken) ?? batch;
        }
        catch (PartialBatchDispatchException)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            activity?.SetTag("error.type", nameof(PartialBatchDispatchException));
            QueueTelemetry.BatchReconciliationFailures.Add(1, new KeyValuePair<string, object?>("failure", "partial"));
            throw;
        }
        catch (OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            activity?.SetTag("error.type", nameof(OperationCanceledException));
            QueueTelemetry.BatchReconciliationFailures.Add(1, new KeyValuePair<string, object?>("failure", "cancelled"));
            throw;
        }
        catch (Exception exception)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            activity?.SetTag("error.type", exception.GetType().Name);
            QueueTelemetry.BatchReconciliationFailures.Add(1, new KeyValuePair<string, object?>("failure", "dispatch"));
            throw;
        }
        finally
        {
            if (lease is not null) await lease.DisposeAsync();
        }
    }

    /// <inheritdoc />
    public async Task<bool> PublishAsync(QueuedMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = QueueTelemetry.ActivitySource.StartActivity("queue.batch.member.publish", ActivityKind.Producer);
        try
        {
            var jobType = _serializer.ResolveType(message.JobType);
            if (_serializer.Deserialize(message.Payload, jobType) is not IJob job)
                throw new InvalidOperationException("The persisted batch member did not deserialize to a queue job.");

            if (job is IUniqueJob unique)
            {
                var gate = _uniqueGate ?? throw new InvalidOperationException(
                    $"{job.GetType().Name} implements IUniqueJob, but no IUniqueJobGate is registered, so uniqueness cannot be enforced. " +
                    "Call services.AddQueueCoordination() (package Naravel.Queue.Coordination, which needs AddNaravelCache()).");
                var ownerToken = message.UniqueOwnerToken
                    ?? throw new InvalidOperationException("A unique batch job was created without its owner token.");
                if (!await gate.TryAcquireAsync(unique.UniqueKey, ownerToken, unique.UniqueFor, renewWhileHeld: false, cancellationToken))
                {
                    QueueTelemetry.BatchDispatchMembers.Add(1, new KeyValuePair<string, object?>("outcome", "unique_conflict"));
                    return false;
                }
            }

            var driver = _manager.Connection(message.Connection);
            if (driver is IIdempotentQueueDriver idempotent)
                await idempotent.PushIfAbsentAsync(message, cancellationToken);
            else
                await driver.PushAsync(message, cancellationToken);
            QueueTelemetry.BatchDispatchMembers.Add(1, new KeyValuePair<string, object?>("outcome", "published"));
            return true;
        }
        catch (Exception exception)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            activity?.SetTag("error.type", exception.GetType().Name);
            QueueTelemetry.BatchDispatchMembers.Add(1, new KeyValuePair<string, object?>("outcome", "failed"));
            throw;
        }
    }

    /// <inheritdoc />
    public QueuedMessage CreateMessage(IJob job, Action<DispatchOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        return BuildMessage(job, BuildOptions(job, configure));
    }

    private static DispatchOptions BuildOptions(IJob job, Action<DispatchOptions>? configure)
    {
        var options = new DispatchOptions();
        if (job is Job baseJob)
        {
            if (baseJob.Queue != null) options.OnQueue(baseJob.Queue);
            if (baseJob.Connection != null) options.OnConnection(baseJob.Connection);
            options.WithMaxAttempts(baseJob.MaxAttempts);
        }
        configure?.Invoke(options);
        return options;
    }

    private ChainLink CreateChainLink(IJob job)
    {
        _jobTypes.Register(job.GetType());
        return new ChainLink(_serializer.GetTypeName(job.GetType()), _serializer.Serialize(job));
    }

    private QueuedMessage BuildMessage(IJob job, DispatchOptions options)
    {
        _jobTypes.Register(job.GetType());
        return new QueuedMessage
        {
            JobType = _serializer.GetTypeName(job.GetType()),
            Payload = _serializer.Serialize(job),
            Connection = options.Connection ?? _manager.DefaultConnectionName,
            Queue = options.Queue ?? "default",
            MaxAttempts = options.MaxAttempts ?? (job as Job)?.MaxAttempts ?? 3,
            CreatedAt = _timeProvider.GetUtcNow(),
            AvailableAt = options.ResolveAvailableAt(_timeProvider),
            Priority = options.Priority,
            TraceParent = Activity.Current?.Id,
            TraceState = Activity.Current?.TraceStateString,
            UniqueOwnerToken = job is IUniqueJob ? Guid.NewGuid().ToString("N") : null
        };
    }
}
