using Microsoft.Extensions.Configuration;

namespace Naravel.Queue.Drivers;

/// <summary>
/// The contract every queue backend (Memory, File, Redis, Database, RabbitMQ, Kafka, ...) must implement.
/// A driver only deals with opaque <see cref="QueuedMessage"/> envelopes - no knowledge of job types.
/// </summary>
public interface IQueueDriver
{
    /// <summary>Maximum reservation lifetime before a driver reclaims an unacknowledged message, if applicable.</summary>
    TimeSpan? VisibilityTimeout => null;

    /// <summary>
    /// Whether the backend can hold a message back until <see cref="QueuedMessage.AvailableAt"/> without delaying other
    /// messages (PDR-012a). Defaults to <c>true</c>. A driver that cannot (Kafka) returns <c>false</c>, rejects a delayed
    /// <see cref="PushAsync"/> and delivers a <see cref="ReleaseAsync"/> retry immediately; the worker then logs that the
    /// job's backoff is not applied.
    /// </summary>
    bool SupportsDelayedDelivery => true;

    /// <summary>Enqueue a new message (or a retried one) respecting its AvailableAt/Priority.</summary>
    Task PushAsync(QueuedMessage message, CancellationToken cancellationToken = default);

    /// <summary>Atomically reserve and return the next available message for the given queue, or null if empty.</summary>
    Task<QueuedMessage?> PopAsync(string queue, CancellationToken cancellationToken = default);

    /// <summary>Permanently remove a message after it has been processed successfully.</summary>
    Task AckAsync(QueuedMessage message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Acknowledges a message and reports whether this reservation still owned it.
    /// Drivers that fence reservations return <see langword="false"/> when the message was reclaimed or taken over.
    /// </summary>
    async Task<bool> TryAckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        await AckAsync(message, cancellationToken);
        return true;
    }

    /// <summary>Return a reserved message back to the queue after a failed attempt, to be retried after the given delay.</summary>
    Task ReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases the exact reservation and reports whether the operation changed the live delivery.
    /// Reclaim-capable drivers return <see langword="false"/> for stale reservations.
    /// </summary>
    async Task<bool> TryReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        await ReleaseAsync(message, delay, cancellationToken);
        return true;
    }

    /// <summary>Move a message to the "failed" store after it has exhausted all attempts.</summary>
    Task FailAsync(QueuedMessage message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Like <see cref="FailAsync"/>, but reports whether the call took effect. Drivers that fence acknowledgements to a
    /// reservation (Redis, File, Database) return <see langword="false"/> when the caller's reservation was reclaimed or
    /// taken over, so nothing was changed; the worker uses this to avoid recording a failure for a job that another
    /// worker now owns. The default implementation calls <see cref="FailAsync"/> and returns <see langword="true"/>.
    /// </summary>
    async Task<bool> TryFailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        await FailAsync(message, cancellationToken);
        return true;
    }

    /// <summary>
    /// Gets the current ready, delayed and (when supported) reserved message counts for a queue.
    /// A due delayed message is reported as ready. Counts are a snapshot, not a transactional view;
    /// an expired reservation may remain counted as reserved until the driver reclaims it. Kafka
    /// reports <c>Ready = -1</c> when unavailable.
    /// </summary>
    Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the number of pending messages, defined as <see cref="QueueSizes.Ready"/> plus
    /// <see cref="QueueSizes.Delayed"/>. Returns -1 when the driver cannot report the count.
    /// </summary>
    Task<long> SizeAsync(string queue, CancellationToken cancellationToken = default);
}

/// <summary>Optional queue-driver capability for idempotent publication by the message's existing id.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> provider-side duplicate suppression during queue publication.</para>
/// <para><b>Why it exists:</b> durable batch reconciliation can safely repeat a publish when a driver can enforce the message primary key.</para>
/// <para><b>What was intentionally not ported:</b> drivers without this capability remain at-least-once and may deliver a duplicate.</para>
/// </remarks>
public interface IIdempotentQueueDriver
{
    /// <summary>Publishes the message if no message with its id is currently stored.</summary>
    Task PushIfAbsentAsync(QueuedMessage message, CancellationToken cancellationToken = default);
}

/// <summary>Counts the messages currently ready, delayed and reserved in a queue.</summary>
/// <remarks>
/// <b>Laravel equivalent:</b> the queue size query. This type exists to separate pending work from
/// reserved work while keeping <see cref="IQueueDriver.SizeAsync"/> as the pending-work total.
/// It intentionally contains counts only, not message envelopes. Counts are not guaranteed to be an
/// atomic snapshot; <see cref="Ready"/> is -1 when unavailable, and <see cref="Reserved"/> is null
/// when a driver cannot report reservations. Expired reservations may remain counted as reserved
/// until the driver reclaims them.
/// </remarks>
public sealed class QueueSizes
{
    /// <summary>Initializes the counts returned by a queue driver.</summary>
    /// <param name="ready">The number of messages currently ready, or -1 when unavailable.</param>
    /// <param name="delayed">The number of messages waiting for their availability time.</param>
    /// <param name="reserved">The number of reserved messages, or null when the driver cannot report it.</param>
    public QueueSizes(long ready, long delayed, long? reserved)
    {
        Ready = ready;
        Delayed = delayed;
        Reserved = reserved;
    }

    /// <summary>Gets the number of messages ready for delivery, or -1 when unavailable.</summary>
    public long Ready { get; }

    /// <summary>Gets the number of messages whose availability time is in the future.</summary>
    public long Delayed { get; }

    /// <summary>Gets the number of reserved messages, or null when the driver cannot report it.</summary>
    public long? Reserved { get; }
}

/// <summary>Small helpers shared by driver factories when reading their store's config section.</summary>
public static class ConfigurationSectionExtensions
{
    /// <summary>Returns the non-blank setting <paramref name="key"/> from the section and throws <see cref="InvalidOperationException"/> when it is missing.</summary>
    public static string GetRequired(this IConfigurationSection section, string key)
    {
        var value = section[key];
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException(
                $"Naravel.Queue store '{section.Path}' is missing required setting '{key}'.");
        return value;
    }

    /// <summary>Returns the setting <paramref name="key"/> from the section, or <paramref name="defaultValue"/> when it is missing or blank.</summary>
    public static string GetOrDefault(this IConfigurationSection section, string key, string defaultValue)
        => string.IsNullOrWhiteSpace(section[key]) ? defaultValue : section[key]!;
}
