using System.Globalization;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Infrastructure.Operations;

/// <summary>
/// Finds overdue harvests, orders near their delivery date and lots near their
/// best-by date, and stages one alert per entity and type. An alert is never
/// re-raised once it exists, dismissed or not, so dismissing sticks. For brands that
/// count their stock it also finds sizes running low, orders short of items and
/// deliveries near their expiry; low and short ones are forgotten once they're put
/// right, so the next time counts as new.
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
    public const string LowStock = "low_stock";
    public const string OrderShort = "order_short";
    public const string StockExpired = "stock_expired";

    /// <summary>What a combined stock alert is about: the whole Stock page.</summary>
    public const string StockListEntity = "stock_list";

    /// <summary>More new ones of a kind than this in one brand become a single alert.</summary>
    private const int MaxSingleStockAlerts = 3;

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
                && !db.Products.IgnoreQueryFilters().Any(p => p.Id == s.ProductId && p.CountsStock)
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

        var stockAlerts = await ScanCountedStockAsync(db, organizationId, now, cancellationToken).ConfigureAwait(false);
        if (organizationIds.Count == 0)
        {
            db.SystemAlerts.AddRange(stockAlerts);
            return stockAlerts.Where(a => !a.IsDismissed).ToList();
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
        db.SystemAlerts.AddRange(stockAlerts);
        return [.. alerts, .. stockAlerts.Where(a => !a.IsDismissed)];
    }

    private sealed class StockFinding
    {
        public Guid OrganizationId { get; set; }
        public string AlertType { get; set; } = string.Empty;
        public Guid EntityId { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Units { get; set; }
        public DateOnly? Day { get; set; }
        public bool IsPaid { get; set; }
        public int? DaysLeft { get; set; }
        public string? LooseUnit { get; set; }
    }

    /// <summary>
    /// Counted sizes that need someone. Each finding leaves its own row, so it's raised once. When a brand
    /// has many new ones at the same time, as after its first count, those rows stay hidden and one alert
    /// speaks for them.
    /// </summary>
    private static async Task<List<SystemAlertRecord>> ScanCountedStockAsync(
        MicroFarmDbContext db, Guid? organizationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var findings = await db.Database.SqlQuery<StockFinding>($"""
            with brands as materialized (
                select o.id, o.low_stock_at, o.low_stock_days, private.brand_today(o.id) as today
                from public.organizations o
                where ({organizationId}::uuid is null or o.id = {organizationId}::uuid)
                  and exists (select 1 from public.products p where p.organization_id = o.id and p.counts_stock)
                  and 'farm' not in (select private.organization_module_codes(o.id))
            ),
            sales as materialized (select s.* from brands b cross join lateral private.stock_sales(b.id) s),
            low as (
                select b.id as organization_id, 'low_stock' as alert_type, p.id as entity_id, p.name::text as name,
                       n.to_sell as units, null::date as day, false as is_paid,
                       case when pace.lasts <= b.low_stock_days then pace.lasts end as days_left, p.loose_unit
                from brands b
                cross join lateral private.stock_numbers(b.id) n
                join public.products p on p.id = n.product_id
                left join sales s on s.product_id = n.product_id
                cross join lateral (select private.stock_days_left(n.to_sell, s.units_sold, s.sold_over) as lasts) pace
                -- The brand's number is in packs, so a loose size warns by its days, its own number, or when it's all gone.
                where p.is_active and private.stock_runs_low(
                    n.to_sell, p.low_stock_at, case when p.loose_unit is null then b.low_stock_at else least(b.low_stock_at, 1) end,
                    b.low_stock_days, pace.lasts)
            ),
            short as (
                select b.id, 'order_short', o.id, o.order_number::text, sum(l.quantity_ordered - l.quantity_allocated)::int,
                       null::date, o.payment_status = 'paid', null::integer, null::text
                from brands b
                join public.sales_orders o on o.organization_id = b.id and o.status in ('confirmed', 'in_preparation', 'packed')
                join public.sales_order_lines l on l.sales_order_id = o.id and l.organization_id = b.id
                    and l.quantity_allocated < l.quantity_ordered
                join public.products p on p.id = l.product_id and p.counts_stock
                group by b.id, o.id, o.order_number, o.payment_status
            ),
            expiring as (
                select b.id, case when k.best_by_date < b.today then 'stock_expired' else 'stock_expiry' end, k.id, p.name::text,
                       k.units_on_hand, k.best_by_date, false, null::integer, p.loose_unit
                from brands b
                join public.packaged_stock k on k.organization_id = b.id and k.units_on_hand > 0 and k.best_by_date <= b.today + 45
                join public.products p on p.id = k.product_id and p.counts_stock
            ),
            found as (select * from low union all select * from short union all select * from expiring),
            put_right as (
                delete from public.system_alerts a
                using brands b
                where a.organization_id = b.id and a.alert_type in ('low_stock', 'order_short') and a.entity_type <> 'stock_list'
                  and not exists (
                      select 1 from found f
                      where f.organization_id = a.organization_id and f.alert_type = a.alert_type and f.entity_id = a.entity_id)
                returning a.id
            )
            select f.organization_id as "OrganizationId", f.alert_type as "AlertType", f.entity_id as "EntityId", f.name as "Name",
                   f.units as "Units", f.day as "Day", f.is_paid as "IsPaid", f.days_left as "DaysLeft",
                   f.loose_unit as "LooseUnit"
            from found f
            where not exists (
                select 1 from public.system_alerts a
                where a.organization_id = f.organization_id and a.entity_id = f.entity_id and a.alert_type = f.alert_type)
            order by f.organization_id, f.alert_type, f.units, f.name
            limit 5000
            """).ToListAsync(cancellationToken).ConfigureAwait(false);

        var alerts = new List<SystemAlertRecord>();
        foreach (var kind in findings.GroupBy(f => (f.OrganizationId, f.AlertType)))
        {
            var many = kind.Count() > MaxSingleStockAlerts;
            foreach (var finding in kind)
            {
                var alert = StockAlert(finding, now);
                alert.IsRead = many;
                alert.IsDismissed = many;
                alerts.Add(alert);
            }

            if (many)
            {
                var (severity, title, message) = CombinedStockAlert(kind.Key.AlertType, kind.Count());
                alerts.Add(NewAlert(
                    kind.Key.OrganizationId, null, kind.Key.AlertType, severity, title, message, StockListEntity, Guid.NewGuid(), now));
            }
        }

        return alerts;
    }

    private static SystemAlertRecord StockAlert(StockFinding finding, DateTimeOffset now)
    {
        var name = finding.Name.Trim();
        var amount = Amount(finding.Units, finding.LooseUnit);
        var (severity, title, message, entity) = finding.AlertType switch
        {
            LowStock when finding.Units <= 0 => ("critical", "Sold out", $"{name} is sold out", "product"),
            LowStock when finding.DaysLeft is { } days => (
                "warning",
                "Running low",
                $"{name} has {amount} left to sell, {(days < 1 ? "less than a day" : days == 1 ? "about 1 day" : $"about {days} days")}",
                "product"),
            LowStock => ("warning", "Running low", $"{name} has {amount} left to sell", "product"),
            OrderShort => (
                "critical",
                finding.IsPaid ? $"Paid, {finding.Units} short" : $"Order is {finding.Units} short",
                $"Order {name.ToUpperInvariant()} needs {finding.Units} more. Add stock to finish it",
                "order"),
            StockExpired => ("critical", "Expired", $"{name}: {amount} expired on {finding.Day:d MMM}. Take {(finding.LooseUnit is null ? "them" : "it")} out", "stock_size"),
            _ => ("warning", "Expiring soon", $"{name}: {amount} {(finding.LooseUnit is null ? "expire" : "expires")} on {finding.Day:d MMM}", "stock_size"),
        };
        return NewAlert(finding.OrganizationId, null, finding.AlertType, severity, title, message, entity, finding.EntityId, now);
    }

    /// <summary>12 packs as 12, and 12,500 g of something loose as 12.5 kg.</summary>
    internal static string Amount(int units, string? looseUnit)
    {
        if (looseUnit is null)
        {
            return units.ToString(CultureInfo.InvariantCulture);
        }

        return Math.Abs(units) < 1000
            ? string.Create(CultureInfo.InvariantCulture, $"{units} {looseUnit}")
            : string.Create(CultureInfo.InvariantCulture, $"{units / 1000m:#,0.###} {(looseUnit == "g" ? "kg" : Math.Abs(units) == 1000 ? "litre" : "litres")}");
    }

    private static (string Severity, string Title, string Message) CombinedStockAlert(string alertType, int count) => alertType switch
    {
        LowStock => ("warning", "Running low", $"{count} sizes are low or sold out"),
        OrderShort => ("critical", "Orders are short", $"{count} orders wait for stock"),
        StockExpired => ("critical", "Expired", $"{count} deliveries have expired. Take them out"),
        _ => ("warning", "Expiring soon", $"{count} deliveries expire in the next 45 days"),
    };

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
