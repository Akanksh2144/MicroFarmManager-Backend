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

        // A brand that switched farming off can't open the batch an overdue harvest is about.
        var farmingBrands = db.Database.SqlQuery<Guid>($"""
            select o.id as "Value"
            from public.organizations o
            where 'farm' in (select private.organization_module_codes(o.id))
            """);
        batches = batches.Where(b => farmingBrands.Contains(b.OrganizationId));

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
                && !o.SubscriptionDeliveryHidden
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

        var deliveryOrders = upcomingOrders
            .Where(o => o.TargetDeliveryDate <= TodayFor(o.OrganizationId).AddDays(1))
            .ToList();

        var customerIds = deliveryOrders.Select(o => o.CustomerId).Distinct().ToList();
        var customerNames = customerIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Customers
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(c => customerIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Name })
                .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken)
                .ConfigureAwait(false);

        var orderIds = deliveryOrders.Select(o => o.Id).ToList();
        var orderProducts = orderIds.Count == 0
            ? new Dictionary<Guid, List<string>>()
            : (await db.SalesOrderLines
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(l => orderIds.Contains(l.SalesOrderId) && l.LineKind == SalesOrderLineKinds.Product)
                .OrderBy(l => l.LineNumber)
                .Select(l => new { l.SalesOrderId, l.ProductName })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))
            .GroupBy(l => l.SalesOrderId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => x.ProductName).Where(n => !string.IsNullOrWhiteSpace(n)).ToList());

        var productIds = expiringStock.Select(s => s.ProductId).Distinct().ToList();
        var productNames = productIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Products
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(p => productIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Name })
                .ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken)
                .ConfigureAwait(false);

        var alerts = new List<SystemAlertRecord>();

        foreach (var b in overdueBatches)
        {
            var plannedLocal = FarmClock.LocalTimeInZone(b.PlannedHarvestAt, ZoneOf(b.OrganizationId));
            var trays = b.TrayCountStarted ?? b.TrayCountPlanned;
            var crop = string.IsNullOrWhiteSpace(b.CropName) ? "Batch" : b.CropName.Trim();
            alerts.Add(NewAlert(
                b.OrganizationId,
                b.FacilityId,
                HarvestOverdue,
                "critical",
                "Harvest overdue",
                $"{crop}, {trays} trays due {plannedLocal:d MMM} at {plannedLocal:HH:mm}",
                "batch",
                b.Id,
                now));
        }

        foreach (var o in deliveryOrders)
        {
            var who = !string.IsNullOrWhiteSpace(o.DeliveryRecipientName)
                ? o.DeliveryRecipientName.Trim()
                : customerNames.GetValueOrDefault(o.CustomerId)?.Trim();
            if (string.IsNullOrWhiteSpace(who)) who = "Customer";
            var what = SummarizeProducts(orderProducts.GetValueOrDefault(o.Id));
            alerts.Add(NewAlert(
                o.OrganizationId,
                o.FacilityId,
                OrderCutoff,
                "warning",
                "Delivery due soon",
                $"{what} for {who} on {o.TargetDeliveryDate:d MMM}",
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
            var product = productNames.GetValueOrDefault(s.ProductId)?.Trim();
            if (string.IsNullOrWhiteSpace(product)) product = "Stock";
            alerts.Add(NewAlert(
                s.OrganizationId,
                s.FacilityId,
                StockExpiry,
                isExpired ? "critical" : "warning",
                isExpired ? "Stock expired" : "Stock expiring",
                $"{product}, {s.UnitsOnHand} packs best by {s.BestByDate:d MMM}",
                "packaged_stock",
                s.Id,
                now));
        }

        db.SystemAlerts.AddRange(alerts);
        return alerts;
    }

    private static string SummarizeProducts(List<string>? names)
    {
        if (names is null || names.Count == 0) return "order";
        var distinct = names
            .Select(n => n.Trim())
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinct.Count == 0) return "order";
        if (distinct.Count == 1) return distinct[0];
        return $"{distinct[0]} +{distinct.Count - 1}";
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
