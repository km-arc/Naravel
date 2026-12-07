using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Naravel.Cache.Diagnostics;

internal static class CacheTelemetry
{
    internal static readonly Meter Meter = new("Naravel.Cache");
    internal static readonly ActivitySource ActivitySource = new("Naravel.Cache");
    internal static readonly Counter<long> Allowed = Meter.CreateCounter<long>("naravel.cache.ratelimiter.allowed");
    internal static readonly Counter<long> Rejected = Meter.CreateCounter<long>("naravel.cache.ratelimiter.rejected");
    internal static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("naravel.cache.ratelimiter.duration", "ms");
    internal static readonly Counter<long> LockOperations = Meter.CreateCounter<long>("naravel.cache.lock.operations");

    internal static Activity? StartLockActivity(string operation)
    {
        var activity = ActivitySource.StartActivity($"cache.lock.{operation}", ActivityKind.Client);
        activity?.SetTag("naravel.cache.operation", operation);
        return activity;
    }

    internal static void RecordLockOperation(string operation, string result)
    {
        LockOperations.Add(1,
            new KeyValuePair<string, object?>("naravel.cache.operation", operation),
            new KeyValuePair<string, object?>("naravel.cache.outcome", result));
    }
}
