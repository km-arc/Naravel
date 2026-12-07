namespace Naravel.Scheduling;

/// <summary>Settings of the scheduler.</summary>
public sealed class SchedulingOptions
{
    /// <summary>The requested lease duration for <see cref="ScheduledTask.WithoutOverlapping"/>. Individual leases are capped at one minute and renewed while the task runs; this is not a maximum task runtime. If renewal stops, the current lease expires within at most one minute. Default one hour. Laravel uses 24 hours.</summary>
    public TimeSpan OverlapTtl { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long the per-minute <see cref="ScheduledTask.OnOneServer"/> lock lasts. It is never released early, so it only has to outlive the minute and any clock difference between servers. Default five minutes.</summary>
    public TimeSpan SlotLockTtl { get; set; } = TimeSpan.FromMinutes(5);
}
