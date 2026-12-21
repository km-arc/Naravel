using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Naravel.Cache;
using Naravel.Cache.Abstractions;
using Naravel.Queue.Jobs;
using Naravel.Queue.Middleware;

namespace Naravel.Queue.Coordination;

/// <summary>
/// Job middleware that lets only one job with the same key run at a time, across every worker that shares the Cache lock store.
/// A job that cannot get the lock is released back to its queue (default) or skipped.
/// </summary>
/// <remarks>
/// <b>Laravel equivalent:</b> <c>Illuminate\Queue\Middleware\WithoutOverlapping</c>.
/// <b>Why it exists:</b> two workers must not process the same invoice or user at once, and .NET locks do not cross processes.
/// <b>Not ported:</b> keys derived from the job class or from reflection; the caller supplies the key.
/// With a Memory lock store the exclusion holds inside one process only. The lock lease is renewed while the job runs and released when it finishes.
/// <see cref="LockTtl"/> is the expiry window after renewal stops; it is not a maximum job runtime. A lost lease cancels the lease token and is logged;
/// the job is not stopped if it ignores cancellation. The token-fenced release stops a late finisher from freeing someone else's lock.
/// </remarks>
public sealed class WithoutOverlapping : IJobMiddleware
{
    internal static readonly TimeSpan DefaultLockTtl = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan LeaseLength = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan DefaultReleaseDelay = TimeSpan.FromSeconds(10);

    /// <summary>Creates the middleware for one caller-supplied key, for example <c>"invoice:" + invoiceId</c>.</summary>
    public WithoutOverlapping(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Key = key;
    }

    /// <summary>The caller-supplied key that identifies the work that must not overlap.</summary>
    public string Key { get; }

    /// <summary>The time-to-live used for the lock lease, capped at one minute for faster recovery after a worker stops renewing. Defaults to 15 minutes and is not a maximum job runtime.</summary>
    public TimeSpan LockTtl { get; private set; } = DefaultLockTtl;

    /// <summary>How long a blocked job waits before it is tried again.</summary>
    public TimeSpan ReleaseDelay { get; private set; } = DefaultReleaseDelay;

    /// <summary><c>true</c> (default) releases a blocked job back to the queue; <c>false</c> skips (drops) it.</summary>
    public bool ReleasesWhenLocked { get; private set; } = true;

    /// <summary>Sets how long a blocked job waits before it is retried. It does not consume an attempt.</summary>
    public WithoutOverlapping ReleaseAfter(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay), "The delay cannot be negative.");
        ReleaseDelay = delay;
        return this;
    }

    /// <summary>Sets the expiry window after renewal stops. It does not impose a maximum job runtime.</summary>
    public WithoutOverlapping ExpireAfter(TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl), "The lock lifetime must be positive.");

        LockTtl = ttl;
        return this;
    }

    /// <summary>Drops a blocked job instead of releasing it, for work where only the first run matters.</summary>
    public WithoutOverlapping DontRelease()
    {
        ReleasesWhenLocked = false;
        return this;
    }

    /// <inheritdoc />
    public async Task InvokeAsync(JobContext context, Func<Task> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var cacheLock = context.Services.GetRequiredService<ICacheLock>();
        var name = CoordinationKeys.Overlap(Key);

        var ttl = LockTtl < LeaseLength ? LockTtl : LeaseLength;
        var lease = await cacheLock.AcquireAsync(name, ttl).ConfigureAwait(false);
        if (lease is null)
        {
            if (ReleasesWhenLocked) context.Release(ReleaseDelay);
            else context.Skip();
            return;
        }

        try
        {
            using var lostWarning = lease.CancellationToken.Register(() => WarnLost(context));
            await next().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                WarnReleaseFailed(context, exception);
            }
        }
    }

    private static void WarnLost(JobContext context) =>
        context.Services.GetService<ILoggerFactory>()?.CreateLogger("Naravel.Queue.Coordination").LogWarning(
            "The WithoutOverlapping lock of job {JobId} on queue {Queue} was lost while the job was running; another worker may have started the same work.",
            context.JobId,
            context.QueueName);

    private static void WarnReleaseFailed(JobContext context, Exception exception) =>
        context.Services.GetService<ILoggerFactory>()?.CreateLogger("Naravel.Queue.Coordination").LogWarning(
            exception,
            "Releasing the WithoutOverlapping lock for job {JobId} on queue {Queue} failed; it expires on its own.",
            context.JobId,
            context.QueueName);
}
