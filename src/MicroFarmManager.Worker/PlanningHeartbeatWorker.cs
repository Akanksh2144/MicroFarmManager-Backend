using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MicroFarmManager.Worker;

/// <summary>
/// Operational monitoring worker: periodically scans for overdue batches,
/// pending order cutoffs, and low seed inventory, writing actionable alerts
/// to the database and broadcasting events to connected operators.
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
        var realtime = scope.ServiceProvider.GetService<IRealtimeEventService>();

        if (db is null)
        {
            logger.LogInformation("Worker heartbeat tick at {TimestampUtc}.", DateTimeOffset.UtcNow);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var createdAlertsCount = 0;

        // 1. Check for active batches overdue for harvest
        var overdueBatches = await db.Batches
            .IgnoreQueryFilters()
            .Where(b => (b.Status == BatchStatus.Growing || b.Status == BatchStatus.Harvesting)
                && b.PlannedHarvestAt < now.AddHours(-6))
            .Take(100)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var b in overdueBatches)
        {
            var alreadyAlerted = await db.SystemAlerts
                .IgnoreQueryFilters()
                .AnyAsync(a => a.OrganizationId == b.OrganizationId
                            && a.EntityId == b.Id
                            && a.AlertType == "harvest_overdue"
                            && !a.IsDismissed, cancellationToken)
                .ConfigureAwait(false);

            if (!alreadyAlerted)
            {
                var alert = new SystemAlertRecord
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = b.OrganizationId,
                    FacilityId = b.FacilityId,
                    AlertType = "harvest_overdue",
                    Severity = "critical",
                    Title = $"Harvest Overdue: {b.BatchNumber}",
                    Message = $"Batch {b.BatchNumber} was scheduled for harvest at {b.PlannedHarvestAt:g}. Quality and yield may deteriorate if not cut immediately.",
                    EntityType = "batch",
                    EntityId = b.Id,
                    IsRead = false,
                    IsDismissed = false,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };

                db.SystemAlerts.Add(alert);
                createdAlertsCount++;

                realtime?.Publish(b.OrganizationId, "alert.created", new
                {
                    alertId = alert.Id,
                    title = alert.Title,
                    severity = alert.Severity,
                });
            }
        }

        // 2. Check for pending orders needing delivery / allocation for today or tomorrow
        var upcomingOrders = await db.SalesOrders
            .IgnoreQueryFilters()
            .Where(o => o.TargetDeliveryDate <= today.AddDays(1)
                && o.Status != SalesOrderStatus.Delivered
                && o.Status != SalesOrderStatus.Cancelled
                && o.FulfillmentStatus != OrderFulfillmentStatus.Fulfilled)
            .Take(100)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var o in upcomingOrders)
        {
            var alreadyAlerted = await db.SystemAlerts
                .IgnoreQueryFilters()
                .AnyAsync(a => a.OrganizationId == o.OrganizationId
                            && a.EntityId == o.Id
                            && a.AlertType == "order_cutoff"
                            && !a.IsDismissed, cancellationToken)
                .ConfigureAwait(false);

            if (!alreadyAlerted)
            {
                var alert = new SystemAlertRecord
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = o.OrganizationId,
                    AlertType = "order_cutoff",
                    Severity = "warning",
                    Title = $"Approaching Delivery Cutoff: {o.OrderNumber}",
                    Message = $"Sales order {o.OrderNumber} is scheduled for delivery on {o.TargetDeliveryDate:yyyy-MM-dd}. Verify harvest allocations and packaging status.",
                    EntityType = "order",
                    EntityId = o.Id,
                    IsRead = false,
                    IsDismissed = false,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };

                db.SystemAlerts.Add(alert);
                createdAlertsCount++;

                realtime?.Publish(o.OrganizationId, "alert.created", new
                {
                    alertId = alert.Id,
                    title = alert.Title,
                    severity = alert.Severity,
                });
            }
        }

        // 3. Check for expiring packaged stock in cold storage
        var expiringStock = await db.PackagedStock
            .IgnoreQueryFilters()
            .Where(s => s.BestByDate <= today.AddDays(2) && s.UnitsOnHand > 0 && s.Status == PackagedStockStatus.Available)
            .Take(100)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var s in expiringStock)
        {
            var alreadyAlerted = await db.SystemAlerts
                .IgnoreQueryFilters()
                .AnyAsync(a => a.OrganizationId == s.OrganizationId
                            && a.EntityId == s.Id
                            && a.AlertType == "stock_expiry"
                            && !a.IsDismissed, cancellationToken)
                .ConfigureAwait(false);

            if (!alreadyAlerted)
            {
                var isExpired = s.BestByDate < today;
                var alert = new SystemAlertRecord
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = s.OrganizationId,
                    FacilityId = s.FacilityId,
                    AlertType = "stock_expiry",
                    Severity = isExpired ? "critical" : "warning",
                    Title = $"Cold Storage Alert: Lot {s.PackageLotNumber}",
                    Message = $"{s.UnitsOnHand} units in Lot {s.PackageLotNumber} {(isExpired ? "expired" : "expire")} on {s.BestByDate:yyyy-MM-dd}.",
                    EntityType = "packaged_stock",
                    EntityId = s.Id,
                    IsRead = false,
                    IsDismissed = false,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };

                db.SystemAlerts.Add(alert);
                createdAlertsCount++;

                realtime?.Publish(s.OrganizationId, "alert.created", new
                {
                    alertId = alert.Id,
                    title = alert.Title,
                    severity = alert.Severity,
                });
            }
        }

        if (createdAlertsCount > 0)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Worker generated and saved {Count} actionable alerts.", createdAlertsCount);
        }

        logger.LogInformation(
            "Worker operational pass complete. Upcoming orders: {OrderCount}, Overdue batches: {BatchCount}, New alerts: {AlertCount}.",
            upcomingOrders.Count,
            overdueBatches.Count,
            createdAlertsCount);
    }
}
