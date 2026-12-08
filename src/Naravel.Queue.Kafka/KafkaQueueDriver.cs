using System.Collections.Concurrent;
using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Queue.Drivers;
using Naravel.Queue.Extensions;
using Naravel.Queue.Serialization;

namespace Naravel.Queue.Kafka;

/// <summary>
/// Kafka-backed driver. Kafka is a log, not a queue, so semantics are adapted rather than 1:1:
///   - Each queue "q" maps to topic "netqueue-q" (immediate + retried jobs) and "netqueue-q-failed" (dead letters).
///   - PopAsync commits nothing until Ack/Release/Fail is called for that message (manual offset commit).
///   - A retried job (ReleaseAsync) is re-produced to the tail of the same topic and the original offset
///     is committed - i.e. retries go to the back of the queue rather than being retried in place. This is
///     the standard pattern for retries on Kafka and keeps consumption strictly sequential per partition.
///   - Delayed delivery is NOT supported (PDR-012a, AUDIT D-29). A partition is read in offset order and only one
///     offset can be committed, so holding one record back would hold back every record behind it. Instead of
///     stalling silently, <see cref="PushAsync"/> rejects a message whose AvailableAt is in the future with a
///     <see cref="NotSupportedException"/>, and <see cref="ReleaseAsync"/> re-produces a retry for immediate delivery
///     (the job's backoff is not applied; the worker logs this once per job type). Use Redis, Database or RabbitMQ for
///     delayed jobs or spaced retries. Records that an earlier version wrote with a future AvailableAt are still
///     honored when read: the consumer seeks back to them, which blocks that partition until they are due.
///   - One consumer, in its own consumer group ("{groupId}-{queue}"), is shared per queue, so an idle consumer of one queue
///     can never stall a rebalance of another queue.
///   - One consumer is shared per queue. Polling, seeking, and offset commits are serialized; worker concurrency
///     can execute jobs in parallel, but acknowledgements only commit past the oldest unacknowledged record.
///   - PopAsync drains up to 256 currently available records and returns the highest-priority job in that batch;
///     messages published after the poll are not reordered ahead of already returned jobs.
///   - Queue sizes are not cheaply available from the consumer API: GetSizesAsync reports Ready = -1,
///     Delayed = 0 and Reserved = null. Use Kafka's consumer-lag tooling to monitor backlog; that lag is an
///     approximate broker-side view, not a transactional queue count.
///   - Attempts: a worker-initiated retry re-produces the message with the updated attempt count. Crash redelivery
///     (an uncommitted offset read again after a restart or rebalance) is at-least-once and is NOT counted; Kafka
///     has no broker-side redelivery limit (see docs/en/queue.md, "Attempt accounting by driver").
/// </summary>
public class KafkaQueueDriver : IQueueDriver, IDisposable
{
    private readonly string _bootstrapServers;
    private readonly string _groupId;
    private readonly TimeProvider _timeProvider;
    private readonly IProducer<string, string> _producer;
    private readonly ConcurrentDictionary<string, KafkaConsumerState> _consumers = new();
    private readonly ConcurrentDictionary<string, TopicPartitionOffset> _pendingOffsets = new();

    private sealed class KafkaConsumerState(IConsumer<string, string> consumer)
    {
        public IConsumer<string, string> Consumer { get; } = consumer;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Dictionary<TopicPartition, KafkaOffsetCommitTracker> OffsetTrackers { get; } = new();
        public List<BufferedKafkaMessage> BufferedMessages { get; } = new();
        public long NextSequence { get; set; }
    }

    private sealed record BufferedKafkaMessage(QueuedMessage Message, TopicPartitionOffset Offset, long Sequence);

