using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Naravel.Queue.Drivers;

namespace Naravel.Queue.Database;

/// <summary>
/// Database-backed driver, works with any EF Core provider (SQL Server, PostgreSQL/Npgsql, SQLite,
/// MySQL, ...) - equivalent to Laravel's "database" queue driver.
///
/// Reservation uses a compare-and-swap update (ExecuteUpdateAsync, EF Core 7+): a candidate row is
/// only actually claimed if its ReservedAt was still null at update time, so two workers racing for
/// the same row cannot both succeed, without needing provider-specific locking hints.
/// </summary>
public class DatabaseQueueDriver<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] TContext> : IQueueDriver, IIdempotentQueueDriver where TContext : DbContext
{
    private readonly IDbContextFactory<TContext> _contextFactory;
    private readonly TimeProvider _timeProvider;

    private readonly TimeSpan _visibilityTimeout;
    /// <inheritdoc />
    public TimeSpan? VisibilityTimeout => _visibilityTimeout;

    /// <summary>Initializes the driver with a context factory, clock and optional visibility timeout (default five minutes).</summary>
    /// <param name="contextFactory">Creates the context for each operation.</param>
    /// <param name="timeProvider">The clock used for queue availability and reservation timestamps.</param>
    /// <param name="visibilityTimeout">How long a popped job stays reserved before it can be reclaimed; five minutes when omitted. It must be greater than zero:
    /// with zero or a negative value every reservation would count as stale at once, and a second worker could take a job while the first still runs it.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="visibilityTimeout"/> is zero or negative.</exception>
    public DatabaseQueueDriver(IDbContextFactory<TContext> contextFactory, TimeSpan? visibilityTimeout = null, TimeProvider? timeProvider = null)
    {
        var timeout = visibilityTimeout ?? TimeSpan.FromMinutes(5);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(visibilityTimeout), visibilityTimeout, "The visibility timeout must be greater than zero.");

