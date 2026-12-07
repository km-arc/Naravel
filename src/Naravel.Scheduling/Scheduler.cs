using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Naravel.Cache;
using Naravel.Cache.Abstractions;

namespace Naravel.Scheduling;

/// <summary>Decides which tasks of a <see cref="Schedule"/> are due in a minute and runs them, with the overlap and one-server guards.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> <c>schedule:run</c> (one pass for one minute). The hosted service calls it once per minute; tests and the fake call it with a chosen minute.</para>
/// <para>A failing task never stops the others. Guards use the lock driver: the lock key is built from the task name, never from user data.</para>
/// <para>The overlap lock is held through a lease renewed while the task runs; the task gets a token cancelled when the lock is lost.</para>
/// </remarks>
public sealed class Scheduler
{
    // Keep recovery from a failed renewal bounded while the lease remains held until disposal.
    internal static readonly TimeSpan LeaseLength = TimeSpan.FromSeconds(60);

    private readonly Schedule _schedule;
    private readonly ICacheLock _locks;
    private readonly IServiceProvider _services;
    private readonly SchedulingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Action<string, string>? _observer;

    internal Scheduler(
        Schedule schedule,
        ICacheLock locks,
        IServiceProvider services,
        SchedulingOptions options,
        TimeProvider time,
        ILogger logger,
        Action<string, string>? observer = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.OverlapTtl, TimeSpan.Zero);

