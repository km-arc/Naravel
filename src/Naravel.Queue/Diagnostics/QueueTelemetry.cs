using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Naravel.Queue.Diagnostics;

internal static class QueueTelemetry
{
    internal static readonly Meter Meter = new("Naravel.Queue");
    internal static readonly ActivitySource ActivitySource = new("Naravel.Queue");
    internal static readonly Counter<long> Processed = Meter.CreateCounter<long>("naravel.queue.processed");
    internal static readonly Counter<long> Failed = Meter.CreateCounter<long>("naravel.queue.failed");
    internal static readonly Counter<long> Retried = Meter.CreateCounter<long>("naravel.queue.retried");
    internal static readonly Counter<long> Outcome = Meter.CreateCounter<long>("naravel.queue.outcome");
    internal static readonly Histogram<double> ProcessingDuration = Meter.CreateHistogram<double>("naravel.queue.processing.duration", "ms");
    internal static readonly Counter<long> BatchDispatchMembers = Meter.CreateCounter<long>("naravel.queue.batch.dispatch.members");
    internal static readonly Counter<long> BatchReconciliations = Meter.CreateCounter<long>("naravel.queue.batch.reconciliations");
    internal static readonly Counter<long> BatchReconciliationFailures = Meter.CreateCounter<long>("naravel.queue.batch.reconciliation.failures");
}