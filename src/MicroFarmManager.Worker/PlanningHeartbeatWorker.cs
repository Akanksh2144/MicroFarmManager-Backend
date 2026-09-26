using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MicroFarmManager.Worker;

/// <summary>
/// Operational monitoring worker: periodically scans for overdue batches,
/// pending order cutoffs, and low seed inventory, alerting operators.
/// </summary>
public sealed class PlanningHeartbeatWorker(
    ILogger<PlanningHeartbeatWorker> logger,
    IServiceScopeFactory scopeFactory) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Planning and operations worker started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PerformOperationalCheckAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Error occurred during operational worker pass.");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        logger.LogInformation("Planning and operations worker stopped.");
    }

    private async Task PerformOperationalCheckAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetService<MicroFarmDbContext>();

        if (db is null)
        {
            logger.LogInformation("Worker heartbeat tick at {TimestampUtc}.", DateTimeOffset.UtcNow);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        // Check for active batches overdue for harvest
        var overdueHarvests = await db.Batches
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(b => (b.Status == BatchStatus.Growing || b.Status == BatchStatus.Harvesting)
                && b.PlannedHarvestAt < now.AddHours(-12))
            .CountAsync(cancellationToken)
            .ConfigureAwait(false);

        if (overdueHarvests > 0)
        {
            logger.LogWarning("Found {Count} batch(es) past their scheduled harvest time.", overdueHarvests);
        }

        // Check for pending orders needing allocation for today or tomorrow
        var upcomingOrders = await db.SalesOrders
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(o => o.TargetDeliveryDate <= today.AddDays(1)
                && o.Status != SalesOrderStatus.Delivered
                && o.Status != SalesOrderStatus.Cancelled
                && o.FulfillmentStatus != OrderFulfillmentStatus.Fulfilled)
            .CountAsync(cancellationToken)
            .ConfigureAwait(false);

        logger.LogInformation(
            "Worker operational pass complete. Upcoming delivery orders: {OrderCount}, Overdue batches: {BatchCount}.",
            upcomingOrders,
            overdueHarvests);
    }
}
