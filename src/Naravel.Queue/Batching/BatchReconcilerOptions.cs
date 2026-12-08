namespace Naravel.Queue.Batching;

/// <summary>Controls recovery of batches whose initial publication was interrupted.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the operational policy for recovering a partially published queue batch.</para>
/// <para><b>Why it exists:</b> durable batches need a bounded age threshold and polling cadence before recovery begins.</para>
/// <para><b>What was intentionally not ported:</b> the options do not promise exactly-once publication across brokers.</para>
/// </remarks>
public sealed class BatchReconcilerOptions
{
    /// <summary>Gets or sets the minimum age of a Dispatching batch before recovery; defaults to 30 seconds.</summary>
    public TimeSpan DispatchingThreshold { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets the delay between scans; defaults to 5 seconds.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets the renewable lock lease duration; defaults to 30 seconds.</summary>
    public TimeSpan LockLeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    internal void Validate()
    {
        if (DispatchingThreshold <= TimeSpan.Zero)
            throw new InvalidOperationException($"{nameof(DispatchingThreshold)} must be greater than zero.");
        if (PollInterval <= TimeSpan.Zero)
            throw new InvalidOperationException($"{nameof(PollInterval)} must be greater than zero.");
        if (LockLeaseDuration <= TimeSpan.Zero)
            throw new InvalidOperationException($"{nameof(LockLeaseDuration)} must be greater than zero.");
    }
}
