using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Decision-oriented series and comparisons for the Analytics page. Period
/// document tables stay on /api/v1/reports.
/// </summary>
public static class AnalyticsEndpoints
{
    public static IEndpointRouteBuilder MapAnalyticsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/analytics").RequireAuthorization().RequireActiveMember();

        group.MapGet("/production", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            Guid? facilityId,
            [FromQuery(Name = "from")] DateOnly? fromDate,
            [FromQuery(Name = "to")] DateOnly? toDate,
            CancellationToken cancellationToken) =>
        {
            var (filter, error) = await ResolveAsync(http, db, facilityId, fromDate, toDate, cancellationToken).ConfigureAwait(false);
            if (filter is null) return error!;

            var orgId = tenant.FarmId.Value;
            var allowed = filter.Allowed;
            var start = filter.Start;
            var end = filter.EndExclusive;
            var zone = filter.TimeZone;

            var weeklyYield = await db.Database.SqlQuery<WeekValue>($"""
                select to_char(date_trunc('week', (h.harvested_at at time zone coalesce({zone}, 'UTC'))), 'YYYY-MM-DD') as "WeekStart",
                       case when sum(h.trays_harvested) > 0
                            then round(sum(coalesce(h.net_yield_grams, h.gross_yield_grams - h.cull_waste_grams)) / sum(h.trays_harvested), 1)
                            else null end as "Value"
                from public.harvest_logs h
                join public.batches b on b.id = h.batch_id and b.organization_id = h.organization_id
                where h.organization_id = {orgId}
                  and ({allowed}::uuid[] is null or h.facility_id = any({allowed}::uuid[]))
                  and h.harvested_at >= {start} and h.harvested_at < {end}
                group by 1
                order by 1
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var weeklyLossRate = await db.Database.SqlQuery<WeekValue>($"""
                with closed as (
                    select date_trunc('week', coalesce(b.completed_at, b.updated_at) at time zone coalesce({zone}, 'UTC')) as week,
                           count(*) filter (where b.status = 'terminated')::int as lost,
                           count(*)::int as closed
                    from public.batches b
                    where b.organization_id = {orgId}
                      and b.status in ('completed', 'terminated')
                      and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                      and coalesce(b.completed_at, b.updated_at) >= {start}
                      and coalesce(b.completed_at, b.updated_at) < {end}
                    group by 1
                )
                select to_char(week, 'YYYY-MM-DD') as "WeekStart",
                       case when closed > 0 then round(lost * 100.0 / closed, 1) else null end as "Value"
                from closed
                order by 1
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var seedLots = await db.Database.SqlQuery<SeedLotYieldRow>($"""
                select sl.id as "SeedLotId",
                       sl.lot_number as "LotNumber",
                       coalesce(s.name, 'Unknown supplier') as "SupplierName",
                       c.name as "CropName",
                       sum(h.trays_harvested)::int as "Trays",
                       case when sum(h.trays_harvested) > 0
                            then round(sum(coalesce(h.net_yield_grams, h.gross_yield_grams - h.cull_waste_grams)) / sum(h.trays_harvested), 1)
                            else null end as "AvgYieldGrams"
                from public.harvest_logs h
                join public.batches b on b.id = h.batch_id and b.organization_id = h.organization_id
                join public.batch_material_consumptions mc
                  on mc.batch_id = b.id and mc.organization_id = b.organization_id and mc.seed_lot_id is not null
                join public.seed_lots sl on sl.id = mc.seed_lot_id and sl.organization_id = mc.organization_id
                left join public.suppliers s on s.id = sl.supplier_id and s.organization_id = sl.organization_id
                join public.crops c on c.id = b.crop_id and c.organization_id = b.organization_id
                where h.organization_id = {orgId}
                  and ({allowed}::uuid[] is null or h.facility_id = any({allowed}::uuid[]))
                  and h.harvested_at >= {start} and h.harvested_at < {end}
                group by sl.id, sl.lot_number, s.name, c.name
                having sum(h.trays_harvested) > 0
                order by "AvgYieldGrams" desc nulls last
                limit 20
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var lossByCause = await db.Database.SqlQuery<NamedValue>($"""
                select coalesce(nullif(trim(b.termination_reason), ''), 'Reason not recorded') as "Name",
                       count(*)::int as "Value"
                from public.batches b
                where b.organization_id = {orgId}
                  and b.status = 'terminated'
                  and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                  and coalesce(b.completed_at, b.updated_at) >= {start}
                  and coalesce(b.completed_at, b.updated_at) < {end}
                group by 1
                order by 2 desc
                limit 12
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var lossByFacility = await db.Database.SqlQuery<NamedValue>($"""
                select coalesce(f.name, 'Unknown') as "Name",
                       count(*)::int as "Value"
                from public.batches b
                left join public.facilities f on f.id = b.facility_id and f.organization_id = b.organization_id
                where b.organization_id = {orgId}
                  and b.status = 'terminated'
                  and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                  and coalesce(b.completed_at, b.updated_at) >= {start}
                  and coalesce(b.completed_at, b.updated_at) < {end}
                group by 1
                order by 2 desc
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var cycleAccuracy = await db.Database.SqlQuery<CycleRow>($"""
                select c.name as "CropName",
                       round(avg((coalesce(b.germination_days, 0) + coalesce(b.light_days, 0)))::numeric, 1) as "PlannedDays",
                       round(avg(extract(epoch from (b.actual_harvest_at - b.actual_sow_at)) / 86400.0)::numeric, 1) as "ActualDays",
                       count(*)::int as "Batches"
                from public.batches b
                join public.crops c on c.id = b.crop_id and c.organization_id = b.organization_id
                where b.organization_id = {orgId}
                  and b.actual_harvest_at is not null and b.actual_sow_at is not null
                  and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                  and b.actual_harvest_at >= {start} and b.actual_harvest_at < {end}
                group by c.name
                having count(*) > 0
                order by c.name
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var capacityNow = await db.Database.SqlQuery<CapacityNow>($"""
                select coalesce((
                           select sum(s.tray_capacity)::int
                           from public.shelves s
                           join public.facilities f on f.id = s.facility_id
                           where f.organization_id = {orgId} and s.is_active
                             and ({allowed}::uuid[] is null or s.facility_id = any({allowed}::uuid[]))
                       ), 0) as "Slots",
                       coalesce((
                           select sum(coalesce(b.tray_count_started, b.tray_count_planned))::int
                           from public.batches b
                           where b.organization_id = {orgId}
                             and b.status in ('germinating', 'growing', 'harvesting')
                             and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                       ), 0) as "Occupied"
                """).SingleAsync(cancellationToken).ConfigureAwait(false);

            var harvestSchedule = await db.Database.SqlQuery<WeekSlots>($"""
                select to_char(date_trunc('week', (b.planned_harvest_at at time zone coalesce({zone}, 'UTC'))), 'YYYY-MM-DD') as "WeekStart",
                       coalesce(sum(coalesce(b.tray_count_started, b.tray_count_planned, 0)), 0)::int as "Slots"
                from public.batches b
                where b.organization_id = {orgId}
                  and b.status in ('planned', 'soaking', 'germinating', 'growing', 'harvesting')
                  and b.planned_harvest_at is not null
                  and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                  and b.planned_harvest_at >= {start}
                  and b.planned_harvest_at < {start} + interval '56 days'
                group by 1
                order by 1
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var fill = await db.Database.SqlQuery<FillRow>($"""
                select coalesce(sum(l.quantity_ordered), 0)::int as "Ordered",
                       coalesce(sum(l.quantity_fulfilled), 0)::int as "Fulfilled",
                       p.name as "ProductName",
                       greatest(sum(l.quantity_ordered) - sum(l.quantity_fulfilled), 0)::int as "Short"
                from public.sales_order_lines l
                join public.sales_orders o on o.id = l.sales_order_id and o.organization_id = l.organization_id
                left join public.products p on p.id = l.product_id and p.organization_id = l.organization_id
                where l.organization_id = {orgId}
                  and l.line_kind = 'product' and l.unit is null
                  and o.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery', 'delivered')
                  and ({allowed}::uuid[] is null or o.facility_id = any({allowed}::uuid[]))
                  and o.order_date >= {filter.From} and o.order_date <= {filter.To}
                group by p.name
                having sum(l.quantity_ordered) > sum(l.quantity_fulfilled)
                order by "Short" desc
                limit 15
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var fillTotals = await db.Database.SqlQuery<FillTotals>($"""
                select coalesce(sum(l.quantity_ordered), 0)::int as "Ordered",
                       coalesce(sum(l.quantity_fulfilled), 0)::int as "Fulfilled"
                from public.sales_order_lines l
                join public.sales_orders o on o.id = l.sales_order_id and o.organization_id = l.organization_id
                where l.organization_id = {orgId}
                  and l.line_kind = 'product' and l.unit is null
                  and o.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery', 'delivered')
                  and ({allowed}::uuid[] is null or o.facility_id = any({allowed}::uuid[]))
                  and o.order_date >= {filter.From} and o.order_date <= {filter.To}
                """).SingleAsync(cancellationToken).ConfigureAwait(false);

            var harvestToPack = await db.Database.SqlQuery<NamedValue>($"""
                select case
                         when ps.pack_date = (h.harvested_at at time zone coalesce({zone}, 'UTC'))::date then 'Same day'
                         when ps.pack_date = (h.harvested_at at time zone coalesce({zone}, 'UTC'))::date + 1 then 'Next day'
                         else 'Later'
                       end as "Name",
                       count(*)::int as "Value"
                from public.packaged_stock ps
                join public.harvest_logs h on h.id = ps.primary_harvest_log_id and h.organization_id = ps.organization_id
                where ps.organization_id = {orgId}
                  and ({allowed}::uuid[] is null or ps.facility_id = any({allowed}::uuid[]))
                  and h.harvested_at >= {start} and h.harvested_at < {end}
                group by 1
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var waitingPack = await db.Database.SqlQuery<ScalarInt>($"""
                select count(*)::int as "Value"
                from public.harvest_logs h
                where h.organization_id = {orgId}
                  and ({allowed}::uuid[] is null or h.facility_id = any({allowed}::uuid[]))
                  and h.harvested_at >= {start} and h.harvested_at < {end}
                  and not exists (
                    select 1 from public.packaged_stock ps
                    where ps.organization_id = h.organization_id and ps.primary_harvest_log_id = h.id
                  )
                """).SingleAsync(cancellationToken).ConfigureAwait(false);

            var today = FarmCalendar.Today(zone);
            var forecast = new List<object>();
            for (var i = 0; i < 8; i++)
            {
                var weekStart = today.AddDays(-(int)today.DayOfWeek + 1 + i * 7);
                if (weekStart < today.AddDays(-(int)today.DayOfWeek + 1)) weekStart = today.AddDays(-(int)today.DayOfWeek + 1 + i * 7);
                var key = weekStart.ToString("yyyy-MM-dd");
                var freeing = harvestSchedule.FirstOrDefault(w => w.WeekStart == key)?.Slots ?? 0;
                var occupied = Math.Max(0, capacityNow.Occupied - (i == 0 ? 0 : freeing / 2));
                if (i == 0) occupied = capacityNow.Occupied;
                var free = Math.Max(0, capacityNow.Slots - occupied);
                forecast.Add(new
                {
                    id = key,
                    label = weekStart.ToString("dd MMM"),
                    used = occupied,
                    free,
                    isFuture = weekStart > today,
                    isToday = i == 0,
                });
            }

            decimal? fillRate = fillTotals.Ordered > 0
                ? Math.Round(fillTotals.Fulfilled * 100m / fillTotals.Ordered, 1)
                : null;

            return Results.Ok(new
            {
                weeklyYield = weeklyYield.Select(w => new { label = WeekLabel(w.WeekStart), value = w.Value, weekStart = w.WeekStart }),
                weeklyLossRate = weeklyLossRate.Select(w => new { label = WeekLabel(w.WeekStart), value = w.Value, weekStart = w.WeekStart }),
                seedLots = seedLots.Select(s => new
                {
                    id = s.SeedLotId,
                    label = $"{s.CropName} · {s.LotNumber}",
                    supplier = s.SupplierName,
                    trays = s.Trays,
                    value = s.AvgYieldGrams,
                }),
                lossByCause = lossByCause.Select(r => new { id = r.Name, label = r.Name, value = r.Value }),
                lossByFacility = lossByFacility.Select(r => new { id = r.Name, label = r.Name, value = r.Value }),
                cycleAccuracy = cycleAccuracy.Select(r => new
                {
                    id = r.CropName,
                    label = r.CropName,
                    a = r.PlannedDays ?? 0,
                    b = r.ActualDays ?? 0,
                    warn = r.ActualDays is { } actual && r.PlannedDays is { } planned && Math.Abs(actual - planned) > 2,
                    batches = r.Batches,
                }),
                capacityForecast = forecast,
                fillRatePercent = fillRate,
                shortPicks = fill.Select(f => new { id = f.ProductName ?? "Product", label = f.ProductName ?? "Product", value = f.Short }),
                harvestToPack = harvestToPack.Select(r => new { id = r.Name, label = r.Name, value = r.Value }),
                waitingToPack = waitingPack.Value,
            });
        })
        .WithName("GetProductionAnalytics")
        .RequireModule(Modules.Farm)
        .RequirePermission("analytics:production_view", "analytics:view");

        group.MapGet("/financial", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            Guid? facilityId,
            [FromQuery(Name = "from")] DateOnly? fromDate,
            [FromQuery(Name = "to")] DateOnly? toDate,
            CancellationToken cancellationToken) =>
        {
            var (filter, error) = await ResolveAsync(http, db, facilityId, fromDate, toDate, cancellationToken).ConfigureAwait(false);
            if (filter is null) return error!;

            var orgId = tenant.FarmId.Value;
            var allowed = filter.Allowed;
            var start = filter.Start;
            var end = filter.EndExclusive;
            var zone = filter.TimeZone;
            var weeks = Math.Max(1m, (decimal)(filter.To.DayNumber - filter.From.DayNumber + 1) / 7m);

            var slots = await db.Database.SqlQuery<ScalarInt>($"""
                select coalesce(sum(s.tray_capacity), 0)::int as "Value"
                from public.shelves s
                join public.facilities f on f.id = s.facility_id
                where f.organization_id = {orgId} and s.is_active
                  and ({allowed}::uuid[] is null or s.facility_id = any({allowed}::uuid[]))
                """).SingleAsync(cancellationToken).ConfigureAwait(false);

            var weeklyRevenue = await db.Database.SqlQuery<WeekMoney>($"""
                select to_char(date_trunc('week', o.order_date::timestamp), 'YYYY-MM-DD') as "WeekStart",
                       round(sum(o.total_amount - o.reduced_amount), 2) as "Value",
                       o.currency as "Currency"
                from public.sales_orders o
                where o.organization_id = {orgId}
                  and o.status = 'delivered'
                  and ({allowed}::uuid[] is null or o.facility_id = any({allowed}::uuid[]))
                  and o.order_date >= {filter.From} and o.order_date <= {filter.To}
                group by 1, o.currency
                order by 1
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var currency = await db.Organizations.AsNoTracking()
                .Select(o => o.Currency)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false) ?? "USD";
            var revenueSeries = weeklyRevenue.Where(w => w.Currency == currency).ToList();
            var deliveredSales = revenueSeries.Sum(w => w.Value ?? 0);
            decimal? revenuePerSlotWeek = slots.Value > 0
                ? Math.Round(deliveredSales / slots.Value / weeks, 2)
                : null;

            var trayDay = await db.Database.SqlQuery<TrayDayRow>($"""
                with harvest as (
                    select b.crop_id,
                           sum(h.trays_harvested)::int as trays,
                           sum(coalesce(h.net_yield_grams, h.gross_yield_grams - h.cull_waste_grams)) as grams,
                           avg(extract(epoch from (b.actual_harvest_at - b.actual_sow_at)) / 86400.0) as cycle_days
                    from public.harvest_logs h
                    join public.batches b on b.id = h.batch_id and b.organization_id = h.organization_id
                    where h.organization_id = {orgId}
                      and b.actual_sow_at is not null and b.actual_harvest_at is not null and b.crop_id is not null
                      and ({allowed}::uuid[] is null or h.facility_id = any({allowed}::uuid[]))
                      and h.harvested_at >= {start} and h.harvested_at < {end}
                    group by b.crop_id
                ), price as (
                    select p.crop_id,
                           avg(case when p.target_net_weight_grams > 0 then p.unit_price / p.target_net_weight_grams else null end) as price_per_gram
                    from public.products p
                    where p.organization_id = {orgId} and p.is_active and p.crop_id is not null
                    group by p.crop_id
                ), cost as (
                    select b.crop_id, sum(mc.total_cost) as material_cost
                    from public.batch_material_consumptions mc
                    join public.batches b on b.id = mc.batch_id and b.organization_id = mc.organization_id
                    where mc.organization_id = {orgId}
                      and b.actual_harvest_at >= {start} and b.actual_harvest_at < {end}
                      and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                    group by b.crop_id
                )
                select c.name as "CropName",
                       harvest.trays as "Trays",
                       round(harvest.cycle_days::numeric, 1) as "CycleDays",
                       round(
                         (coalesce(harvest.grams * price.price_per_gram, 0) - coalesce(cost.material_cost, 0))
                         / nullif(harvest.trays * nullif(harvest.cycle_days, 0), 0), 2) as "ProfitPerTrayDay"
                from harvest
                join public.crops c on c.id = harvest.crop_id
                left join price on price.crop_id = harvest.crop_id
                left join cost on cost.crop_id = harvest.crop_id
                where harvest.trays > 0 and harvest.cycle_days > 0
                order by "ProfitPerTrayDay" desc nulls last
                limit 20
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var demand = await db.Database.SqlQuery<DemandRow>($"""
                with planned as (
                    select (b.planned_harvest_at at time zone coalesce({zone}, 'UTC'))::date as day,
                           sum(coalesce(b.expected_yield_per_tray_grams, 0) * coalesce(b.tray_count_started, b.tray_count_planned, 0)) as grams
                    from public.batches b
                    where b.organization_id = {orgId}
                      and b.status in ('planned', 'soaking', 'germinating', 'growing', 'harvesting')
                      and b.planned_harvest_at is not null
                      and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                      and (b.planned_harvest_at at time zone coalesce({zone}, 'UTC'))::date
                          between {FarmCalendar.Today(zone)} and {FarmCalendar.Today(zone).AddDays(13)}
                    group by 1
                ), committed as (
                    select o.target_delivery_date as day,
                           sum(l.quantity_ordered * coalesce(p.target_net_weight_grams, 0)) as grams
                    from public.sales_order_lines l
                    join public.sales_orders o on o.id = l.sales_order_id
                    left join public.products p on p.id = l.product_id
                    where o.organization_id = {orgId}
                      and o.status in ('confirmed', 'in_preparation', 'packed')
                      and l.line_kind = 'product'
                      and ({allowed}::uuid[] is null or o.facility_id = any({allowed}::uuid[]))
                      and o.target_delivery_date between {FarmCalendar.Today(zone)} and {FarmCalendar.Today(zone).AddDays(13)}
                    group by 1
                )
                select to_char(d::date, 'YYYY-MM-DD') as "Day",
                       coalesce(p.grams, 0) as "PlannedGrams",
                       coalesce(c.grams, 0) as "CommittedGrams"
                from generate_series({FarmCalendar.Today(zone)}::timestamp, {FarmCalendar.Today(zone).AddDays(13)}::timestamp, interval '1 day') d
                left join planned p on p.day = d::date
                left join committed c on c.day = d::date
                order by 1
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var weeklyMargin = await db.Database.SqlQuery<WeekValue>($"""
                with weekly_sales as (
                    select date_trunc('week', o.order_date::timestamp) as week,
                           sum(o.total_amount - o.reduced_amount) as sales
                    from public.sales_orders o
                    where o.organization_id = {orgId}
                      and o.status = 'delivered'
                      and o.currency = {currency}
                      and ({allowed}::uuid[] is null or o.facility_id = any({allowed}::uuid[]))
                      and o.order_date >= {filter.From} and o.order_date <= {filter.To}
                    group by 1
                ), weekly_cogs as (
                    select date_trunc('week', b.actual_harvest_at) as week,
                           sum(mc.total_cost) as cogs
                    from public.batch_material_consumptions mc
                    join public.batches b on b.id = mc.batch_id and b.organization_id = mc.organization_id
                    where mc.organization_id = {orgId}
                      and b.actual_harvest_at is not null
                      and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                      and b.actual_harvest_at >= {start} and b.actual_harvest_at < {end}
                    group by 1
                )
                select to_char(s.week, 'YYYY-MM-DD') as "WeekStart",
                       round(case when s.sales > 0 then (s.sales - coalesce(c.cogs, 0)) * 100.0 / s.sales else null end, 1) as "Value"
                from weekly_sales s
                left join weekly_cogs c on c.week = s.week
                order by 1
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            var weeklyLossCost = await db.Database.SqlQuery<WeekValue>($"""
                select to_char(date_trunc('week', coalesce(b.completed_at, b.updated_at) at time zone coalesce({zone}, 'UTC')), 'YYYY-MM-DD') as "WeekStart",
                       round(coalesce(sum(mc.total_cost), 0), 2) as "Value"
                from public.batches b
                left join public.batch_material_consumptions mc on mc.batch_id = b.id and mc.organization_id = b.organization_id
                where b.organization_id = {orgId}
                  and b.status = 'terminated'
                  and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                  and coalesce(b.completed_at, b.updated_at) >= {start}
                  and coalesce(b.completed_at, b.updated_at) < {end}
                group by 1
                order by 1
                """).ToListAsync(cancellationToken).ConfigureAwait(false);

            // An online order counts its own money, so its bill is left out.
            var ar = await db.Database.SqlQuery<ArTotals>($"""
                with farm_today as (
                    select {FarmCalendar.Today(zone)}::date as today
                )
                select
                    coalesce((
                        select sum(o.total_amount - o.reduced_amount)
                        from public.sales_orders o
                        where o.organization_id = {orgId}
                          and o.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery', 'delivered')
                          and not exists (select 1 from public.invoices i where i.sales_order_id = o.id and (i.bill_type is null or o.channel = 'pos'))
                    ), 0) as "Uninvoiced",
                    coalesce((
                        select sum(i.balance_due)
                        from public.invoices i, farm_today t
                        where i.organization_id = {orgId}
                          and i.status in ('issued', 'partially_paid', 'overdue')
                          and (i.bill_type is null or exists (select 1 from public.sales_orders o where o.id = i.sales_order_id and o.channel = 'pos'))
                          and i.due_date >= t.today
                    ), 0) as "InvoicedDue",
                    coalesce((
                        select sum(i.balance_due)
                        from public.invoices i, farm_today t
                        where i.organization_id = {orgId}
                          and i.status in ('issued', 'partially_paid', 'overdue')
                          and (i.bill_type is null or exists (select 1 from public.sales_orders o where o.id = i.sales_order_id and o.channel = 'pos'))
                          and i.due_date < t.today
                    ), 0) as "Overdue"
                """).SingleAsync(cancellationToken).ConfigureAwait(false);

            return Results.Ok(new
            {
                currency,
                revenuePerSlotWeek,
                slotCount = slots.Value,
                weeks = Math.Round(weeks, 1),
                deliveredSales,
                weeklyRevenue = revenueSeries.Select(w => new { label = WeekLabel(w.WeekStart), value = w.Value, weekStart = w.WeekStart }),
                profitPerTrayDay = trayDay.Select(r => new { id = r.CropName, label = r.CropName, value = r.ProfitPerTrayDay, cycleDays = r.CycleDays, trays = r.Trays }),
                demandVsPlan = demand.Select(d => new
                {
                    id = d.Day,
                    label = DateOnly.Parse(d.Day!).ToString("dd MMM"),
                    a = Math.Round((d.PlannedGrams ?? 0) / 1000m, 2),
                    b = Math.Round((d.CommittedGrams ?? 0) / 1000m, 2),
                    warn = (d.CommittedGrams ?? 0) > (d.PlannedGrams ?? 0) * 1.05m,
                }),
                weeklyMargin = weeklyMargin.Select(w => new { label = WeekLabel(w.WeekStart), value = w.Value, weekStart = w.WeekStart }),
                weeklyLossCost = weeklyLossCost.Select(w => new { label = WeekLabel(w.WeekStart), value = w.Value, weekStart = w.WeekStart }),
                receivables = new
                {
                    uninvoiced = ar.Uninvoiced,
                    invoicedDue = ar.InvoicedDue,
                    overdue = ar.Overdue,
                },
            });
        })
        .WithName("GetFinancialAnalytics")
        .RequirePermission("analytics:financial_view", "analytics:view");

        group.MapGet("/deliveries", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            Guid? facilityId,
            [FromQuery(Name = "from")] DateOnly? fromDate,
            [FromQuery(Name = "to")] DateOnly? toDate,
            CancellationToken cancellationToken) =>
        {
            var (filter, error) = await ResolveAsync(http, db, facilityId, fromDate, toDate, cancellationToken).ConfigureAwait(false);
            if (filter is null) return error!;

            var orgId = tenant.FarmId.Value;
            var allowed = filter.Allowed;

            var stats = await db.Database.SqlQuery<DeliveryStats>($"""
                select
                    count(*) filter (where o.status = 'delivered')::int as "Delivered",
                    count(*) filter (
                        where o.status = 'delivered'
                          and o.delivered_at is not null
                          and (o.delivered_at at time zone coalesce(f.timezone, org.timezone, 'UTC'))::date <= o.target_delivery_date
                    )::int as "OnTime",
                    count(*) filter (
                        where o.delivery_handback_at is not null
                           or exists (
                               select 1 from public.delivery_attempts a
                               where a.sales_order_id = o.id and a.organization_id = o.organization_id and a.outcome = 'failed'
                           )
                    )::int as "Failed",
                    count(*) filter (
                        where exists (
                            select 1 from public.delivery_attempts a
                            where a.sales_order_id = o.id and a.organization_id = o.organization_id and a.outcome = 'skip'
                        )
                    )::int as "Rescheduled",
                    count(*) filter (
                        where o.status = 'delivered'
                          and o.delivered_at is not null
                          and (o.delivered_at at time zone coalesce(f.timezone, org.timezone, 'UTC'))::date > o.target_delivery_date
                    )::int as "Late",
                    avg(extract(epoch from (o.delivered_at - o.delivery_started_at)) / 60.0)
                        filter (where o.delivered_at is not null and o.delivery_started_at is not null) as "AvgMinutesPerStop",
                    count(distinct o.delivery_route_code) filter (where o.delivery_route_code is not null)::int as "Routes",
                    count(*) filter (where o.delivery_route_code is not null)::int as "StopsWithRoute"
                from public.sales_orders o
                join public.organizations org on org.id = o.organization_id
                left join public.facilities f on f.id = o.facility_id
                where o.organization_id = {orgId}
                  and o.target_delivery_date >= {filter.From} and o.target_delivery_date <= {filter.To}
                  and ({allowed}::uuid[] is null or o.facility_id = any({allowed}::uuid[]))
                  and o.status in ('packed', 'out_for_delivery', 'delivered')
                """).SingleAsync(cancellationToken).ConfigureAwait(false);

            decimal? onTimePct = stats.Delivered > 0
                ? Math.Round(stats.OnTime * 100m / stats.Delivered, 1)
                : null;
            decimal? stopsPerRoute = stats.Routes > 0
                ? Math.Round(stats.StopsWithRoute * 1m / stats.Routes, 1)
                : null;

            return Results.Ok(new
            {
                onTimePercent = onTimePct,
                avgMinutesPerStop = stats.AvgMinutesPerStop is { } m ? Math.Round(m, 1) : (decimal?)null,
                stopsPerRoute,
                outcomes = new[]
                {
                    new { id = "on_time", label = "On time", value = stats.OnTime },
                    new { id = "late", label = "Late", value = stats.Late },
                    new { id = "failed", label = "Failed", value = stats.Failed },
                    new { id = "rescheduled", label = "Rescheduled", value = stats.Rescheduled },
                },
            });
        })
        .WithName("GetDeliveryAnalytics")
        .RequirePermission("deliveries:assign", "deliveries:view", "analytics:production_view", "analytics:view");

        return app;
    }

    private static string WeekLabel(string? weekStart)
    {
        if (string.IsNullOrEmpty(weekStart) || !DateOnly.TryParse(weekStart, out var d)) return weekStart ?? "";
        return d.ToString("dd MMM");
    }

    private static async Task<(Filter? Filter, IResult? Error)> ResolveAsync(
        HttpContext http,
        MicroFarmDbContext db,
        Guid? facilityId,
        DateOnly? from,
        DateOnly? to,
        CancellationToken cancellationToken)
    {
        if (from is { } f && to is { } t && f > t)
        {
            return (null, EndpointHelpers.Invalid("from", "The from date cannot be after the to date."));
        }

        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
        string? timeZone = null;
        if (facilityId is { } id)
        {
            if (!scope.Allows(id)) return (null, FacilityAccess.Denied());
            var facility = await db.Facilities.AsNoTracking()
                .Where(x => x.Id == id)
                .Select(x => new { x.Timezone })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (facility is null) return (null, EndpointHelpers.Invalid(nameof(facilityId), "Facility not found."));
            timeZone = facility.Timezone;
        }

        timeZone ??= await db.Organizations.AsNoTracking()
            .Select(o => o.Timezone)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var (fromDay, toDay, rangeError) = ReportDates.Resolve(from, to, FarmCalendar.Today(timeZone));
        if (rangeError is not null) return (null, rangeError);

        Guid[]? allowed = facilityId is { } only ? [only] : scope.AllFacilities ? null : scope.FacilityIds;
        var range = ReportWindow.ToUtcRange(fromDay, toDay, timeZone);
        return (new Filter(allowed, timeZone, fromDay, toDay, range.Start!.Value, range.EndExclusive!.Value), null);
    }

    private sealed record Filter(Guid[]? Allowed, string? TimeZone, DateOnly From, DateOnly To, DateTimeOffset Start, DateTimeOffset EndExclusive);

    private sealed class WeekValue
    {
        public string? WeekStart { get; set; }
        public decimal? Value { get; set; }
    }

    private sealed class WeekMoney
    {
        public string? WeekStart { get; set; }
        public decimal? Value { get; set; }
        public string? Currency { get; set; }
    }

    private sealed class SeedLotYieldRow
    {
        public Guid SeedLotId { get; set; }
        public string? LotNumber { get; set; }
        public string? SupplierName { get; set; }
        public string? CropName { get; set; }
        public int Trays { get; set; }
        public decimal? AvgYieldGrams { get; set; }
    }

    private sealed class NamedValue
    {
        public string? Name { get; set; }
        public int Value { get; set; }
    }

    private sealed class CycleRow
    {
        public string? CropName { get; set; }
        public decimal? PlannedDays { get; set; }
        public decimal? ActualDays { get; set; }
        public int Batches { get; set; }
    }

    private sealed class CapacityNow
    {
        public int Slots { get; set; }
        public int Occupied { get; set; }
    }

    private sealed class WeekSlots
    {
        public string? WeekStart { get; set; }
        public int Slots { get; set; }
    }

    private sealed class FillRow
    {
        public int Ordered { get; set; }
        public int Fulfilled { get; set; }
        public string? ProductName { get; set; }
        public int Short { get; set; }
    }

    private sealed class FillTotals
    {
        public int Ordered { get; set; }
        public int Fulfilled { get; set; }
    }

    private sealed class ScalarInt
    {
        public int Value { get; set; }
    }

    private sealed class TrayDayRow
    {
        public string? CropName { get; set; }
        public int Trays { get; set; }
        public decimal? CycleDays { get; set; }
        public decimal? ProfitPerTrayDay { get; set; }
    }

    private sealed class DemandRow
    {
        public string? Day { get; set; }
        public decimal? PlannedGrams { get; set; }
        public decimal? CommittedGrams { get; set; }
    }

    private sealed class ArTotals
    {
        public decimal Uninvoiced { get; set; }
        public decimal InvoicedDue { get; set; }
        public decimal Overdue { get; set; }
    }

    private sealed class DeliveryStats
    {
        public int Delivered { get; set; }
        public int OnTime { get; set; }
        public int Failed { get; set; }
        public int Rescheduled { get; set; }
        public int Late { get; set; }
        public decimal? AvgMinutesPerStop { get; set; }
        public int Routes { get; set; }
        public int StopsWithRoute { get; set; }
    }
}
