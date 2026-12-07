using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Naravel.Queue.File;

internal static class FileQueueTelemetry
{
    internal static readonly Meter Meter = new("Naravel.Queue.File");
    internal static readonly ActivitySource ActivitySource = new("Naravel.Queue.File");
    internal static readonly Counter<long> Operations = Meter.CreateCounter<long>("naravel.queue.file.quarantine.operations");
}
