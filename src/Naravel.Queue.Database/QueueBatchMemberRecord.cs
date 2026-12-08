using Naravel.Queue.Batching;

namespace Naravel.Queue.Database;

/// <summary>EF Core entity backing one durable batch dispatch member.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the persisted state of one job in a queue batch.</para>
/// <para><b>Why it exists:</b> it stores the envelope and publication state needed to resume interrupted batch dispatch.</para>
/// <para><b>What was intentionally not ported:</b> the record does not make queue publication transactional.</para>
/// </remarks>
public sealed class QueueBatchMemberRecord
{
    /// <summary>Gets or sets the owning batch id.</summary>
    public string BatchId { get; set; } = default!;
    /// <summary>Gets or sets the member's zero-based batch index.</summary>
    public int Index { get; set; }
    /// <summary>Gets or sets the deterministic queued-message id.</summary>
    public string JobId { get; set; } = default!;
    /// <summary>Gets or sets the serialized queue envelope.</summary>
    public string Envelope { get; set; } = default!;
    /// <summary>Gets or sets the publication or terminal state.</summary>
    public BatchDispatchStatus Status { get; set; }
    /// <summary>Gets or sets when the batch dispatch began.</summary>
    public DateTimeOffset DispatchStartedAt { get; set; }
    /// <summary>Gets or sets the last fencing token accepted by this member, if supported.</summary>
    public long? FencingToken { get; set; }
}