        _contextFactory = contextFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _visibilityTimeout = timeout;
    }

    /// <inheritdoc />
    public async Task PushAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        if (message.CreatedAt == default) message.CreatedAt = now;
        if (message.AvailableAt == default) message.AvailableAt = now;

        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        db.Set<JobRecord>().Add(JobRecordMapper.ToRecord(message));
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task PushIfAbsentAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        if (message.CreatedAt == default) message.CreatedAt = now;
        if (message.AvailableAt == default) message.AvailableAt = now;

        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        if (await db.Set<JobRecord>().AnyAsync(job => job.Id == message.Id, cancellationToken))
            return;

        db.Set<JobRecord>().Add(JobRecordMapper.ToRecord(message));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            await using var verification = await _contextFactory.CreateDbContextAsync(cancellationToken);
            if (!await verification.Set<JobRecord>().AnyAsync(job => job.Id == message.Id, cancellationToken))
                throw;
        }
    }

    /// <inheritdoc />
    public async Task<QueuedMessage?> PopAsync(string queue, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var now = _timeProvider.GetUtcNow();

        // Expiry is stored and compared as UTC ticks so SQLite performs a numeric comparison.
        var nowTicks = now.UtcTicks;
        await db.Set<JobRecord>()
            .Where(j => j.Queue == queue && j.FailedAt == null
                && ((j.ReservationExpiresAtTicks != null && j.ReservationExpiresAtTicks <= nowTicks)
                    || (j.ReservationExpiresAtTicks == null && j.ReservedAt != null)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.ReservedAt, (DateTimeOffset?)null)
                .SetProperty(j => j.ReservationExpiresAtTicks, (long?)null)
                .SetProperty(j => j.ReservationId, (string?)null)
                .SetProperty(j => j.Attempts, j => j.Attempts + 1), cancellationToken);

        // Grab a batch of candidates in priority/availability order, then try to claim them one by one.
        var candidates = await db.Set<JobRecord>()
            .Where(j => j.Queue == queue && j.ReservedAt == null && j.ReservationId == null
                && j.ReservationExpiresAtTicks == null && j.FailedAt == null && j.AvailableAt <= now)
            .OrderByDescending(j => j.Priority)
            .ThenBy(j => j.AvailableAt)
            .Take(20)
            .ToListAsync(cancellationToken);

        foreach (var candidate in candidates)
        {
            var reservationId = Guid.NewGuid().ToString("N");
            var expiresAtTicks = (now + _visibilityTimeout).UtcTicks;
            var affected = await db.Set<JobRecord>()
                .Where(j => j.Id == candidate.Id && j.ReservedAt == null
                    && j.ReservationId == null && j.ReservationExpiresAtTicks == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.ReservedAt, now)
                    .SetProperty(j => j.ReservationId, reservationId)
                    .SetProperty(j => j.ReservationExpiresAtTicks, expiresAtTicks), cancellationToken);

            if (affected == 1)
            {
                candidate.ReservedAt = now;
                candidate.ReservationId = reservationId;
                candidate.ReservationExpiresAtTicks = expiresAtTicks;
                return ToMessage(candidate);
            }
            // affected == 0 means another worker claimed it between our SELECT and UPDATE - try the next candidate.
        }

        return null;
    }

    /// <inheritdoc />
    public async Task AckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => await TryAckAsync(message, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> TryAckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await Owned(db, message).ExecuteDeleteAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
        => await TryReleaseAsync(message, delay, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> TryReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var availableAt = _timeProvider.GetUtcNow() + delay;
        var rows = await Owned(db, message)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.ReservedAt, (DateTimeOffset?)null)
                .SetProperty(j => j.ReservationExpiresAtTicks, (long?)null)
                .SetProperty(j => j.ReservationId, (string?)null)
                .SetProperty(j => j.AvailableAt, availableAt)
                .SetProperty(j => j.Attempts, message.Attempts)
                .SetProperty(j => j.Error, message.Error), cancellationToken);
        return rows > 0;
    }

    /// <inheritdoc />
    public async Task FailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => await TryFailAsync(message, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> TryFailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await Owned(db, message)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.FailedAt, _timeProvider.GetUtcNow())
                .SetProperty(j => j.ReservationExpiresAtTicks, (long?)null)
                .SetProperty(j => j.ReservationId, (string?)null)
                .SetProperty(j => j.Attempts, message.Attempts)
                .SetProperty(j => j.Error, message.Error), cancellationToken);
        return rows > 0;
    }

    // The token and unexpired deadline are included in the terminal UPDATE/DELETE predicate, so a stale delivery has no effect.
    private IQueryable<JobRecord> Owned(TContext db, QueuedMessage message)
    {
        var id = message.Id;
        var reservationId = message.ReservationId;
        if (string.IsNullOrEmpty(reservationId))
            return db.Set<JobRecord>().Where(_ => false);

        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        return db.Set<JobRecord>().Where(j =>
            j.Id == id
            && j.ReservationId == reservationId
            && j.ReservationExpiresAtTicks != null
            && j.ReservationExpiresAtTicks > nowTicks);
    }

    /// <inheritdoc />
    public async Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var now = _timeProvider.GetUtcNow();
        var pending = db.Set<JobRecord>().Where(j => j.Queue == queue && j.FailedAt == null);
        var ready = await pending.LongCountAsync(j => j.ReservedAt == null && j.AvailableAt <= now, cancellationToken);
        var delayed = await pending.LongCountAsync(j => j.ReservedAt == null && j.AvailableAt > now, cancellationToken);
        var reserved = await pending.LongCountAsync(j => j.ReservedAt != null, cancellationToken);
        return new QueueSizes(ready, delayed, reserved);
    }

    /// <inheritdoc />
    public async Task<long> SizeAsync(string queue, CancellationToken cancellationToken = default)
    {
        var sizes = await GetSizesAsync(queue, cancellationToken);
        return sizes.Ready + sizes.Delayed;
    }

    private static QueuedMessage ToMessage(JobRecord r) => new()
    {
        Id = r.Id,
        Queue = r.Queue,
        Connection = r.Connection,
        JobType = r.JobType,
        Payload = r.Payload,
        Attempts = r.Attempts,
        MaxAttempts = r.MaxAttempts,
        Priority = r.Priority,
        CreatedAt = r.CreatedAt,
        AvailableAt = r.AvailableAt,
        ReservedAt = r.ReservedAt,
        ReservationId = r.ReservationId,
        UniqueOwnerToken = r.UniqueOwnerToken,
        Error = r.Error,
        ChainedJobPayload = r.ChainedJobPayload,
        BatchId = r.BatchId,
        TraceParent = r.TraceParent,
        TraceState = r.TraceState
    };
}
