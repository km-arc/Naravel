using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Naravel.Queue.Batching;
using Naravel.Queue.Drivers;
using Naravel.Queue.Serialization;

namespace Naravel.Queue.Database;

/// <summary>Persistent batch tracking using the application's EF Core context.</summary>
/// <remarks><b>Laravel equivalent:</b> queue batch repository. It exists for restart-safe batch state; it does not own the application DbContext or persist delegates.</remarks>
public sealed class DatabaseBatchRepository<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] TContext> : IPrunableBatchRepository where TContext : DbContext
{
    private readonly IDbContextFactory<TContext> _contextFactory;
    private readonly BatchCallbackRegistry _callbacks;

    /// <summary>Initializes the repository with the context factory and the registry used to resolve batch callbacks.</summary>
    public DatabaseBatchRepository(IDbContextFactory<TContext> contextFactory, BatchCallbackRegistry callbacks)
    {
        _contextFactory = contextFactory;
        _callbacks = callbacks;
    }

    /// <inheritdoc />
    public async Task RegisterAsync(QueueBatch batch, BatchOptions options, CancellationToken cancellationToken)
    {
        EnsurePersistable(options);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        batch.AllowFailures = options.AllowFailures;
        batch.DispatchStatus = BatchDispatchStatus.Dispatched;
        batch.DispatchMembers = Array.Empty<BatchDispatchMember>();
        db.Set<QueueBatchRecord>().Add(new QueueBatchRecord
        {
            Id = batch.Id,
            TotalJobs = batch.TotalJobs,
            AllowFailures = options.AllowFailures,
            ThenCallbacks = QueueEnvelopeJson.SerializeCallbacks(options.ThenCallbacks),
            CatchCallbacks = QueueEnvelopeJson.SerializeCallbacks(options.CatchCallbacks),
            FinallyCallbacks = QueueEnvelopeJson.SerializeCallbacks(options.FinallyCallbacks)
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task RegisterDispatchAsync(
        QueueBatch batch,
        BatchOptions options,
        IReadOnlyList<QueuedMessage> messages,
        DateTimeOffset dispatchStartedAt,
        CancellationToken cancellationToken)
    {
        EnsurePersistable(options);
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count != batch.TotalJobs)
            throw new ArgumentException("The persisted batch member count must equal TotalJobs.", nameof(messages));

        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        batch.AllowFailures = options.AllowFailures;
        batch.DispatchStatus = BatchDispatchStatus.Dispatching;
        batch.DispatchStartedAt = dispatchStartedAt;
        var record = new QueueBatchRecord
        {
            Id = batch.Id,
            TotalJobs = batch.TotalJobs,
            AllowFailures = options.AllowFailures,
            ThenCallbacks = QueueEnvelopeJson.SerializeCallbacks(options.ThenCallbacks),
            CatchCallbacks = QueueEnvelopeJson.SerializeCallbacks(options.CatchCallbacks),
            FinallyCallbacks = QueueEnvelopeJson.SerializeCallbacks(options.FinallyCallbacks)
        };
        var members = new List<QueueBatchMemberRecord>(messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (!string.Equals(message.BatchId, batch.Id, StringComparison.Ordinal))
                throw new ArgumentException("Every persisted batch message must carry the batch id.", nameof(messages));
            members.Add(new QueueBatchMemberRecord
            {
                BatchId = batch.Id,
                Index = index,
                JobId = message.Id,
                Envelope = QueueEnvelopeJson.Serialize(message),
                Status = BatchDispatchStatus.Dispatching,
                DispatchStartedAt = dispatchStartedAt
            });
        }

        db.Set<QueueBatchRecord>().Add(record);
        db.Set<QueueBatchMemberRecord>().AddRange(members);
        await db.SaveChangesAsync(cancellationToken);
        batch.DispatchMembers = members.Select(member =>
            new BatchDispatchMember(member.Index, member.JobId, member.Status)).ToArray();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetDispatchingBatchIdsAsync(
        DateTimeOffset dispatchStartedBefore,
        CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Set<QueueBatchMemberRecord>().AsNoTracking()
            .Where(member => member.Status == BatchDispatchStatus.Dispatching
                && member.DispatchStartedAt <= dispatchStartedBefore)
            .Select(member => member.BatchId)
            .Distinct()
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task ReconcileAsync(
        string batchId,
        long? fencingToken,
        Func<QueuedMessage, CancellationToken, Task<bool>> publishMemberAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publishMemberAsync);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var membersQuery = db.Set<QueueBatchMemberRecord>()
            .Where(member => member.BatchId == batchId && member.Status == BatchDispatchStatus.Dispatching);
        if (fencingToken.HasValue)
        {
            if (await membersQuery.AnyAsync(member => member.FencingToken > fencingToken, cancellationToken))
                throw new OperationCanceledException("The batch dispatch fencing token is stale.", cancellationToken);
            await membersQuery.Where(member => member.FencingToken == null || member.FencingToken < fencingToken)
                .ExecuteUpdateAsync(update => update.SetProperty(member => member.FencingToken, fencingToken), cancellationToken);
        }

        var pending = await membersQuery.OrderBy(member => member.Index).AsNoTracking().ToListAsync(cancellationToken);
        foreach (var member in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            QueuedMessage? message;
            try
            {
                message = QueueEnvelopeJson.Deserialize(member.Envelope);
            }
            catch (Exception)
            {
                throw await CreatePartialExceptionAsync(batchId, CancellationToken.None);
            }
            if (message is null)
                throw await CreatePartialExceptionAsync(batchId, cancellationToken);

            bool published;
            try
            {
                published = await publishMemberAsync(message, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                throw await CreatePartialExceptionAsync(batchId, CancellationToken.None);
            }
            if (!published)
                throw await CreatePartialExceptionAsync(batchId, cancellationToken);

            var update = db.Set<QueueBatchMemberRecord>()
                .Where(current => current.BatchId == batchId
                    && current.Index == member.Index
                    && current.Status == BatchDispatchStatus.Dispatching);
            if (fencingToken.HasValue)
                update = update.Where(current => current.FencingToken == fencingToken.Value);
            var updated = await update.ExecuteUpdateAsync(
                setters => setters.SetProperty(current => current.Status, BatchDispatchStatus.Dispatched),
                cancellationToken);
            if (updated == 0)
            {
                var stillDispatching = await db.Set<QueueBatchMemberRecord>().AsNoTracking()
                    .AnyAsync(current => current.BatchId == batchId
                        && current.Index == member.Index
                        && current.Status == BatchDispatchStatus.Dispatching, cancellationToken);
                if (stillDispatching)
                    throw new OperationCanceledException("The batch dispatch lease was fenced by a newer owner.", cancellationToken);
            }
        }
    }

    /// <inheritdoc />
    public async Task<QueueBatch?> GetAsync(string batchId, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var record = await db.Set<QueueBatchRecord>().AsNoTracking()
            .SingleOrDefaultAsync(batch => batch.Id == batchId, cancellationToken);
        if (record is null) return null;
        var members = await db.Set<QueueBatchMemberRecord>().AsNoTracking()
            .Where(member => member.BatchId == batchId)
            .OrderBy(member => member.Index)
            .ToListAsync(cancellationToken);
        return ToBatch(record, members);
    }

    /// <inheritdoc />
    public async Task<bool> IsCancelledAsync(string batchId, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Set<QueueBatchRecord>().AsNoTracking()
            .Where(batch => batch.Id == batchId)
            .Select(batch => batch.IsCancelled)
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task CancelAsync(string batchId, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await db.Set<QueueBatchRecord>().Where(batch => batch.Id == batchId)
            .ExecuteUpdateAsync(update => update.SetProperty(batch => batch.IsCancelled, true), cancellationToken);
    }

    /// <inheritdoc />
    public Task MarkJobCompletedAsync(string batchId, CancellationToken cancellationToken)
        => IncrementAsync(batchId, completed: true, failed: false, cancelled: false, cancellationToken);

    /// <inheritdoc />
    public Task MarkJobCompletedAsync(string batchId, string jobId, CancellationToken cancellationToken)
        => SettleMemberAsync(batchId, jobId, BatchDispatchStatus.Completed, null, cancellationToken);

    /// <inheritdoc />
    public Task MarkJobFailedAsync(string batchId, Exception exception, CancellationToken cancellationToken)
        => IncrementAsync(batchId, completed: false, failed: true, cancelled: false, cancellationToken);

    /// <inheritdoc />
    public Task MarkJobFailedAsync(string batchId, string jobId, Exception exception, CancellationToken cancellationToken)
        => SettleMemberAsync(batchId, jobId, BatchDispatchStatus.Failed, exception, cancellationToken);

    /// <inheritdoc />
    public Task MarkJobCancelledAsync(string batchId, CancellationToken cancellationToken)
        => IncrementAsync(batchId, completed: false, failed: false, cancelled: true, cancellationToken);

    /// <inheritdoc />
    public Task MarkJobCancelledAsync(string batchId, string jobId, CancellationToken cancellationToken)
        => SettleMemberAsync(batchId, jobId, BatchDispatchStatus.Cancelled, null, cancellationToken);

    /// <inheritdoc />
    public async Task ResumePendingCallbacksAsync(CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var records = await db.Set<QueueBatchRecord>().AsNoTracking()
            .Where(batch => batch.CompletedJobs + batch.FailedJobs + batch.CancelledJobs >= batch.TotalJobs)
            .ToListAsync(cancellationToken);
        foreach (var record in records)
            await InvokeTerminalCallbacksAsync(record, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// One <c>DELETE</c> statement whose condition is the rule of <c>InvokeTerminalCallbacksAsync</c>: every job is counted, the finally callbacks have run, and so have the
    /// catch callbacks (a job failed) or the then callbacks (none failed and the batch was not cancelled). Running batches and batches with undelivered callbacks do not match.
    /// </remarks>
    public async Task<int> PruneFinishedAsync(CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Set<QueueBatchRecord>()
            .Where(batch => batch.CompletedJobs + batch.FailedJobs + batch.CancelledJobs >= batch.TotalJobs
                && batch.FinallyCallbacksCompleted
                && ((batch.FailedJobs > 0 && batch.CatchCallbacksCompleted)
                    || (batch.FailedJobs == 0 && (batch.IsCancelled || batch.ThenCallbacksCompleted))))
            .ExecuteDeleteAsync(cancellationToken);
    }

    private async Task IncrementAsync(string batchId, bool completed, bool failed, bool cancelled, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var query = db.Set<QueueBatchRecord>().Where(batch => batch.Id == batchId &&
            batch.CompletedJobs + batch.FailedJobs + batch.CancelledJobs < batch.TotalJobs);
        var update = query.ExecuteUpdateAsync(setters => setters
            .SetProperty(batch => batch.CompletedJobs, batch => batch.CompletedJobs + (completed ? 1 : 0))
            .SetProperty(batch => batch.FailedJobs, batch => batch.FailedJobs + (failed ? 1 : 0))
            .SetProperty(batch => batch.CancelledJobs, batch => batch.CancelledJobs + (cancelled ? 1 : 0))
            .SetProperty(batch => batch.IsCancelled, batch => batch.IsCancelled || (failed && !batch.AllowFailures)), cancellationToken);
        if (await update == 0) return;

        var record = await db.Set<QueueBatchRecord>().AsNoTracking()
            .SingleOrDefaultAsync(batch => batch.Id == batchId, cancellationToken);
        if (record is not null && record.CompletedJobs + record.FailedJobs + record.CancelledJobs >= record.TotalJobs)
            await InvokeTerminalCallbacksAsync(record, cancellationToken);
    }

    private async Task InvokeTerminalCallbacksAsync(QueueBatchRecord record, CancellationToken cancellationToken)
    {
        var batch = ToBatch(record, Array.Empty<QueueBatchMemberRecord>());
        if (record.FailedJobs == 0 && !record.IsCancelled && !record.ThenCallbacksCompleted)
        {
            await _callbacks.InvokeAsync(DeserializeCallbacks(record.ThenCallbacks), batch, cancellationToken);
            await SetCallbackCompletedAsync(record.Id, CallbackGroup.Then, cancellationToken);
        }
        if (record.FailedJobs > 0 && !record.CatchCallbacksCompleted)
        {
            await _callbacks.InvokeAsync(DeserializeCallbacks(record.CatchCallbacks), batch, cancellationToken);
            await SetCallbackCompletedAsync(record.Id, CallbackGroup.Catch, cancellationToken);
        }
        if (!record.FinallyCallbacksCompleted)
        {
            await _callbacks.InvokeAsync(DeserializeCallbacks(record.FinallyCallbacks), batch, cancellationToken);
            await SetCallbackCompletedAsync(record.Id, CallbackGroup.Finally, cancellationToken);
        }
    }

    private async Task SetCallbackCompletedAsync(string id, CallbackGroup group, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var query = db.Set<QueueBatchRecord>().Where(batch => batch.Id == id);
        if (group == CallbackGroup.Then)
            await query.ExecuteUpdateAsync(update => update.SetProperty(batch => batch.ThenCallbacksCompleted, true), cancellationToken);
        else if (group == CallbackGroup.Catch)
            await query.ExecuteUpdateAsync(update => update.SetProperty(batch => batch.CatchCallbacksCompleted, true), cancellationToken);
        else
            await query.ExecuteUpdateAsync(update => update.SetProperty(batch => batch.FinallyCallbacksCompleted, true), cancellationToken);
    }

    private static List<BatchCallbackReference> DeserializeCallbacks(string callbacks)
        => QueueEnvelopeJson.DeserializeCallbacks(callbacks);

    private static QueueBatch ToBatch(QueueBatchRecord record, IReadOnlyList<QueueBatchMemberRecord> members) => new()
    {
        Id = record.Id,
        TotalJobs = record.TotalJobs,
        CompletedJobs = record.CompletedJobs,
        FailedJobs = record.FailedJobs,
        CancelledJobs = record.CancelledJobs,
        AllowFailures = record.AllowFailures,
        IsCancelled = record.IsCancelled,
        DispatchStatus = members.Any(member => member.Status == BatchDispatchStatus.Dispatching)
            ? BatchDispatchStatus.Dispatching
            : BatchDispatchStatus.Dispatched,
        DispatchStartedAt = members.Count == 0 ? default : members.Min(member => member.DispatchStartedAt),
        DispatchMembers = members.Select(member =>
            new BatchDispatchMember(member.Index, member.JobId, member.Status)).ToArray()
    };

    private async Task<PartialBatchDispatchException> CreatePartialExceptionAsync(string batchId, CancellationToken cancellationToken)
    {
        var batch = await GetAsync(batchId, cancellationToken);
        return new PartialBatchDispatchException(batchId, batch?.DispatchMembers ?? Array.Empty<BatchDispatchMember>());
    }

    private async Task SettleMemberAsync(
        string batchId,
        string jobId,
        BatchDispatchStatus status,
        Exception? exception,
        CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var memberUpdate = await db.Set<QueueBatchMemberRecord>()
            .Where(member => member.BatchId == batchId && member.JobId == jobId
                && member.Status != BatchDispatchStatus.Completed
                && member.Status != BatchDispatchStatus.Failed
                && member.Status != BatchDispatchStatus.Cancelled)
            .ExecuteUpdateAsync(update => update.SetProperty(member => member.Status, status), cancellationToken);
        if (memberUpdate == 0) return;

        await db.Set<QueueBatchRecord>().Where(batch => batch.Id == batchId
                && batch.CompletedJobs + batch.FailedJobs + batch.CancelledJobs < batch.TotalJobs)
            .ExecuteUpdateAsync(update => update
                .SetProperty(batch => batch.CompletedJobs, batch => batch.CompletedJobs + (status == BatchDispatchStatus.Completed ? 1 : 0))
                .SetProperty(batch => batch.FailedJobs, batch => batch.FailedJobs + (status == BatchDispatchStatus.Failed ? 1 : 0))
                .SetProperty(batch => batch.CancelledJobs, batch => batch.CancelledJobs + (status == BatchDispatchStatus.Cancelled ? 1 : 0))
                .SetProperty(batch => batch.IsCancelled,
                    batch => batch.IsCancelled || (status == BatchDispatchStatus.Failed && !batch.AllowFailures)), cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var record = await db.Set<QueueBatchRecord>().AsNoTracking()
            .SingleOrDefaultAsync(batch => batch.Id == batchId, cancellationToken);
        if (record is null || record.CompletedJobs + record.FailedJobs + record.CancelledJobs < record.TotalJobs)
            return;
        await InvokeTerminalCallbacksAsync(record, cancellationToken);
    }

    private static void EnsurePersistable(BatchOptions options)
    {
        if (options.OnCompleted is not null || options.OnJobFailed is not null)
            throw new InvalidOperationException("Persistent batch repositories require alias-registered Then, Catch, and Finally callbacks; delegates are not persisted.");
    }

    private enum CallbackGroup { Then, Catch, Finally }
}