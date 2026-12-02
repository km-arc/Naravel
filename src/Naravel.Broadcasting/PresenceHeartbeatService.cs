using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Naravel.Broadcasting;

/// <summary>Refreshes the presence entries of this instance's connections every third of the entry lifetime.</summary>
internal sealed class PresenceHeartbeatService(
    PresenceService presence,
    IOptionsMonitor<BroadcastingOptions> options,
    TimeProvider time,
    ILogger<PresenceHeartbeatService> logger) : BackgroundService
{
    private static TimeSpan Period(BroadcastingOptions value)
    {
        var ttl = value.PresenceEntryTtl;
        if (ttl < TimeSpan.FromSeconds(3))
        {
            ttl = TimeSpan.FromSeconds(3);
        }

        return ttl / 3;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var gate = new object();
        var currentPeriod = Period(options.CurrentValue);
        CancellationTokenSource? periodCts = null;

        void ReplaceTimer(TimeSpan period)
        {
            lock (gate)
            {
                if (period == currentPeriod)
                {
                    return;
                }

                currentPeriod = period;
                try
                {
                    periodCts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        using var subscription = options.OnChange((updated, name) =>
        {
            if (string.IsNullOrEmpty(name))
            {
                ReplaceTimer(Period(updated));
            }
        });

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TimeSpan activePeriod;
                CancellationTokenSource currentPeriodCts;
                lock (gate)
                {
                    activePeriod = currentPeriod;
                    currentPeriodCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    periodCts = currentPeriodCts;
                }

                using (currentPeriodCts)
                using (var timer = new PeriodicTimer(activePeriod, time))
                {
                    try
                    {
                        while (await timer.WaitForNextTickAsync(currentPeriodCts.Token).ConfigureAwait(false))
                        {
                            try
                            {
                                await presence.RefreshAllAsync(stoppingToken).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                logger.LogWarning(ex, "Refreshing the presence entries failed; the next tick tries again.");
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                    {
                        // PresenceEntryTtl changed: recreate the timer with the updated period.
                    }
                    finally
                    {
                        lock (gate)
                        {
                            if (ReferenceEquals(periodCts, currentPeriodCts))
                            {
                                periodCts = null;
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }
}