    /// <summary>Creates a driver that produces to and consumes from the given Kafka cluster.</summary>
    /// <param name="bootstrapServers">The Kafka bootstrap servers.</param>
    /// <param name="groupId">The consumer-group prefix; each queue uses its own group "{groupId}-{queue}".</param>
    /// <param name="timeProvider">The clock used for queue availability and poll timing.</param>
    public KafkaQueueDriver(string bootstrapServers, string groupId, TimeProvider? timeProvider = null)
    {
        _bootstrapServers = bootstrapServers;
        _groupId = groupId;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = bootstrapServers,
            Acks = Acks.All,
            EnableIdempotence = true
        }).Build();
    }

    // Clock tolerance between the dispatcher computing AvailableAt and the driver checking it. Anything further in the
    // future is a real delay (DelayFor/RunAt) and is rejected.
    private static readonly TimeSpan DelayTolerance = TimeSpan.FromSeconds(1);

    /// <summary>Always <c>false</c>: Kafka cannot delay one record without blocking the ones behind it (PDR-012a).</summary>
    public bool SupportsDelayedDelivery => false;

    private static string TopicFor(string queue) => $"netqueue-{queue}";
    private static string FailedTopicFor(string queue) => $"netqueue-{queue}-failed";

    // How long one PopAsync waits for a record before reporting "nothing available".
    private static readonly TimeSpan PollWindow = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// Waits up to <paramref name="window"/> for one record without blocking a thread: it polls with a zero timeout
    /// and awaits a short delay between polls, so cancellation takes effect within one interval (AUDIT D-21).
    /// </summary>
    private async Task<ConsumeResult<string, string>?> PollAsync(IConsumer<string, string> consumer, TimeSpan window, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = consumer.Consume(TimeSpan.Zero);
            if (result is not null) return result;

            var remaining = window - _timeProvider.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return null;
            await Task.Delay(remaining < PollInterval ? remaining : PollInterval, _timeProvider, cancellationToken);
        }
    }

    private KafkaConsumerState GetConsumer(string queue) => _consumers.GetOrAdd(queue, q =>
    {
        var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = _bootstrapServers,
            GroupId = $"{_groupId}-{q}",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            EnablePartitionEof = false
        }).Build();
        consumer.Subscribe(TopicFor(q));
        return new KafkaConsumerState(consumer);
    });

    /// <inheritdoc />
    public async Task PushAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        if (message.CreatedAt == default) message.CreatedAt = now;
        if (message.AvailableAt == default) message.AvailableAt = now;

        if (message.AvailableAt - now > DelayTolerance)
        {
            throw new NotSupportedException(
                $"The Kafka queue driver does not support delayed delivery (message '{message.Id}' for queue '{message.Queue}' is available at {message.AvailableAt:O}). " +
                "Kafka reads a partition in order, so one delayed record would block every record behind it. " +
                "Dispatch without DelayFor/RunAt, or use a store whose driver supports delay (Redis, Database, RabbitMQ). See PDR-012a.");
        }

        await _producer.ProduceAsync(TopicFor(message.Queue),
            new Message<string, string> { Key = message.Id, Value = QueueEnvelopeJson.Serialize(message) },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<QueuedMessage?> PopAsync(string queue, CancellationToken cancellationToken = default)
    {
        var state = GetConsumer(queue);
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            if (state.BufferedMessages.Count == 0)
            {
                ConsumeResult<string, string>? result;
                try { result = await PollAsync(state.Consumer, PollWindow, cancellationToken); }
                catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.Local_PartitionEOF) { return null; }
                if (result is null || result.IsPartitionEOF) return null;

                if (!BufferIfReady(state, result))
                {
                    state.Consumer.Seek(result.TopicPartitionOffset);
                    return null;
                }

                for (var index = 1; index < 256; index++)
                {
                    try { result = state.Consumer.Consume(TimeSpan.Zero); }
                    catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.Local_PartitionEOF) { break; }
                    if (result is null || result.IsPartitionEOF) break;
                    if (!BufferIfReady(state, result))
                    {
                        state.Consumer.Seek(result.TopicPartitionOffset);
                        break;
                    }
                }
            }

            var selected = state.BufferedMessages
                .OrderByDescending(item => item.Message.Priority)
                .ThenBy(item => item.Sequence)
                .First();
            state.BufferedMessages.Remove(selected);
            selected.Message.ReservedAt = _timeProvider.GetUtcNow();
            selected.Message.ReservationId = Guid.NewGuid().ToString("N");
            _pendingOffsets[selected.Message.ReservationId] = selected.Offset;
            return selected.Message;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private bool BufferIfReady(KafkaConsumerState state, ConsumeResult<string, string> result)
    {
        var message = QueueEnvelopeJson.Deserialize(result.Message.Value)!;
        if (message.AvailableAt > _timeProvider.GetUtcNow()) return false;

        if (!state.OffsetTrackers.TryGetValue(result.TopicPartition, out var tracker))
        {
            tracker = new KafkaOffsetCommitTracker();
            state.OffsetTrackers.Add(result.TopicPartition, tracker);
        }
        tracker.RecordDelivered(result.Offset.Value);
        state.BufferedMessages.Add(new BufferedKafkaMessage(message, result.TopicPartitionOffset, state.NextSequence++));
        return true;
    }

    /// <inheritdoc />
    public Task AckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => _ = TryAckAsync(message, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> TryAckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return message.ReservationId is { Length: > 0 } reservationId
            && await CommitReservationAsync(message.Queue, reservationId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // PDR-012a: the delay is deliberately ignored; a future AvailableAt would block the partition head-of-line.
        var reservationId = message.ReservationId;
        if (reservationId is null || !_pendingOffsets.TryRemove(reservationId, out var offset)) return;
        message.ReservationId = null;
        message.ReservedAt = null;
        message.AvailableAt = _timeProvider.GetUtcNow();
        try
        {
            await _producer.ProduceAsync(TopicFor(message.Queue),
                new Message<string, string> { Key = message.Id, Value = QueueEnvelopeJson.Serialize(message) },
                cancellationToken);
        }
        catch
        {
            _pendingOffsets.TryAdd(reservationId, offset);
            throw;
        }
        finally { message.ReservationId = reservationId; }
        try
        {
            await CommitOffsetAsync(message.Queue, offset, cancellationToken);
        }
        catch
        {
            _pendingOffsets.TryAdd(reservationId, offset);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task FailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => _ = await TryFailAsync(message, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> TryFailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reservationId = message.ReservationId;
        if (reservationId is null || !_pendingOffsets.TryRemove(reservationId, out var offset)) return false;
        message.ReservationId = null;
        try
        {
            await _producer.ProduceAsync(FailedTopicFor(message.Queue),
                new Message<string, string> { Key = message.Id, Value = QueueEnvelopeJson.Serialize(message) },
                cancellationToken);
        }
        catch
        {
            _pendingOffsets.TryAdd(reservationId, offset);
            throw;
        }
        finally { message.ReservationId = reservationId; }
        try
        {
            await CommitOffsetAsync(message.Queue, offset, cancellationToken);
        }
        catch
        {
            _pendingOffsets.TryAdd(reservationId, offset);
            throw;
        }
        return true;
    }

    private async Task<bool> CommitReservationAsync(string queue, string reservationId, CancellationToken cancellationToken)
    {
        var state = GetConsumer(queue);
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!_pendingOffsets.TryRemove(reservationId, out var offset)) return false;
            try
            {
                CommitOffsetLocked(state, offset);
            }
            catch
            {
                _pendingOffsets.TryAdd(reservationId, offset);
                throw;
            }
            return true;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task CommitOffsetAsync(string queue, TopicPartitionOffset offset, CancellationToken cancellationToken)
    {
        var state = GetConsumer(queue);
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            CommitOffsetLocked(state, offset);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private static void CommitOffsetLocked(KafkaConsumerState state, TopicPartitionOffset offset)
    {
        var tracker = state.OffsetTrackers[offset.TopicPartition];
        tracker.Acknowledge(offset.Offset.Value, nextOffset =>
            state.Consumer.Commit(new[]
            {
                new TopicPartitionOffset(offset.Topic, offset.Partition, new Offset(nextOffset))
            }));
    }

    /// <inheritdoc />
    public Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new QueueSizes(-1, 0, null));
    }

    /// <inheritdoc />
    public async Task<long> SizeAsync(string queue, CancellationToken cancellationToken = default)
    {
        var sizes = await GetSizesAsync(queue, cancellationToken);
        return sizes.Ready + sizes.Delayed;
    }

    /// <summary>Disposes the producer and every per-queue consumer.</summary>
    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(5));
        _producer.Dispose();
        foreach (var state in _consumers.Values)
        {
            state.Gate.Wait();
            try
            {
                try { state.Consumer.Close(); } catch { /* best effort */ }
                state.Consumer.Dispose();
            }
            finally
            {
                state.Gate.Release();
                state.Gate.Dispose();
            }
        }
    }
}