        // A lease needs at least two ticks to choose a renewal interval; fail here and not when a task runs.
        ArgumentOutOfRangeException.ThrowIfLessThan(options.OverlapTtl.Ticks, 2);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.SlotLockTtl, TimeSpan.Zero);
        _schedule = schedule;
        _locks = locks;
        _services = services;
        _options = options;
        _time = time;
        _logger = logger;
        _observer = observer;
    }

    /// <summary>The task list with each task's next due minute, counted from now. Laravel: <c>schedule:list</c>.</summary>
    public IReadOnlyList<ScheduledTaskInfo> List()
    {
        var now = _time.GetUtcNow();
        return _schedule.Tasks.Select(task => new ScheduledTaskInfo(task.Name, task.Expression, task.Pattern.NextAfter(now, task.Zone))).ToArray();
    }

    /// <summary>Whether the named task is due in the minute that contains <paramref name="when"/>: the frequency matches and every filter passes.</summary>
    /// <exception cref="ArgumentException">No task has that name.</exception>
    public bool IsDue(string name, DateTimeOffset when)
    {
        var task = _schedule.Tasks.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal))
            ?? throw new ArgumentException($"No task named '{name}' is scheduled.", nameof(name));
        return task.IsDue(SchedulePattern.Minute(when));
    }

    /// <summary>Fails fast on a setup that would misbehave: <c>OnOneServer</c> with a lock driver that is not shared between instances.</summary>
    /// <exception cref="InvalidOperationException">A task uses <c>OnOneServer</c> and the lock driver is process-local.</exception>
    public void Validate()
    {
        if (_locks.IsShared) return;
        var names = _schedule.Tasks.Where(t => t.SingleServer).Select(t => t.Name).ToArray();
        if (names.Length > 0)
        {
            throw new InvalidOperationException(
                $"OnOneServer is used by {string.Join(", ", names)}, but the cache lock driver '{_locks.GetType().Name}' is not shared between processes, so every instance would run the task. Configure a shared lock driver (Redis or another provider whose `ICacheLock.IsShared` is `true`).");
        }
    }

    /// <summary>Runs every task due in the minute that contains <paramref name="now"/> and waits for them all.</summary>
    public Task RunDueAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
        => Task.WhenAll(StartDue(now, cancellationToken));

    /// <summary>Starts every due task without waiting; the caller tracks the returned tasks.</summary>
    internal IReadOnlyList<Task> StartDue(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var minute = SchedulePattern.Minute(now);
        var started = new List<Task>();
        foreach (var task in _schedule.Tasks)
        {
            var due = false;
            try
            {
                due = task.IsDue(minute);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Evaluating when scheduled task {Task} is due failed; the task is skipped for this minute.", task.Name);
                continue;
            }

            if (due) started.Add(Task.Run(() => RunAsync(task, minute, cancellationToken), CancellationToken.None));
        }

        return started;
    }

    private async Task RunAsync(ScheduledTask task, DateTimeOffset minute, CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        using var activity = SchedulingTelemetry.ActivitySource.StartActivity("naravel.scheduling.task");
        activity?.SetTag("task", task.Name);
        CacheLockLease? lease = null;
        CacheLockLease? slotLease = null;
        CancellationTokenSource? handlerCancellation = null;
        CancellationTokenRegistration lostLog = default;
        var outcome = SchedulingTelemetry.Succeeded;
        try
        {
            if (task.SingleServer)
            {
                slotLease = await _locks.AcquireAsync(
                    $"schedule:slot:{task.Name}:{minute:yyyyMMddHHmm}",
                    _options.SlotLockTtl,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (slotLease is null)
                {
                    outcome = SchedulingTelemetry.SkippedOtherServer;
                    return;
                }

                ScheduleSlotRelease(slotLease, task.Name);
                slotLease = null;
            }

            var handlerToken = cancellationToken;
            if (task.PreventOverlap)
            {
                // This sets the lease duration, not a maximum task runtime. The lease is renewed while the task runs,
                // so an instance that dies frees it within LeaseLength instead of after the configured duration.
                var configuredTtl = task.OverlapTtl ?? _options.OverlapTtl;
                lease = await _locks.AcquireAsync(
                    $"schedule:overlap:{task.Name}",
                    configuredTtl < LeaseLength ? configuredTtl : LeaseLength,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (lease is null)
                {
                    outcome = SchedulingTelemetry.SkippedOverlap;
                    return;
                }

                // The task is told to stop when the lock is lost; it is not stopped by force.
                handlerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.CancellationToken);
                handlerToken = handlerCancellation.Token;
                lostLog = lease.CancellationToken.Register(() => _logger.LogError(
                    "The overlap lock of scheduled task {Task} was lost while it was running; another instance may have started it.",
                    task.Name));
            }

            await using var scope = _services.CreateAsyncScope();
            await task.Handler(scope.ServiceProvider, handlerToken).ConfigureAwait(false);
            await RunSuccessHooksAsync(task).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = SchedulingTelemetry.Cancelled;
        }
        catch (OperationCanceledException) when (lease is { IsLost: true })
        {
            // The task stopped because it lost the lock: not a failure of the task, so no failure hooks run. The loss itself was logged when it happened.
            outcome = SchedulingTelemetry.Lost;
        }
        catch (Exception exception)
        {
            outcome = SchedulingTelemetry.Failed;
            _logger.LogError(exception, "Scheduled task {Task} failed.", task.Name);
            await RunFailureHooksAsync(task, exception).ConfigureAwait(false);
        }
        finally
        {
            lostLog.Dispose();
            handlerCancellation?.Dispose();
            if (slotLease is not null)
            {
                try
                {
                    await slotLease.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Releasing the one-server slot for scheduled task {Task} failed; it expires on its own.", task.Name);
                }
            }

            if (lease is not null)
            {
                try
                {
                    // Stops the renewal and releases the lock with its own token.
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Releasing the overlap lock of scheduled task {Task} failed; it expires on its own.", task.Name);
                }
            }

            var tags = new KeyValuePair<string, object?>[] { new("task", task.Name), new("outcome", outcome) };
            SchedulingTelemetry.Runs.Add(1, tags);
            SchedulingTelemetry.Duration.Record(_time.GetElapsedTime(started).TotalMilliseconds, tags);
            activity?.SetTag("outcome", outcome);
            _observer?.Invoke(task.Name, outcome);
        }
    }

    private void ScheduleSlotRelease(CacheLockLease lease, string taskName)
    {
        ITimer? timer = null;
        timer = _time.CreateTimer(
            _ =>
            {
                timer?.Dispose();
                _ = ReleaseSlotAsync(lease, taskName);
            },
            null,
            _options.SlotLockTtl,
            Timeout.InfiniteTimeSpan);
    }

    private async Task ReleaseSlotAsync(CacheLockLease lease, string taskName)
    {
        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Releasing the one-server slot for scheduled task {Task} failed; it expires on its own.", taskName);
        }
    }

    private async Task RunSuccessHooksAsync(ScheduledTask task)
    {
        foreach (var hook in task.SuccessHooks)
        {
            try
            {
                await hook().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "A hook of scheduled task {Task} failed.", task.Name);
            }
        }
    }

    private async Task RunFailureHooksAsync(ScheduledTask task, Exception failure)
    {
        foreach (var hook in task.FailureHooks)
        {
            try
            {
                await hook(failure).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "A hook of scheduled task {Task} failed.", task.Name);
            }
        }
    }
}
