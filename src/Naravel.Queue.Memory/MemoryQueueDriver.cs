using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Queue.Drivers;
using Naravel.Queue.Extensions;
using Naravel.Queue.Serialization;

namespace Naravel.Queue.Memory;

/// <summary>
/// Pure in-process queue driver - equivalent to Laravel's "sync"/array driver, but actually
/// asynchronous and queued (jobs run on the worker, not inline). Great for tests and local dev.
/// State does NOT survive process restarts and is NOT shared across processes/machines.
/// </summary>
public class MemoryQueueDriver : IQueueDriver
{
    // Keyed by "connectionName::queueName" so multiple connections configured with the memory
    // driver don't accidentally share state.
    private static readonly ConcurrentDictionary<string, List<QueuedMessage>> Queues = new();
    private static readonly ConcurrentDictionary<string, object> Locks = new();
    private static readonly ConcurrentDictionary<string, QueuedMessage> Failed = new();

    private readonly string _connectionName;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _visibilityTimeout;

    /// <inheritdoc />
    public TimeSpan? VisibilityTimeout => _visibilityTimeout;

    /// <summary>Creates an in-process driver bound to <paramref name="connectionName"/>; queue state is shared across instances in this process for the same store name.</summary>
    /// <param name="connectionName">The configured store name this driver serves.</param>
    /// <param name="timeProvider">The clock used for delayed jobs and reservation expiry.</param>
    public MemoryQueueDriver(string connectionName, TimeProvider? timeProvider = null)
        : this(connectionName, TimeSpan.FromMinutes(5), timeProvider)
    {
    }

    /// <summary>Creates an in-process driver with an explicit reservation visibility timeout.</summary>
    /// <param name="connectionName">The configured store name this driver serves.</param>
    /// <param name="visibilityTimeout">How long a reservation remains active; it must be greater than zero.</param>
    /// <param name="timeProvider">The clock used for delayed jobs and reservation expiry.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="visibilityTimeout"/> is zero or negative.</exception>
    public MemoryQueueDriver(string connectionName, TimeSpan visibilityTimeout, TimeProvider? timeProvider = null)
    {
        if (visibilityTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(visibilityTimeout), visibilityTimeout, "The visibility timeout must be greater than zero.");
        _connectionName = connectionName;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _visibilityTimeout = visibilityTimeout;
    }

    private string Key(string queue) => $"{_connectionName}::{queue}";
    private List<QueuedMessage> GetQueue(string queue) => Queues.GetOrAdd(Key(queue), _ => new List<QueuedMessage>());
    private object GetLock(string queue) => Locks.GetOrAdd(Key(queue), _ => new object());

    /// <inheritdoc />
    public Task PushAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        if (message.CreatedAt == default) message.CreatedAt = now;
        if (message.AvailableAt == default) message.AvailableAt = now;

        lock (GetLock(message.Queue)) { GetQueue(message.Queue).Add(message); }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<QueuedMessage?> PopAsync(string queue, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        lock (GetLock(queue))
        {
            var messages = GetQueue(queue);
            foreach (var expired in messages.Where(message =>
                         message.ReservedAt is { } reservedAt && reservedAt + _visibilityTimeout <= now))
            {
                expired.ReservedAt = null;
                expired.ReservationId = null;
                expired.Attempts++;
            }

            var candidate = messages
                .Where(m => m.ReservedAt == null && m.AvailableAt <= now)
                .OrderByDescending(m => m.Priority)
                .ThenBy(m => m.AvailableAt)
                .FirstOrDefault();

            if (candidate == null) return Task.FromResult<QueuedMessage?>(null);

            candidate.ReservedAt = now;
            candidate.ReservationId = Guid.NewGuid().ToString("N");
            return Task.FromResult<QueuedMessage?>(QueueEnvelopeJson.Clone(candidate));
        }
    }

    /// <inheritdoc />
    public Task AckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => _ = TryAckAsync(message, cancellationToken);

    /// <inheritdoc />
    public Task<bool> TryAckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (GetLock(message.Queue))
        {
            var queue = GetQueue(message.Queue);
            var existing = queue.FirstOrDefault(m => m.Id == message.Id);
            if (existing is null || !OwnsReservation(existing, message, _timeProvider.GetUtcNow())) return Task.FromResult(false);
            queue.Remove(existing);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task ReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
        => _ = TryReleaseAsync(message, delay, cancellationToken);

    /// <inheritdoc />
    public Task<bool> TryReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (GetLock(message.Queue))
        {
            var existing = GetQueue(message.Queue).FirstOrDefault(m => m.Id == message.Id);
            if (existing == null || !OwnsReservation(existing, message, _timeProvider.GetUtcNow())) return Task.FromResult(false);
            existing.Attempts = message.Attempts;
            existing.Error = message.Error;
            existing.ReservedAt = null;
            existing.ReservationId = null;
            existing.AvailableAt = _timeProvider.GetUtcNow() + delay;
        }
        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public Task FailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => _ = TryFailAsync(message, cancellationToken);

    /// <inheritdoc />
    public Task<bool> TryFailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (GetLock(message.Queue))
        {
            var queue = GetQueue(message.Queue);
            var existing = queue.FirstOrDefault(m => m.Id == message.Id);
            if (existing is null || !OwnsReservation(existing, message, _timeProvider.GetUtcNow())) return Task.FromResult(false);
            queue.Remove(existing);
            Failed[message.Id] = QueueEnvelopeJson.Clone(message);
            return Task.FromResult(true);
        }
    }

    private bool OwnsReservation(QueuedMessage stored, QueuedMessage requested, DateTimeOffset now)
        => requested.ReservationId is { Length: > 0 }
            && string.Equals(stored.ReservationId, requested.ReservationId, StringComparison.Ordinal)
            && stored.ReservedAt is { } reservedAt
            && reservedAt + _visibilityTimeout > now;

    /// <inheritdoc />
    public Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        lock (GetLock(queue))
        {
            var messages = GetQueue(queue);
            var ready = messages.LongCount(message => message.ReservedAt is null && message.AvailableAt <= now);
            var delayed = messages.LongCount(message => message.ReservedAt is null && message.AvailableAt > now);
            var reserved = messages.LongCount(message => message.ReservedAt is not null);
            return Task.FromResult(new QueueSizes(ready, delayed, reserved));
        }
    }

    /// <inheritdoc />
    public async Task<long> SizeAsync(string queue, CancellationToken cancellationToken = default)
    {
        var sizes = await GetSizesAsync(queue, cancellationToken);
        return sizes.Ready + sizes.Delayed;
    }
}

/// <summary>Registration extension methods for the in-process "memory" queue driver.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the in-process "memory" driver for every configured store whose "Driver" is "memory".
    /// No settings are read beyond the store's own name (used to keep each store's state separate).
    /// </summary>
    public static IServiceCollection AddMemoryDriver(this IServiceCollection services, IConfiguration configuration, string sectionName = "NaravelQueue")
        => services.AddQueueDriver(configuration, "memory", (provider, store) =>
        {
            var configured = store.GetOrDefault("VisibilityTimeoutSeconds", "300");
            var visibilitySeconds = double.Parse(configured);
            if (!(visibilitySeconds > 0))
                throw new InvalidOperationException(
                    $"The Memory queue store '{store.Key}' has VisibilityTimeoutSeconds '{configured}', which is not greater than zero. " +
                    "Set it above the longest job; the default is 300.");
            return new MemoryQueueDriver(
                store.Key,
                TimeSpan.FromSeconds(visibilitySeconds),
                provider.GetRequiredService<TimeProvider>());
        }, sectionName);
}
