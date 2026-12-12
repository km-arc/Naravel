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
    private sealed class QueueState
    {
        public List<QueuedMessage> Messages { get; } = [];
        public object SyncGate { get; } = new();
        public int ActiveOperations;
    }

    private static readonly object StateRegistryGate = new();
    private static readonly ConcurrentDictionary<string, QueueState> States = new();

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

    private (QueueState State, string Key) Enter(string queue)
    {
        var key = Key(queue);
        lock (StateRegistryGate)
        {
            var state = States.GetOrAdd(key, _ => new QueueState());
            state.ActiveOperations++;
            return (state, key);
        }
    }

    private void Leave(string queueKey, QueueState state)
    {
        lock (StateRegistryGate)
        {
            state.ActiveOperations--;
            if (state.ActiveOperations == 0 && state.Messages.Count == 0
                && States.TryGetValue(queueKey, out var current)
                && ReferenceEquals(current, state))
            {
                States.TryRemove(queueKey, out _);
            }
        }
    }

    private T WithQueue<T>(string queue, CancellationToken cancellationToken, Func<QueueState, T> action)
    {
        var (state, key) = Enter(queue);
        lock (state.SyncGate)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return action(state);
            }
            finally
            {
                Leave(key, state);
            }
        }
    }

    internal static int StateCountForTests(string keyPrefix)
        => States.Keys.Count(key => key.StartsWith(keyPrefix, StringComparison.Ordinal));

    /// <inheritdoc />
    public Task PushAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        if (message.CreatedAt == default) message.CreatedAt = now;
        if (message.AvailableAt == default) message.AvailableAt = now;

        WithQueue(message.Queue, cancellationToken, state =>
        {
            state.Messages.Add(message);
            return true;
        });
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<QueuedMessage?> PopAsync(string queue, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        return Task.FromResult(WithQueue(queue, cancellationToken, state =>
        {
            foreach (var expired in state.Messages.Where(message =>
                         message.ReservedAt is { } reservedAt && reservedAt + _visibilityTimeout <= now))
            {
                expired.ReservedAt = null;
                expired.ReservationId = null;
                expired.Attempts++;
            }

            var candidate = state.Messages
                .Where(m => m.ReservedAt == null && m.AvailableAt <= now)
                .OrderByDescending(m => m.Priority)
                .ThenBy(m => m.AvailableAt)
                .FirstOrDefault();

            if (candidate == null) return (QueuedMessage?)null;

            candidate.ReservedAt = now;
            candidate.ReservationId = Guid.NewGuid().ToString("N");
            return QueueEnvelopeJson.Clone(candidate);
        }));
    }

    /// <inheritdoc />
    public Task AckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => _ = TryAckAsync(message, cancellationToken);

    /// <inheritdoc />
    public Task<bool> TryAckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(WithQueue(message.Queue, cancellationToken, state =>
        {
            var existing = state.Messages.FirstOrDefault(m => m.Id == message.Id);
            if (existing is null || !OwnsReservation(existing, message, _timeProvider.GetUtcNow())) return false;
            state.Messages.Remove(existing);
            return true;
        }));
    }

    /// <inheritdoc />
    public Task ReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
        => _ = TryReleaseAsync(message, delay, cancellationToken);

    /// <inheritdoc />
    public Task<bool> TryReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(WithQueue(message.Queue, cancellationToken, state =>
        {
            var existing = state.Messages.FirstOrDefault(m => m.Id == message.Id);
            if (existing == null || !OwnsReservation(existing, message, _timeProvider.GetUtcNow())) return false;
            existing.Attempts = message.Attempts;
            existing.Error = message.Error;
            existing.ReservedAt = null;
            existing.ReservationId = null;
            existing.AvailableAt = _timeProvider.GetUtcNow() + delay;
            return true;
        }));
    }

    /// <inheritdoc />
    public Task FailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => _ = TryFailAsync(message, cancellationToken);

    /// <inheritdoc />
    public Task<bool> TryFailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(WithQueue(message.Queue, cancellationToken, state =>
        {
            var existing = state.Messages.FirstOrDefault(m => m.Id == message.Id);
            if (existing is null || !OwnsReservation(existing, message, _timeProvider.GetUtcNow())) return false;
            state.Messages.Remove(existing);
            return true;
        }));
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
        return Task.FromResult(WithQueue(queue, cancellationToken, state =>
        {
            var ready = state.Messages.LongCount(message => message.ReservedAt is null && message.AvailableAt <= now);
            var delayed = state.Messages.LongCount(message => message.ReservedAt is null && message.AvailableAt > now);
            var reserved = state.Messages.LongCount(message => message.ReservedAt is not null);
            return new QueueSizes(ready, delayed, reserved);
        }));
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
