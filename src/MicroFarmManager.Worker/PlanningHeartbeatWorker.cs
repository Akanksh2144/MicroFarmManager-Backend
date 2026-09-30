using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MicroFarmManager.Worker;

/// <summary>
/// Operational monitoring worker: periodically scans for overdue batches,
/// pending order cutoffs, and expiring packaged stock, writing actionable alerts
/// to the database and broadcasting events to connected operators.
/// </summary>
/// <remarks>
/// Each (entity, alert type) pair is alerted at most once, so dismissing an alert keeps it dismissed.
/// </remarks>
public sealed class PlanningHeartbeatWorker(
    ILogger<PlanningHeartbeatWorker> logger,
    IServiceScopeFactory scopeFactory) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private const int BatchSize = 200;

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
        var db = scope.ServiceProvider.GetRequiredService<MicroFarmDbContext>();
        var realtime = scope.ServiceProvider.GetRequiredService<IRealtimeEventService>();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var acquired = await db.Database
            .SqlQuery<bool>($"select pg_try_advisory_xact_lock(hashtextextended('worker:operational-alerts', 0)) as \"Value\"")
            .SingleAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!acquired)
        {
            logger.LogDebug("Another worker instance is running the operational pass; skipping.");
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var alerts = new List<SystemAlertRecord>();

        var overdueBatches = await db.Batches
            .IgnoreQueryFilters()
            .Where(b => (b.Status == BatchStatus.Growing || b.Status == BatchStatus.Harvesting)
                && b.PlannedHarvestAt < now.AddHours(-6)
                && !db.SystemAlerts.IgnoreQueryFilters().Any(a => a.OrganizationId == b.OrganizationId
                    && a.EntityId == b.Id
                    && a.AlertType == "harvest_overdue"))
            .OrderBy(b => b.PlannedHarvestAt)
            .Take(BatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var b in overdueBatches)
        {
            alerts.Add(NewAlert(
                b.OrganizationId,
                b.FacilityId,
                "harvest_overdue",
                "critical",
                $"Harvest Overdue: {b.BatchNumber}",
                $"Batch {b.BatchNumber} was scheduled for harvest at {b.PlannedHarvestAt:u}. Quality and yield may deteriorate if not cut immediately.",
                "batch",
                b.Id,
                now));
        }

        var upcomingOrders = await db.SalesOrders
            .IgnoreQueryFilters()
            .Where(o => o.TargetDeliveryDate <= today.AddDays(1)
                && o.Status != SalesOrderStatus.Draft
                && o.Status != SalesOrderStatus.Delivered
                && o.Status != SalesOrderStatus.Cancelled
                && o.FulfillmentStatus != OrderFulfillmentStatus.Fulfilled
                && !db.SystemAlerts.IgnoreQueryFilters().Any(a => a.OrganizationId == o.OrganizationId
                    && a.EntityId == o.Id
                    && a.AlertType == "order_cutoff"))
            .OrderBy(o => o.TargetDeliveryDate)
            .Take(BatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var o in upcomingOrders)
        {
            alerts.Add(NewAlert(
                o.OrganizationId,
                o.FacilityId,
                "order_cutoff",
                "warning",
                $"Approaching Delivery Cutoff: {o.OrderNumber}",
                $"Sales order {o.OrderNumber} is scheduled for delivery on {o.TargetDeliveryDate:yyyy-MM-dd}. Verify harvest allocations and packaging status.",
                "order",
                o.Id,
                now));
        }

        // Expiring and expired are separate alert types so an expiring lot escalates once when it expires.
        var expiringStock = await db.PackagedStock
            .IgnoreQueryFilters()
            .Where(s => s.BestByDate <= today.AddDays(2)
                && s.UnitsOnHand > 0
                && s.Status == PackagedStockStatus.Available
                && !db.SystemAlerts.IgnoreQueryFilters().Any(a => a.OrganizationId == s.OrganizationId
                    && a.EntityId == s.Id
                    && a.AlertType == (s.BestByDate < today ? "stock_expired" : "stock_expiry")))
            .OrderBy(s => s.BestByDate)
            .Take(BatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var s in expiringStock)
        {
            var isExpired = s.BestByDate < today;
            alerts.Add(NewAlert(
                s.OrganizationId,
                s.FacilityId,
                isExpired ? "stock_expired" : "stock_expiry",
                isExpired ? "critical" : "warning",
                $"Cold Storage Alert: Lot {s.PackageLotNumber}",
                $"{s.UnitsOnHand} units in Lot {s.PackageLotNumber} {(isExpired ? "expired" : "expire")} on {s.BestByDate:yyyy-MM-dd}.",
                "packaged_stock",
                s.Id,
                now));
        }

        if (alerts.Count > 0)
        {
            db.SystemAlerts.AddRange(alerts);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        foreach (var alert in alerts)
        {
            realtime.Publish(alert.OrganizationId, AlertCreatedEvent.EventType, AlertCreatedEvent.Create(
                alert.Id,
                alert.FacilityId,
                alert.AlertType,
                alert.Severity,
                alert.Title,
                alert.Message,
                alert.EntityType,
                alert.EntityId,
                alert.CreatedAt));
        }

        logger.LogInformation(
            "Worker operational pass complete. Upcoming orders: {OrderCount}, Overdue batches: {BatchCount}, Expiring lots: {StockCount}, New alerts: {AlertCount}.",
            upcomingOrders.Count,
            overdueBatches.Count,
            expiringStock.Count,
            alerts.Count);
    }

    private static SystemAlertRecord NewAlert(
        Guid organizationId,
        Guid? facilityId,
        string alertType,
        string severity,
        string title,
        string message,
        string entityType,
        Guid entityId,
        DateTimeOffset now) => new()
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            FacilityId = facilityId,
            AlertType = alertType,
            Severity = severity,
            Title = title,
            Message = message,
            EntityType = entityType,
            EntityId = entityId,
            IsRead = false,
            IsDismissed = false,
            CreatedAt = now,
            UpdatedAt = now,
        };
}
