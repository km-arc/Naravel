using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Naravel.Queue.Diagnostics;

namespace Naravel.Queue.Batching;

internal sealed class BatchReconcilerHostedService(
    IBatchRepository repository,
    IBatchMemberDispatcher dispatcher,
    IBatchDispatchLock dispatchLock,
    IOptions<BatchReconcilerOptions> options,
    TimeProvider timeProvider,
    ILogger<BatchReconcilerHostedService> logger) : BackgroundService
{
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        options.Value.Validate();
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        using var timer = new PeriodicTimer(settings.PollInterval, timeProvider);
        do
        {
            try
            {
                await ReconcileStuckBatchesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                QueueTelemetry.BatchReconciliationFailures.Add(1, new KeyValuePair<string, object?>("failure", "scan"));
                logger.LogError(
                    "Naravel.Queue: batch reconciliation scan failed ({ExceptionType}).",
                    exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task ReconcileStuckBatchesAsync(CancellationToken stoppingToken)
    {
        var cutoff = timeProvider.GetUtcNow() - options.Value.DispatchingThreshold;
        var batchIds = await repository.GetDispatchingBatchIdsAsync(cutoff, stoppingToken);
        foreach (var batchId in batchIds)
        {
            stoppingToken.ThrowIfCancellationRequested();
            var lease = await dispatchLock.TryAcquireAsync(batchId, stoppingToken);
            if (lease is null) continue;

            using var leaseCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                stoppingToken, lease.CancellationToken);
            try
            {
                using var activity = QueueTelemetry.ActivitySource.StartActivity("queue.batch.reconcile", ActivityKind.Internal);
                activity?.SetTag("messaging.operation", "reconcile");
                await repository.ReconcileAsync(
                    batchId,
                    lease.FencingToken,
                    dispatcher.PublishAsync,
                    leaseCancellation.Token);
                QueueTelemetry.BatchReconciliations.Add(1, new KeyValuePair<string, object?>("operation", "reconcile"));
            }
            catch (PartialBatchDispatchException)
            {
                QueueTelemetry.BatchReconciliationFailures.Add(1, new KeyValuePair<string, object?>("failure", "partial"));
                logger.LogWarning("Naravel.Queue: batch {BatchId} remains partially dispatched and will be retried by a later scan.", batchId);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                QueueTelemetry.BatchReconciliationFailures.Add(1, new KeyValuePair<string, object?>("failure", "lease_lost"));
                logger.LogWarning("Naravel.Queue: batch {BatchId} reconciliation stopped after its lock lease was lost.", batchId);
            }
            catch (Exception exception)
            {
                QueueTelemetry.BatchReconciliationFailures.Add(1, new KeyValuePair<string, object?>("failure", "dispatch"));
                logger.LogError(
                    "Naravel.Queue: batch {BatchId} reconciliation failed ({ExceptionType}).",
                    batchId,
                    exception.GetType().Name);
            }
            finally
            {
                await lease.DisposeAsync();
            }
        }
    }
}
