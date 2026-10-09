using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Infrastructure.Operations;

/// <summary>
/// Finds overdue harvests, orders near their delivery date and lots near their
/// best-by date, and stages one alert per entity and type. An alert is never
/// re-raised once it exists, dismissed or not, so dismissing sticks.
/// Callers run it inside a transaction holding <see cref="LockKey"/> so the
/// background pass and an on-demand scan never raise the same alert twice.
/// </summary>
public static class OperationalAlertScanner
{
    /// <summary>Arbitrary constant shared by every caller for the transaction-scoped advisory lock.</summary>
    public const long LockKey = 7_302_914_551_208_113;

    public const string HarvestOverdue = "harvest_overdue";
    public const string OrderCutoff = "order_cutoff";
    public const string StockExpiry = "stock_expiry";

    private const int MaxCandidatesPerCheck = 500;

    public static async Task<bool> TryLockAsync(MicroFarmDbContext db, CancellationToken cancellationToken) =>
        await db.Database
            .SqlQuery<bool>($"select pg_try_advisory_xact_lock({LockKey}) as \"Value\"")
            .SingleAsync(cancellationToken)
            .ConfigureAwait(false);

    public static async Task LockAsync(MicroFarmDbContext db, CancellationToken cancellationToken) =>
        await db.Database
            .ExecuteSqlAsync($"select pg_advisory_xact_lock({LockKey})", cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Stages new alerts on <paramref name="db"/> without saving. Pass an
    /// organization to scan one farm; null scans every farm (query filters off).
    /// </summary>
    public static async Task<IReadOnlyList<SystemAlertRecord>> ScanAsync(
        MicroFarmDbContext db,
        Guid? organizationId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Candidates use a window wide enough for any time zone and are then
        // trimmed per farm against its own local date.
        var widestToday = DateOnly.FromDateTime(now.UtcDateTime).AddDays(1);
        var harvestCutoff = now.AddHours(-6);

        var batches = db.Batches.IgnoreQueryFilters().AsNoTracking();
        var orders = db.SalesOrders.IgnoreQueryFilters().AsNoTracking();
        var stock = db.PackagedStock.IgnoreQueryFilters().AsNoTracking();
        if (organizationId is { } org)
        {
            batches = batches.Where(b => b.OrganizationId == org);
            orders = orders.Where(o => o.OrganizationId == org);
            stock = stock.Where(s => s.OrganizationId == org);
        }

        var overdueBatches = await batches
            .Where(b => (b.Status == BatchStatus.Growing || b.Status == BatchStatus.Harvesting)
                && b.PlannedHarvestAt < harvestCutoff
                && !db.SystemAlerts.Any(a => a.OrganizationId == b.OrganizationId && a.EntityId == b.Id && a.AlertType == HarvestOverdue))
            .OrderBy(b => b.PlannedHarvestAt)
            .Take(MaxCandidatesPerCheck)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var upcomingOrders = await orders
            .Where(o => o.TargetDeliveryDate <= widestToday.AddDays(1)
                && o.Status != SalesOrderStatus.Draft
                && o.Status != SalesOrderStatus.Delivered
                && o.Status != SalesOrderStatus.Cancelled
                && o.FulfillmentStatus != OrderFulfillmentStatus.Fulfilled
                && !db.SystemAlerts.Any(a => a.OrganizationId == o.OrganizationId && a.EntityId == o.Id && a.AlertType == OrderCutoff))
            .OrderBy(o => o.TargetDeliveryDate)
            .Take(MaxCandidatesPerCheck)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var expiringStock = await stock
            .Where(s => s.BestByDate <= widestToday.AddDays(2)
                && s.UnitsOnHand > 0
                && (s.Status == PackagedStockStatus.Available || s.Status == PackagedStockStatus.Allocated)
                && !db.SystemAlerts.Any(a => a.OrganizationId == s.OrganizationId && a.EntityId == s.Id && a.AlertType == StockExpiry))
            .OrderBy(s => s.BestByDate)
            .Take(MaxCandidatesPerCheck)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var organizationIds = overdueBatches.Select(b => b.OrganizationId)
            .Concat(upcomingOrders.Select(o => o.OrganizationId))
            .Concat(expiringStock.Select(s => s.OrganizationId))
            .Distinct()
            .ToList();

        if (organizationIds.Count == 0)
        {
            return [];
        }

        var timeZones = await db.Organizations
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(o => organizationIds.Contains(o.Id))
            .Select(o => new { o.Id, o.Timezone })
            .ToDictionaryAsync(o => o.Id, o => (string?)o.Timezone, cancellationToken)
            .ConfigureAwait(false);

        string? ZoneOf(Guid farmId) => timeZones.GetValueOrDefault(farmId);
        DateOnly TodayFor(Guid farmId) => FarmClock.TodayInZone(ZoneOf(farmId), now);

        var alerts = new List<SystemAlertRecord>();

        foreach (var b in overdueBatches)
        {
            var plannedLocal = FarmClock.LocalTimeInZone(b.PlannedHarvestAt, ZoneOf(b.OrganizationId));
            alerts.Add(NewAlert(
                b.OrganizationId,
                b.FacilityId,
                HarvestOverdue,
                "critical",
                $"Harvest Overdue: {b.BatchNumber}",
                $"Batch {b.BatchNumber} was scheduled for harvest at {plannedLocal:yyyy-MM-dd HH:mm}. Quality and yield may deteriorate if not cut immediately.",
                "batch",
                b.Id,
                now));
        }

        foreach (var o in upcomingOrders.Where(o => o.TargetDeliveryDate <= TodayFor(o.OrganizationId).AddDays(1)))
        {
            alerts.Add(NewAlert(
                o.OrganizationId,
                o.FacilityId,
                OrderCutoff,
                "warning",
                $"Approaching Delivery Cutoff: {o.OrderNumber.ToUpperInvariant()}",
                $"Sales order {o.OrderNumber.ToUpperInvariant()} is scheduled for delivery on {o.TargetDeliveryDate:yyyy-MM-dd}. Verify harvest allocations and packaging status.",
                "order",
                o.Id,
                now));
        }

        foreach (var s in expiringStock)
        {
            var today = TodayFor(s.OrganizationId);
            if (s.BestByDate > today.AddDays(2))
            {
                continue;
            }

            var isExpired = s.BestByDate < today;
            alerts.Add(NewAlert(
                s.OrganizationId,
                s.FacilityId,
                StockExpiry,
                isExpired ? "critical" : "warning",
                $"Cold Storage Alert: Lot {s.PackageLotNumber}",
                $"{s.UnitsOnHand} units in Lot {s.PackageLotNumber} {(isExpired ? "expired" : "expire")} on {s.BestByDate:yyyy-MM-dd}.",
                "packaged_stock",
                s.Id,
                now));
        }

        db.SystemAlerts.AddRange(alerts);
        return alerts;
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
