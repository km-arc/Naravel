using Naravel.Queue.Drivers;

namespace Naravel.Queue.Batching;

/// <summary>Publication state for a batch or one of its members.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the dispatch lifecycle behind a queue batch.</para>
/// <para><b>Why it exists:</b> it lets a durable reconciler distinguish work that was planned, published, or already settled.</para>
/// <para><b>What was intentionally not ported:</b> publication is not atomic across independent queue drivers.</para>
/// </remarks>
public enum BatchDispatchStatus
{
    /// <summary>The batch member is persisted and still needs publication.</summary>
    Dispatching,
    /// <summary>The batch member was accepted by its queue driver.</summary>
    Dispatched,
    /// <summary>The batch member completed successfully.</summary>
    Completed,
    /// <summary>The batch member reached permanent failure.</summary>
    Failed,
    /// <summary>The batch member was skipped because of cancellation.</summary>
    Cancelled
}

/// <summary>Payload-free status for one batch member.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> a batch job's dispatch status.</para>
/// <para><b>Why it exists:</b> callers can diagnose partial dispatch without exposing serialized job data.</para>
/// <para><b>What was intentionally not ported:</b> batch status does not imply exactly-once job execution.</para>
/// </remarks>
public sealed class BatchDispatchMember
{
    /// <summary>Initializes a payload-free dispatch status for one batch member.</summary>
    /// <param name="index">The member's zero-based position in the batch.</param>
    /// <param name="jobId">The deterministic identifier assigned to the queued message.</param>
    /// <param name="status">The member's current dispatch or terminal state.</param>
    public BatchDispatchMember(int index, string jobId, BatchDispatchStatus status)
    {
        Index = index;
        JobId = jobId;
        Status = status;
    }

    /// <summary>Gets the member's zero-based position in the batch.</summary>
    public int Index { get; }
    /// <summary>Gets the deterministic queued-message id.</summary>
    public string JobId { get; }
    /// <summary>Gets the member's current dispatch or terminal state.</summary>
    public BatchDispatchStatus Status { get; }
}

/// <summary>Reports a batch whose publication did not complete and can be reconciled later.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> failure while publishing a batch through the queue bus.</para>
/// <para><b>Why it exists:</b> it preserves the batch identity and payload-free member states after partial publication.</para>
/// <para><b>What was intentionally not ported:</b> it does not claim that a broker accepted or rejected an ambiguous publish.</para>
/// </remarks>
public sealed class PartialBatchDispatchException : Exception
{
    /// <summary>Creates a partial-dispatch exception without retaining provider details or job payloads.</summary>
    public PartialBatchDispatchException(string batchId, IReadOnlyList<BatchDispatchMember> members)
        : base($"Batch '{batchId}' was only partially dispatched and requires reconciliation.")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        ArgumentNullException.ThrowIfNull(members);
        BatchId = batchId;
        Members = members.ToArray();
    }

    /// <summary>Gets the id of the persisted batch.</summary>
    public string BatchId { get; }

    /// <summary>Gets the status of each planned member, without its serialized payload.</summary>
    public IReadOnlyList<BatchDispatchMember> Members { get; }
}

/// <summary>Publishes a previously persisted batch message without changing its id or envelope.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> publishing a pending batch member during batch recovery.</para>
/// <para><b>Why it exists:</b> initial dispatch and background reconciliation use the same unique-job and driver routing rules.</para>
/// <para><b>What was intentionally not ported:</b> it does not provide broker-independent deduplication.</para>
/// </remarks>
public interface IBatchMemberDispatcher
{
    /// <summary>Publishes the message, or returns false when a different unique-job owner currently holds its key.</summary>
    Task<bool> PublishAsync(QueuedMessage message, CancellationToken cancellationToken);
}

/// <summary>A renewable, optionally fenced lease for publishing or reconciling one batch.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the distributed lock guarding queue batch recovery.</para>
/// <para><b>Why it exists:</b> it carries the owner, fencing token and lease-loss signal from the lock provider.</para>
/// <para><b>What was intentionally not ported:</b> it does not make queue publication transactional.</para>
/// </remarks>
public interface IBatchDispatchLease : IAsyncDisposable
{
    /// <summary>Gets the opaque lock owner token.</summary>
    string OwnerToken { get; }
    /// <summary>Gets the provider fencing token, or null when the provider does not support fencing.</summary>
    long? FencingToken { get; }
    /// <summary>Gets a token cancelled when lock ownership is lost.</summary>
    CancellationToken CancellationToken { get; }
}

/// <summary>Acquires the lock used by initial batch publication and later reconciliation.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> queue batch coordination across worker instances.</para>
/// <para><b>Why it exists:</b> it keeps the Queue package independent of a particular Cache lock implementation.</para>
/// <para><b>What was intentionally not ported:</b> a process-local lease does not coordinate separate application instances.</para>
/// </remarks>
public interface IBatchDispatchLock
{
    /// <summary>Attempts to acquire the lock for <paramref name="batchId"/> without waiting.</summary>
    Task<IBatchDispatchLease?> TryAcquireAsync(string batchId, CancellationToken cancellationToken);
}
