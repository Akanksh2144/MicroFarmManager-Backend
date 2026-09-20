using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MicroFarmManager.Worker;

/// <summary>
/// Placeholder for the scheduled background work: nightly plan refresh,
/// daily task generation, subscription cutoffs and delivery reminders.
/// </summary>
public sealed class PlanningHeartbeatWorker(ILogger<PlanningHeartbeatWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("Background pass at {TimestampUtc}.", DateTimeOffset.UtcNow);

            try
            {
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