internal sealed class KafkaOffsetCommitTracker
{
    private readonly SortedDictionary<long, bool> _delivered = new();

    public void RecordDelivered(long offset) => _delivered.TryAdd(offset, false);

    public void Acknowledge(long offset, Action<long> commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        if (!_delivered.ContainsKey(offset)) return;

        long? nextOffset = null;
        foreach (var (deliveredOffset, acknowledged) in _delivered)
        {
            if (!acknowledged && deliveredOffset != offset) break;
            nextOffset = deliveredOffset + 1;
        }

        if (nextOffset is not null) commit(nextOffset.Value);

        _delivered[offset] = true;
        if (nextOffset is null) return;
        foreach (var deliveredOffset in _delivered.Keys.TakeWhile(deliveredOffset => deliveredOffset < nextOffset).ToArray())
            _delivered.Remove(deliveredOffset);
    }
}

/// <summary>Registration extension methods for the Kafka queue driver.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the "kafka" driver for every configured store whose "Driver" is "kafka".
    /// Reads that store's own "BootstrapServers" (required) and "GroupId" (default "netqueue-workers").
    /// See the driver's class-level docs for Kafka-specific semantics.
    /// </summary>
    public static IServiceCollection AddKafkaDriver(this IServiceCollection services, IConfiguration configuration, string sectionName = "NaravelQueue")
        => services.AddQueueDriver(configuration, "kafka", (provider, store) =>
        {
            var bootstrapServers = store.GetRequired("BootstrapServers");
            var groupId = store.GetOrDefault("GroupId", "netqueue-workers");
            return new KafkaQueueDriver(bootstrapServers, groupId, provider.GetRequiredService<TimeProvider>());
        }, sectionName);
}
