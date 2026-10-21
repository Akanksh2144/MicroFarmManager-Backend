using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NodaTime;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Operational reports computed only from recorded data. A metric the farm has
/// not recorded the inputs for is returned as null rather than estimated.
/// Every report accepts facilityId and from/to (farm-local dates, inclusive);
/// money is never summed across currencies.
/// </summary>
public static class ReportEndpoints
{
    private const int MaxDetailRows = 500;
    private const int MaxLossRows = 200;

    public static IEndpointRouteBuilder MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/reports").RequireAuthorization().RequireActiveMember();

        // 1. Agronomic Yield Report
        group.MapGet("/yield", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            Guid? facilityId,
            [FromQuery(Name = "from")] DateOnly? fromDate,
            [FromQuery(Name = "to")] DateOnly? toDate,
            DateOnly? startDate,
            DateOnly? endDate,
            CancellationToken cancellationToken) =>
        {
            var (filter, error) = await ResolveFilterAsync(http, db, facilityId, fromDate ?? startDate, toDate ?? endDate, cancellationToken).ConfigureAwait(false);
            if (filter is null)
            {
                return error!;
            }

            var orgId = tenant.FarmId.Value;
            var allowed = filter.AllowedFacilities;
            var start = filter.Start;
            var end = filter.EndExclusive;

            // Batches measured by harvest logs, else by a recorded actual yield;
            // cull and tray-success rates come from harvest-logged batches only.
            var groups = await db.Database
                .SqlQuery<YieldGroup>($"""
                    with hb as (
                        select h.batch_id,
                               sum(h.trays_harvested)::int as trays,
                               sum(coalesce(h.net_yield_grams, h.gross_yield_grams - h.cull_waste_grams)) as grams,
                               sum(h.gross_yield_grams) as gross,
                               sum(h.cull_waste_grams) as waste
                        from public.harvest_logs h
                        where h.organization_id = {orgId}
                        group by h.batch_id
                    ), m as (
                        select b.facility_id, b.crop_variety_id, b.actual_harvest_at, b.actual_sow_at,
                               b.expected_yield_per_tray_grams, b.seed_density_grams, b.germination_days, b.light_days,
                               b.tray_count_started,
                               hb.batch_id is not null as logged,
                               hb.trays as harvested_trays, hb.gross, hb.waste,
                               case when hb.batch_id is not null then hb.trays
                                    when b.actual_yield_total_grams is not null then coalesce(b.tray_count_started, b.tray_count_planned)
                                    else 0 end as measured_trays,
                               case when hb.batch_id is not null then hb.grams
                                    else coalesce(b.actual_yield_total_grams, 0) end as measured_grams
                        from public.batches b
                        left join hb on hb.batch_id = b.id
                        where b.organization_id = {orgId}
                          and b.actual_harvest_at is not null and b.crop_variety_id is not null
                          and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                          and b.actual_harvest_at >= {start} and b.actual_harvest_at < {end}
                    )
                    select facility_id as "FacilityId",
                           crop_variety_id as "VarietyId",
                           (sum(measured_trays) filter (where measured_trays > 0))::int as "TraysCut",
                           sum(measured_grams) filter (where measured_trays > 0) as "BiomassGrams",
                           avg(expected_yield_per_tray_grams) filter (where measured_trays > 0 and expected_yield_per_tray_grams > 0) as "AvgTargetGrams",
                           avg(seed_density_grams) filter (where measured_trays > 0 and seed_density_grams > 0) as "AvgSeedDensityGrams",
                           avg(extract(epoch from actual_harvest_at - actual_sow_at)::float8 / 86400)
                               filter (where measured_trays > 0 and actual_sow_at is not null) as "AvgCycleDays",
                           avg(germination_days + light_days) filter (where measured_trays > 0) as "AvgPlannedCycleDays",
                           max(actual_harvest_at) filter (where measured_trays > 0) as "LastHarvestAt",
                           min(actual_harvest_at) filter (where measured_trays > 0) as "FirstHarvestAt",
                           coalesce(sum(gross) filter (where logged), 0) as "GrossGrams",
                           coalesce(sum(waste) filter (where logged), 0) as "WasteGrams",
                           (coalesce(sum(tray_count_started) filter (where logged and tray_count_started > 0), 0))::int as "TraysStarted",
                           (coalesce(sum(harvested_trays) filter (where logged and tray_count_started > 0), 0))::int as "TraysHarvestedOfStarted"
                    from m
                    group by facility_id, crop_variety_id
                    having coalesce(sum(measured_trays) filter (where measured_trays > 0), 0) > 0
                    order by facility_id, crop_variety_id
                    """)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var names = await VarietyNamesAsync(db, groups.Select(g => g.VarietyId), cancellationToken).ConfigureAwait(false);
            var facilityNames = await FacilityNamesAsync(db, cancellationToken).ConfigureAwait(false);

            var rows = new List<YieldReportRowDto>();
            var totalTraysCut = 0;
            var totalBiomassGrams = 0m;

            foreach (var g in groups)
            {
                if (!names.TryGetValue(g.VarietyId, out var name))
                {
                    continue;
                }

                var traysCut = g.TraysCut ?? 0;
                var biomassGrams = g.BiomassGrams ?? 0m;
                var avgYieldGrams = Math.Round(biomassGrams / traysCut, 1);
                decimal? avgTarget = g.AvgTargetGrams is { } target ? Math.Round(target, 1) : null;
                decimal? variance = avgTarget is > 0 ? Math.Round((avgYieldGrams - avgTarget.Value) / avgTarget.Value * 100m, 1) : null;
                decimal? seedConversion = g.AvgSeedDensityGrams is > 0 ? Math.Round(avgYieldGrams / g.AvgSeedDensityGrams.Value, 2) : null;
                int? cycleActual = g.AvgCycleDays is { } cycle ? (int)Math.Round(cycle) : null;
                var cyclePlanned = (int)Math.Round(g.AvgPlannedCycleDays ?? 0m);
                decimal? cullRate = g.GrossGrams > 0 ? Math.Round(g.WasteGrams / g.GrossGrams * 100m, 1) : null;
                decimal? traySuccess = g.TraysStarted > 0
                    ? Math.Min(100m, Math.Round((decimal)g.TraysHarvestedOfStarted / g.TraysStarted * 100m, 1))
                    : null;

                totalTraysCut += traysCut;
                totalBiomassGrams += biomassGrams;

                rows.Add(new YieldReportRowDto(
                    $"YLD-{rows.Count + 1:D2}",
                    name.Crop,
                    name.Variety,
                    name.Category,
                    traysCut,
                    Math.Round(biomassGrams / 1000m, 2),
                    avgYieldGrams,
                    avgTarget,
                    variance,
                    seedConversion,
                    cycleActual,
                    cyclePlanned,
                    cullRate,
                    traySuccess,
                    g.FacilityId,
                    facilityNames.GetValueOrDefault(g.FacilityId, string.Empty),
                    filter.LocalDate(g.LastHarvestAt),
                    filter.LocalDate(g.FirstHarvestAt)));
            }

            var avgVariance = AverageOrNull(rows.Select(r => r.VariancePercent), 1);
            var avgSeedConversion = AverageOrNull(rows.Select(r => r.SeedConversionRatio), 2);
            var truncated = rows.Count > MaxDetailRows;
            if (truncated)
            {
                rows = rows.Take(MaxDetailRows).ToList();
            }

            return Results.Ok(new
            {
                rows,
                truncated,
                filters = filter.Echo(facilityNames),
                kpis = new
                {
                    totalTrays = totalTraysCut,
                    totalBiomassKg = Math.Round(totalBiomassGrams / 1000m, 2),
                    avgYieldGrams = totalTraysCut > 0 ? Math.Round(totalBiomassGrams / totalTraysCut, 1) : (decimal?)null,
                    avgVariancePercent = avgVariance,
                    avgSeedConversionRatio = avgSeedConversion,
                },
            });
        })
        .WithName("GetYieldReport")
        .RequirePermission("analytics:view");

        // 2. Loss & Cull Report
        group.MapGet("/loss", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            Guid? facilityId,
            [FromQuery(Name = "from")] DateOnly? fromDate,
            [FromQuery(Name = "to")] DateOnly? toDate,
            DateOnly? startDate,
            DateOnly? endDate,
            CancellationToken cancellationToken) =>
        {
            var (filter, error) = await ResolveFilterAsync(http, db, facilityId, fromDate ?? startDate, toDate ?? endDate, cancellationToken).ConfigureAwait(false);
            if (filter is null)
            {
                return error!;
            }

            var orgId = tenant.FarmId.Value;
            var start = filter.Start;
            var end = filter.EndExclusive;
            var allowed = filter.AllowedFacilities;

            var closedInRange = db.Batches.AsNoTracking()
                .Where(b => (b.CompletedAt >= start && b.CompletedAt < end)
                    || (b.CompletedAt == null && b.UpdatedAt >= start && b.UpdatedAt < end));
            if (allowed is not null)
            {
                closedInRange = closedInRange.Where(b => allowed.Contains(b.FacilityId));
            }

            var terminatedQuery = closedInRange.Where(b => b.Status == BatchStatus.Terminated);
            var terminated = await terminatedQuery
                .OrderByDescending(b => b.CompletedAt ?? b.UpdatedAt)
                .Take(MaxLossRows + 1)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var truncated = terminated.Count > MaxLossRows;
            if (truncated)
            {
                terminated.RemoveAt(MaxLossRows);
            }

            var cullQuery =
                from h in db.HarvestLogs.AsNoTracking()
                join b in db.Batches.AsNoTracking() on h.BatchId equals b.Id
                where h.CullWasteGrams > 0
                select new { h.BatchId, h.HarvestLotNumber, h.CullWasteGrams, h.HarvestedAt, b.RecipeName, b.FacilityId };
            if (allowed is not null)
            {
                cullQuery = cullQuery.Where(c => allowed.Contains(c.FacilityId));
            }

            cullQuery = cullQuery.Where(c => c.HarvestedAt >= start && c.HarvestedAt < end);

            var culls = await cullQuery
                .OrderByDescending(c => c.HarvestedAt)
                .Take(MaxLossRows + 1)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (culls.Count > MaxLossRows)
            {
                culls.RemoveAt(MaxLossRows);
                truncated = true;
            }

            var totalCullWasteGrams = await cullQuery
                .SumAsync(c => (decimal?)c.CullWasteGrams, cancellationToken)
                .ConfigureAwait(false) ?? 0m;
            var terminatedTrays = await terminatedQuery
                .SumAsync(b => (int?)(b.TrayCountStarted ?? b.TrayCountPlanned), cancellationToken)
                .ConfigureAwait(false) ?? 0;
            var traysByReason = await terminatedQuery
                .GroupBy(b => b.TerminationReason)
                .Select(g => new { Reason = g.Key, Trays = g.Sum(b => b.TrayCountStarted ?? b.TrayCountPlanned) })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var lossByCurrency = (await db.Database
                    .SqlQuery<LossTotals>($"""
                        select t.currency::text as "Currency", sum(bmc.total_cost) as "Amount"
                        from public.batch_material_consumptions bmc
                        join public.inventory_transactions t
                          on t.id = bmc.inventory_transaction_id and t.organization_id = bmc.organization_id
                        join public.batches b on b.id = bmc.batch_id and b.organization_id = bmc.organization_id
                        where bmc.organization_id = {orgId} and b.status = 'terminated'
                          and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                          and ((b.completed_at >= {start} and b.completed_at < {end})
                               or (b.completed_at is null and b.updated_at >= {start} and b.updated_at < {end}))
                        group by t.currency
                        """)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .Where(l => l.Currency is not null && l.Amount.HasValue)
                .GroupBy(l => l.Currency!.Trim())
                .ToDictionary(g => g.Key, g => g.Sum(l => l.Amount!.Value), StringComparer.Ordinal);

            var batchIds = terminated.Select(b => b.Id).Concat(culls.Select(c => c.BatchId)).Distinct().ToArray();
            var materialRows = batchIds.Length == 0
                ? new List<BatchMaterials>()
                : await db.Database
                    .SqlQuery<BatchMaterials>($"""
                        select bmc.batch_id as "BatchId",
                               t.currency::text as "Currency",
                               string_agg(distinct sl.lot_number, ', ') as "SeedLots",
                               sum(bmc.total_cost) as "MaterialCost"
                        from public.batch_material_consumptions bmc
                        join public.inventory_transactions t
                          on t.id = bmc.inventory_transaction_id and t.organization_id = bmc.organization_id
                        left join public.seed_lots sl on sl.id = bmc.seed_lot_id
                        where bmc.organization_id = {orgId} and bmc.batch_id = any({batchIds})
                        group by bmc.batch_id, t.currency
                        """)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
            var materials = materialRows
                .GroupBy(m => m.BatchId)
                .ToDictionary(g => g.Key, g => new
                {
                    SeedLots = string.Join(", ", g.Where(m => m.SeedLots is not null).SelectMany(m => m.SeedLots!.Split(", ")).Distinct().Order()),
                    Costs = g.Where(m => m.MaterialCost.HasValue).ToDictionary(m => m.Currency.Trim(), m => m.MaterialCost!.Value),
                });

            var facilityNames = await FacilityNamesAsync(db, cancellationToken).ConfigureAwait(false);
            var rows = new List<LossReportRowDto>();

            foreach (var b in terminated)
            {
                var trays = b.TrayCountStarted ?? b.TrayCountPlanned;
                materials.TryGetValue(b.Id, out var used);
                var singleCost = used?.Costs.Count == 1 ? used.Costs.Single() : (KeyValuePair<string, decimal>?)null;
                rows.Add(new LossReportRowDto(
                    $"LSS-{rows.Count + 1:D2}",
                    string.IsNullOrWhiteSpace(b.TerminationReason) ? "Reason not recorded" : b.TerminationReason,
                    "Terminated batch",
                    trays,
                    b.WasteGrams,
                    null,
                    string.IsNullOrEmpty(used?.SeedLots) ? null : used.SeedLots,
                    b.RecipeName,
                    singleCost is { } c ? Math.Round(c.Value, 2) : null,
                    null,
                    filter.LocalDate(b.CompletedAt ?? b.UpdatedAt),
                    b.FacilityId,
                    facilityNames.GetValueOrDefault(b.FacilityId),
                    singleCost?.Key));
            }

            foreach (var c in culls)
            {
                materials.TryGetValue(c.BatchId, out var used);
                rows.Add(new LossReportRowDto(
                    $"LSS-{rows.Count + 1:D2}",
                    $"Harvest cull ({c.HarvestLotNumber})",
                    "Harvest cull",
                    null,
                    c.CullWasteGrams,
                    null,
                    string.IsNullOrEmpty(used?.SeedLots) ? null : used.SeedLots,
                    c.RecipeName,
                    null,
                    null,
                    filter.LocalDate(c.HarvestedAt),
                    c.FacilityId,
                    facilityNames.GetValueOrDefault(c.FacilityId),
                    null));
            }

            if (terminatedTrays > 0)
            {
                rows = rows
                    .Select(r => r.TraysLost is { } t ? r with { PercentageOfLoss = Math.Round(t * 100m / terminatedTrays, 1) } : r)
                    .ToList();
            }

            var closedTrays = await closedInRange
                .Where(b => b.Status == BatchStatus.Completed || b.Status == BatchStatus.Terminated)
                .SumAsync(b => (int?)(b.TrayCountStarted ?? b.TrayCountPlanned), cancellationToken)
                .ConfigureAwait(false) ?? 0;

            var organizationCurrency = await OrganizationCurrencyAsync(db, cancellationToken).ConfigureAwait(false);
            decimal? singleCurrencyLoss = lossByCurrency.Count == 1 ? Math.Round(lossByCurrency.Single().Value, 2) : null;

            return Results.Ok(new
            {
                rows,
                truncated,
                filters = filter.Echo(facilityNames),
                kpis = new
                {
                    totalTraysLost = terminatedTrays,
                    totalCullWasteKg = Math.Round(totalCullWasteGrams / 1000m, 2),
                    totalFinancialLoss = singleCurrencyLoss,
                    totalFinancialLossUsd = singleCurrencyLoss,
                    financialLossByCurrency = lossByCurrency.ToDictionary(p => p.Key, p => Math.Round(p.Value, 2)),
                    currency = lossByCurrency.Count == 1 ? lossByCurrency.Single().Key : organizationCurrency,
                    primaryLossCause = traysByReason
                        .GroupBy(r => string.IsNullOrWhiteSpace(r.Reason) ? "Reason not recorded" : r.Reason)
                        .OrderByDescending(g => g.Sum(r => r.Trays))
                        .Select(g => g.Key)
                        .FirstOrDefault(),
                    lossRatePercent = closedTrays > 0 ? Math.Round(terminatedTrays * 100m / closedTrays, 1) : (decimal?)null,
                },
            });
        })
        .WithName("GetLossReport")
        .RequirePermission("analytics:view");

        // 3. Unit Economics Report
        group.MapGet("/economics", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            Guid? facilityId,
            [FromQuery(Name = "from")] DateOnly? fromDate,
            [FromQuery(Name = "to")] DateOnly? toDate,
            DateOnly? startDate,
            DateOnly? endDate,
            CancellationToken cancellationToken) =>
        {
            var (filter, error) = await ResolveFilterAsync(http, db, facilityId, fromDate ?? startDate, toDate ?? endDate, cancellationToken).ConfigureAwait(false);
            if (filter is null)
            {
                return error!;
            }

            var orgId = tenant.FarmId.Value;
            var currency = await OrganizationCurrencyAsync(db, cancellationToken).ConfigureAwait(false);
            var allowed = filter.AllowedFacilities;
            var start = filter.Range.Start;
            var end = filter.Range.EndExclusive;

            var crops = await db.Crops.AsNoTracking().Where(c => c.IsActive).ToListAsync(cancellationToken).ConfigureAwait(false);
            var varieties = await db.CropVarieties.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            var cropByVariety = varieties.ToDictionary(v => v.Id, v => v.CropId);

            // seed_lots.cost_per_gram carries no currency and is taken as the organization's.
            var seedCostPerGram = (await db.SeedLots
                    .AsNoTracking()
                    .Where(s => s.Status == SeedLotStatus.Active && s.CostPerGram > 0)
                    .Select(s => new { s.CropVarietyId, s.CostPerGram })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .Where(s => cropByVariety.ContainsKey(s.CropVarietyId))
                .GroupBy(s => cropByVariety[s.CropVarietyId])
                .ToDictionary(g => g.Key, g => g.Average(s => s.CostPerGram));

            var seedDensity = (await db.GrowingRecipes
                    .AsNoTracking()
                    .Where(r => r.IsActive && r.CropVarietyId != null && r.SeedDensityGrams > 0)
                    .Select(r => new { VarietyId = r.CropVarietyId!.Value, r.SeedDensityGrams })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .Where(r => cropByVariety.ContainsKey(r.VarietyId))
                .GroupBy(r => cropByVariety[r.VarietyId])
                .ToDictionary(g => g.Key, g => g.Average(r => r.SeedDensityGrams));

            var pricePerGram = (await db.Products
                    .AsNoTracking()
                    .Where(p => p.IsActive && p.CropVarietyId != null && p.TargetNetWeightGrams > 0 && p.UnitPrice > 0 && p.Currency == currency)
                    .Select(p => new { VarietyId = p.CropVarietyId!.Value, PerGram = p.UnitPrice / p.TargetNetWeightGrams!.Value })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .Where(p => cropByVariety.ContainsKey(p.VarietyId))
                .GroupBy(p => cropByVariety[p.VarietyId])
                .ToDictionary(g => g.Key, g => g.Average(p => p.PerGram));

            var harvestQuery =
                from h in db.HarvestLogs.AsNoTracking()
                join b in db.Batches.AsNoTracking() on h.BatchId equals b.Id
                where b.CropVarietyId != null && h.TraysHarvested > 0
                select new { VarietyId = b.CropVarietyId!.Value, b.FacilityId, h.HarvestedAt, h.TraysHarvested, Grams = h.NetYieldGrams ?? (h.GrossYieldGrams - h.CullWasteGrams) };
            if (allowed is not null)
            {
                harvestQuery = harvestQuery.Where(h => allowed.Contains(h.FacilityId));
            }

            if (start is { } hs)
            {
                harvestQuery = harvestQuery.Where(h => h.HarvestedAt >= hs);
            }

            if (end is { } he)
            {
                harvestQuery = harvestQuery.Where(h => h.HarvestedAt < he);
            }

            var yieldPerTray = (await harvestQuery
                    .GroupBy(h => h.VarietyId)
                    .Select(g => new { VarietyId = g.Key, Trays = g.Sum(h => h.TraysHarvested), Grams = g.Sum(h => h.Grams) })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .Where(y => cropByVariety.ContainsKey(y.VarietyId))
                .GroupBy(y => cropByVariety[y.VarietyId])
                .ToDictionary(g => g.Key, g => (Trays: g.Sum(y => y.Trays), GramsPerTray: g.Sum(y => y.Grams) / g.Sum(y => y.Trays)));

            var materialCostPerTray = (await db.Database
                    .SqlQuery<CropMaterialCost>($"""
                        select b.crop_variety_id as "VarietyId",
                               sum(c.cost) as "Cost",
                               sum(coalesce(b.tray_count_started, b.tray_count_planned))::int as "Trays"
                        from public.batches b
                        join (select bmc.batch_id, sum(bmc.total_cost) as cost
                              from public.batch_material_consumptions bmc
                              join public.inventory_transactions t
                                on t.id = bmc.inventory_transaction_id and t.organization_id = bmc.organization_id
                              where bmc.organization_id = {orgId} and t.currency = {currency}
                              group by bmc.batch_id) c on c.batch_id = b.id
                        where b.organization_id = {orgId} and b.status = 'completed' and b.crop_variety_id is not null
                          and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                          and ({start}::timestamptz is null or b.completed_at >= {start}::timestamptz)
                          and ({end}::timestamptz is null or b.completed_at < {end}::timestamptz)
                        group by b.crop_variety_id
                        """)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .Where(c => c.VarietyId.HasValue && cropByVariety.ContainsKey(c.VarietyId.Value) && c.Trays > 0)
                .GroupBy(c => cropByVariety[c.VarietyId!.Value])
                .ToDictionary(g => g.Key, g => g.Sum(c => c.Cost ?? 0m) / g.Sum(c => c.Trays));

            var facilityNames = await FacilityNamesAsync(db, cancellationToken).ConfigureAwait(false);
            var facilityName = filter.FacilityId is { } fid ? facilityNames.GetValueOrDefault(fid) : null;

            var rows = new List<EconomicsReportRowDto>();
            foreach (var crop in crops)
            {
                decimal? seedCost = seedCostPerGram.TryGetValue(crop.Id, out var perGram) && seedDensity.TryGetValue(crop.Id, out var density)
                    ? Math.Round(perGram * density, 2)
                    : null;
                decimal? cogs = materialCostPerTray.TryGetValue(crop.Id, out var material) ? Math.Round(material, 2) : null;
                var harvested = yieldPerTray.TryGetValue(crop.Id, out var y) ? y : (Trays: 0, GramsPerTray: 0m);
                decimal? gramsPerTray = harvested.Trays > 0 && harvested.GramsPerTray > 0 ? harvested.GramsPerTray : null;
                decimal? revenue = pricePerGram.TryGetValue(crop.Id, out var price) && gramsPerTray.HasValue
                    ? Math.Round(price * gramsPerTray.Value, 2)
                    : null;
                decimal? costPerGram = cogs.HasValue && gramsPerTray.HasValue ? Math.Round(cogs.Value / gramsPerTray.Value, 4) : null;
                decimal? net = revenue.HasValue && cogs.HasValue ? revenue - cogs : null;
                decimal? margin = net.HasValue && revenue > 0 ? Math.Round(net.Value / revenue!.Value * 100m, 1) : null;

                if (seedCost is null && cogs is null && revenue is null)
                {
                    continue;
                }

                rows.Add(new EconomicsReportRowDto(
                    $"ECO-{rows.Count + 1:D2}",
                    crop.Name,
                    seedCost,
                    null,
                    null,
                    null,
                    cogs,
                    revenue,
                    net,
                    margin,
                    harvested.Trays,
                    gramsPerTray is { } g ? Math.Round(g, 1) : null,
                    costPerGram,
                    PgEnum.Label(crop.CropCategory),
                    filter.FacilityId,
                    facilityName,
                    currency));
            }

            // Orders delivered from allocations record per-line fulfilled quantities,
            // so revenue is prorated to what shipped; orders delivered through
            // packaged-stock dispatch record none and count their full line totals.
            // A delivery fee line ships no stock and always counts in full.
            var fromDay = filter.From;
            var toDay = filter.To;
            var deliveredQuery =
                from l in db.SalesOrderLines.AsNoTracking()
                join o in db.SalesOrders.AsNoTracking() on l.SalesOrderId equals o.Id
                where o.Status == SalesOrderStatus.Delivered
                    && ((o.ActualDeliveryDate >= fromDay && o.ActualDeliveryDate <= toDay)
                        || (o.ActualDeliveryDate == null && o.TargetDeliveryDate >= fromDay && o.TargetDeliveryDate <= toDay))
                let lineFulfilment = db.SalesOrderLines.Any(x => x.SalesOrderId == o.Id && x.QuantityFulfilled > 0)
                select new
                {
                    o.Currency,
                    o.FacilityId,
                    Amount = lineFulfilment && l.ProductId != null
                        ? Math.Round((l.LineTotal ?? 0m) * l.QuantityFulfilled / l.QuantityOrdered, 2)
                        : l.LineTotal ?? 0m,
                };
            if (allowed is not null)
            {
                deliveredQuery = deliveredQuery.Where(d => allowed.Contains(d.FacilityId));
            }

            var revenueByCurrency = (await deliveredQuery
                    .GroupBy(d => d.Currency)
                    .Select(g => new { Currency = g.Key, Amount = g.Sum(d => d.Amount) })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .GroupBy(r => r.Currency.Trim())
                .ToDictionary(g => g.Key, g => Math.Round(g.Sum(r => r.Amount), 2));
            var totalRevenue = revenueByCurrency.GetValueOrDefault(currency);

            var totalCogs = await db.Database
                .SqlQuery<decimal?>($"""
                    select sum(bmc.total_cost) as "Value"
                    from public.batch_material_consumptions bmc
                    join public.batches b on b.id = bmc.batch_id
                    join public.inventory_transactions t
                      on t.id = bmc.inventory_transaction_id and t.organization_id = bmc.organization_id
                    where bmc.organization_id = {orgId} and b.status = 'completed' and t.currency = {currency}
                      and ({allowed}::uuid[] is null or b.facility_id = any({allowed}::uuid[]))
                      and ({start}::timestamptz is null or b.completed_at >= {start}::timestamptz)
                      and ({end}::timestamptz is null or b.completed_at < {end}::timestamptz)
                    """)
                .SingleAsync(cancellationToken)
                .ConfigureAwait(false);

            decimal? grossProfit = totalCogs.HasValue ? totalRevenue - totalCogs.Value : null;

            return Results.Ok(new
            {
                rows,
                filters = filter.Echo(facilityNames),
                kpis = new
                {
                    totalRevenue = Math.Round(totalRevenue, 2),
                    totalCogs = totalCogs is { } c ? Math.Round(c, 2) : (decimal?)null,
                    grossProfit = grossProfit is { } p ? Math.Round(p, 2) : (decimal?)null,
                    grossMarginPercent = grossProfit.HasValue && totalRevenue > 0 ? Math.Round(grossProfit.Value / totalRevenue * 100m, 1) : (decimal?)null,
                    avgRevenuePerTray = AverageOrNull(rows.Select(r => r.WholesaleRevenuePerTray), 2),
                    currency,
                    revenueByCurrency,
                    excludedCurrencies = revenueByCurrency.Keys.Where(k => k != currency).Order().ToArray(),
                },
            });
        })
        .WithName("GetEconomicsReport")
        .RequirePermission("analytics:view");

        // Packs delivered per product (Crops "Most sold"). Delivery-fee lines are skipped.
        group.MapGet("/product-sales", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            Guid? facilityId,
            [FromQuery(Name = "from")] DateOnly? fromDate,
            [FromQuery(Name = "to")] DateOnly? toDate,
            DateOnly? startDate,
            DateOnly? endDate,
            CancellationToken cancellationToken) =>
        {
            var (filter, error) = await ResolveFilterAsync(http, db, facilityId, fromDate ?? startDate, toDate ?? endDate, cancellationToken).ConfigureAwait(false);
            if (filter is null)
            {
                return error!;
            }

            var allowed = filter.AllowedFacilities;
            var fromDay = filter.From;
            var toDay = filter.To;
            var query =
                from l in db.SalesOrderLines.AsNoTracking()
                join o in db.SalesOrders.AsNoTracking() on l.SalesOrderId equals o.Id
                join p in db.Products.AsNoTracking() on l.ProductId equals p.Id
                where o.Status == SalesOrderStatus.Delivered
                    && l.LineKind == SalesOrderLineKinds.Product
                    && ((o.ActualDeliveryDate >= fromDay && o.ActualDeliveryDate <= toDay)
                        || (o.ActualDeliveryDate == null && o.TargetDeliveryDate >= fromDay && o.TargetDeliveryDate <= toDay))
                select new
                {
                    p.Id,
                    p.Name,
                    p.ProductType,
                    p.CropVarietyId,
                    Packs = l.QuantityFulfilled > 0 ? l.QuantityFulfilled : l.QuantityOrdered,
                    o.FacilityId,
                };
            if (allowed is not null)
            {
                query = query.Where(row => allowed.Contains(row.FacilityId));
            }

            var grouped = await query
                .GroupBy(row => new { row.Id, row.Name, row.ProductType, row.CropVarietyId })
                .Select(g => new
                {
                    g.Key.Id,
                    g.Key.Name,
                    g.Key.ProductType,
                    g.Key.CropVarietyId,
                    Packs = g.Sum(row => row.Packs),
                })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var facilityNames = await FacilityNamesAsync(db, cancellationToken).ConfigureAwait(false);
            var rows = grouped
                .Select(g => new ProductSalesRowDto(
                    g.Id,
                    g.Name,
                    PgEnum.Label(g.ProductType),
                    g.CropVarietyId,
                    g.Packs))
                .OrderByDescending(r => r.Packs)
                .ThenBy(r => r.ProductName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Results.Ok(new
            {
                rows,
                filters = filter.Echo(facilityNames),
            });
        })
        .WithName("GetProductSalesReport")
        .RequirePermission("analytics:view");

        // Inventory usage from the transaction ledger (quantities in each item's base unit).
        group.MapGet("/inventory-usage", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            Guid? facilityId,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (facilityId is { } requested && !scope.Allows(requested))
            {
                return FacilityAccess.Denied();
            }

            Guid[]? allowed = facilityId is { } only ? [only] : scope.AllFacilities ? null : scope.FacilityIds;
            var orgId = tenant.FarmId.Value;
            var currency = await OrganizationCurrencyAsync(db, cancellationToken).ConfigureAwait(false);
            var rows = await db.Database
                .SqlQuery<InventoryUsageRow>($"""
                    select coalesce(consumable_item_id, seed_lot_id) as "ItemId",
                           currency::text as "Currency",
                           coalesce(sum(-quantity_delta) filter (
                               where transaction_type = 'batch_consumption' and quantity_delta < 0
                                 and transacted_at >= now() - interval '28 days'), 0) as "Consumed28Days",
                           coalesce(sum(-quantity_delta * unit_cost) filter (
                               where transaction_type = 'spoilage_waste' and quantity_delta < 0), 0) as "WasteValue30Days"
                    from public.inventory_transactions
                    where organization_id = {orgId}
                      and ({allowed}::uuid[] is null or facility_id = any({allowed}::uuid[]))
                      and transacted_at >= now() - interval '30 days'
                      and coalesce(consumable_item_id, seed_lot_id) is not null
                    group by 1, 2
                    """)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(rows.GroupBy(r => r.ItemId).Select(g =>
            {
                var wasteByCurrency = g
                    .Where(r => r.WasteValue30Days != 0 && r.Currency is not null)
                    .GroupBy(r => r.Currency!.Trim())
                    .ToDictionary(c => c.Key, c => Math.Round(c.Sum(r => r.WasteValue30Days), 2));
                return new
                {
                    itemId = g.Key,
                    weeklyConsumption = Math.Round(g.Sum(r => r.Consumed28Days) / 4m, 2),
                    wasteValue30Days = wasteByCurrency.GetValueOrDefault(currency),
                    currency,
                    wasteValueByCurrency = wasteByCurrency,
                };
            }));
        })
        .WithName("GetInventoryUsageReport")
        .RequirePermission("analytics:view", "inventory:view");

        // 4. Capacity Utilization Report
        group.MapGet("/capacity", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            Guid? facilityId,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (facilityId is { } requested && !scope.Allows(requested))
            {
                return FacilityAccess.Denied();
            }

            Guid[]? allowed = facilityId is { } only ? [only] : scope.AllFacilities ? null : scope.FacilityIds;
            var orgId = tenant.FarmId.Value;
            var facilities = await db.Database
                .SqlQuery<FacilityCapacity>($"""
                    select f.id as "Id",
                           f.name as "Name",
                           coalesce((select sum(s.tray_capacity) from public.shelves s
                                     where s.facility_id = f.id and s.is_active), 0)::int as "Capacity",
                           coalesce((select sum(coalesce(b.tray_count_started, b.tray_count_planned)) from public.batches b
                                     where b.facility_id = f.id and b.status in ('germinating', 'growing', 'harvesting')), 0)::int as "Occupied",
                           (select count(*) from public.batches b
                            where b.facility_id = f.id and b.status in ('planned', 'soaking', 'germinating', 'growing', 'harvesting'))::int as "ActiveBatches",
                           coalesce((select sum(h.trays_harvested) from public.harvest_logs h
                                     where h.facility_id = f.id and h.harvested_at >= now() - interval '30 days'), 0)::int as "TraysHarvested30Days",
                           (select avg(z.target_temp_celsius) from public.facility_zones z where z.facility_id = f.id and z.is_active) as "TargetTemp",
                           (select avg(z.target_humidity_percent) from public.facility_zones z where z.facility_id = f.id and z.is_active) as "TargetHumidity"
                    from public.facilities f
                    where f.organization_id = {orgId} and f.is_active
                      and ({allowed}::uuid[] is null or f.id = any({allowed}::uuid[]))
                    order by f.name
                    """)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var rows = facilities.Select((f, i) =>
            {
                decimal? utilization = f.Capacity > 0 ? Math.Round(f.Occupied * 100m / f.Capacity, 1) : null;
                return new CapacityReportRowDto(
                    $"CAP-{i + 1:D2}",
                    f.Name,
                    f.Name,
                    f.Capacity,
                    f.Occupied,
                    utilization,
                    f.Capacity > 0 ? Math.Round((decimal)f.TraysHarvested30Days / f.Capacity, 2) : null,
                    f.TargetTemp is { } temp ? $"{temp:0.#} °C" : null,
                    f.TargetHumidity is { } humidity ? $"{humidity:0.#}%" : null,
                    utilization switch
                    {
                        null => "No shelf capacity configured",
                        >= 88m => "Near Capacity",
                        >= 40m => "Optimal",
                        _ => "Underutilized",
                    },
                    f.Id);
            }).ToList();

            var totalCapacity = facilities.Sum(f => f.Capacity);
            var totalOccupied = facilities.Sum(f => f.Occupied);

            return Results.Ok(new
            {
                rows,
                kpis = new
                {
                    totalCapacitySlots = totalCapacity,
                    totalOccupiedSlots = totalOccupied,
                    overallUtilizationPercent = totalCapacity > 0 ? Math.Round(totalOccupied * 100m / totalCapacity, 1) : (decimal?)null,
                    activeBatchesCount = facilities.Sum(f => f.ActiveBatches),
                },
            });
        })
        .WithName("GetCapacityReport")
        .RequirePermission("analytics:view");

        // 5. Traceability: order -> packaged lot -> harvest -> batch -> seed lot
        group.MapGet("/traceability", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            string? search,
            Guid? facilityId,
            [FromQuery(Name = "from")] DateOnly? fromDate,
            [FromQuery(Name = "to")] DateOnly? toDate,
            DateOnly? startDate,
            DateOnly? endDate,
            CancellationToken cancellationToken) =>
        {
            var (filter, error) = await ResolveFilterAsync(http, db, facilityId, fromDate ?? startDate, toDate ?? endDate, cancellationToken).ConfigureAwait(false);
            if (filter is null)
            {
                return error!;
            }

            var orgId = tenant.FarmId.Value;
            var allowed = filter.AllowedFacilities;
            var start = filter.Range.Start;
            var end = filter.Range.EndExclusive;
            var pattern = EndpointHelpers.ContainsPattern(search);

            var links = await db.Database
                .SqlQuery<TraceLink>($"""
                    with links as (
                        select a.packaged_stock_id, a.sales_order_id
                        from public.sales_order_allocations a
                        where a.organization_id = {orgId} and a.packaged_stock_id is not null
                        union
                        select t.packaged_stock_id, t.sales_order_id
                        from public.packaged_stock_transactions t
                        where t.organization_id = {orgId} and t.sales_order_id is not null and t.transaction_type = 'order_fulfillment'
                    )
                    select o.order_number as "OrderNumber",
                           c.name as "CustomerName",
                           h.harvested_at as "HarvestedAt",
                           b.batch_number as "BatchNumber",
                           b.recipe_name as "CropName",
                           ps.package_lot_number as "PackageLotNumber",
                           (select string_agg(distinct sl.lot_number, ', ')
                            from public.batch_material_consumptions bmc
                            join public.seed_lots sl on sl.id = bmc.seed_lot_id
                            where bmc.batch_id = b.id) as "SeedLots",
                           m.display_name as "Technician",
                           o.facility_id as "FacilityId",
                           f.name as "FacilityName",
                           o.target_delivery_date as "TargetDeliveryDate"
                    from links l
                    join public.packaged_stock ps on ps.id = l.packaged_stock_id and ps.organization_id = {orgId}
                    join public.sales_orders o on o.id = l.sales_order_id and o.organization_id = {orgId}
                    join public.customers c on c.id = o.customer_id
                    left join public.facilities f on f.id = o.facility_id
                    left join public.harvest_logs h on h.id = ps.primary_harvest_log_id
                    left join public.batches b on b.id = h.batch_id
                    left join public.organization_memberships m on m.organization_id = {orgId} and m.user_id = h.harvested_by_user_id
                    where ({allowed}::uuid[] is null or o.facility_id = any({allowed}::uuid[]))
                      and ({start}::timestamptz is null or h.harvested_at >= {start}::timestamptz)
                      and ({end}::timestamptz is null or h.harvested_at < {end}::timestamptz)
                      and ({pattern}::text is null
                       or o.order_number ilike {pattern} or c.name ilike {pattern} or b.batch_number ilike {pattern}
                       or b.recipe_name ilike {pattern} or ps.package_lot_number ilike {pattern})
                    order by o.target_delivery_date desc, o.created_at desc, o.id
                    limit 200
                    """)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var rows = links.Select((l, i) => new TraceabilityReportRowDto(
                $"TRC-{i + 1:D2}",
                l.OrderNumber,
                l.CustomerName,
                filter.LocalDate(l.HarvestedAt),
                l.BatchNumber,
                l.CropName,
                null,
                l.SeedLots,
                l.Technician,
                null,
                l.PackageLotNumber,
                l.FacilityId,
                l.FacilityName,
                l.TargetDeliveryDate?.ToString("yyyy-MM-dd"))).ToList();

            return Results.Ok(new
            {
                rows,
                kpis = new
                {
                    totalTracedBatches = rows.Where(r => r.BatchId is not null).Select(r => r.BatchId).Distinct().Count(),
                    verifiedSafetyPassRate = (decimal?)null,
                },
            });
        })
        .WithName("GetTraceabilityReport")
        .RequirePermission("audit:traceability_view");

        return app;
    }

    private static async Task<(ReportFilter? Filter, IResult? Error)> ResolveFilterAsync(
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
            if (!scope.Allows(id))
            {
                return (null, FacilityAccess.Denied());
            }

            var facility = await db.Facilities.AsNoTracking()
                .Where(x => x.Id == id)
                .Select(x => new { x.Timezone })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (facility is null)
            {
                return (null, EndpointHelpers.Invalid(nameof(facilityId), "Facility not found."));
            }

            timeZone = facility.Timezone;
        }

        timeZone ??= await db.Organizations.AsNoTracking()
            .Select(o => o.Timezone)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var (fromDay, toDay, rangeError) = ReportDates.Resolve(from, to, FarmCalendar.Today(timeZone));
        if (rangeError is not null)
        {
            return (null, rangeError);
        }

        Guid[]? allowed = facilityId is { } only ? [only] : scope.AllFacilities ? null : scope.FacilityIds;
        return (new ReportFilter(facilityId, allowed, timeZone, fromDay, toDay, ReportWindow.ToUtcRange(fromDay, toDay, timeZone)), null);
    }

    private static decimal? AverageOrNull(IEnumerable<decimal?> values, int decimals)
    {
        var present = values.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return present.Count > 0 ? Math.Round(present.Average(), decimals) : null;
    }

    private static async Task<string> OrganizationCurrencyAsync(MicroFarmDbContext db, CancellationToken cancellationToken) =>
        (await db.Organizations.AsNoTracking().Select(o => o.Currency).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false))?.Trim() ?? "USD";

    private static async Task<Dictionary<Guid, string>> FacilityNamesAsync(MicroFarmDbContext db, CancellationToken cancellationToken) =>
        await db.Facilities.AsNoTracking().ToDictionaryAsync(f => f.Id, f => f.Name, cancellationToken).ConfigureAwait(false);

    private static async Task<Dictionary<Guid, (string Crop, string Variety, string Category)>> VarietyNamesAsync(
        MicroFarmDbContext db,
        IEnumerable<Guid> varietyIds,
        CancellationToken cancellationToken)
    {
        var ids = varietyIds.Distinct().ToList();
        var rows = await (
            from v in db.CropVarieties.AsNoTracking()
            join c in db.Crops.AsNoTracking() on v.CropId equals c.Id
            where ids.Contains(v.Id)
            select new { v.Id, Crop = c.Name, Variety = v.Name, c.CropCategory })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => r.Id, r => (r.Crop, r.Variety, PgEnum.Label(r.CropCategory)));
    }

    private sealed record ReportFilter(
        Guid? FacilityId,
        Guid[]? AllowedFacilities,
        string? TimeZone,
        DateOnly From,
        DateOnly To,
        ReportRange Range)
    {
        public DateTimeOffset Start => Range.Start!.Value;

        public DateTimeOffset EndExclusive => Range.EndExclusive!.Value;

        public string? LocalDate(DateTimeOffset? instant) =>
            instant is { } value ? ReportWindow.LocalDate(value, TimeZone).ToString("yyyy-MM-dd") : null;

        public object Echo(IReadOnlyDictionary<Guid, string> facilityNames) => new
        {
            facilityId = FacilityId,
            facilityName = FacilityId is { } id ? facilityNames.GetValueOrDefault(id) : null,
            from = From,
            to = To,
            timeZone = TimeZone,
        };
    }

    private sealed class YieldGroup
    {
        public Guid FacilityId { get; set; }

        public Guid VarietyId { get; set; }

        public int? TraysCut { get; set; }

        public decimal? BiomassGrams { get; set; }

        public decimal? AvgTargetGrams { get; set; }

        public decimal? AvgSeedDensityGrams { get; set; }

        public double? AvgCycleDays { get; set; }

        public decimal? AvgPlannedCycleDays { get; set; }

        public DateTimeOffset? LastHarvestAt { get; set; }

        public DateTimeOffset? FirstHarvestAt { get; set; }

        public decimal GrossGrams { get; set; }

        public decimal WasteGrams { get; set; }

        public int TraysStarted { get; set; }

        public int TraysHarvestedOfStarted { get; set; }
    }

    private sealed class LossTotals
    {
        public string? Currency { get; set; }

        public decimal? Amount { get; set; }
    }

    private sealed class BatchMaterials
    {
        public Guid BatchId { get; set; }

        public string Currency { get; set; } = string.Empty;

        public string? SeedLots { get; set; }

        public decimal? MaterialCost { get; set; }
    }

    private sealed class InventoryUsageRow
    {
        public Guid ItemId { get; set; }

        public string? Currency { get; set; }

        public decimal Consumed28Days { get; set; }

        public decimal WasteValue30Days { get; set; }
    }

    private sealed class CropMaterialCost
    {
        public Guid? VarietyId { get; set; }

        public decimal? Cost { get; set; }

        public int Trays { get; set; }
    }

    private sealed class FacilityCapacity
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int Capacity { get; set; }

        public int Occupied { get; set; }

        public int ActiveBatches { get; set; }

        public int TraysHarvested30Days { get; set; }

        public decimal? TargetTemp { get; set; }

        public decimal? TargetHumidity { get; set; }
    }

    private sealed class TraceLink
    {
        public string OrderNumber { get; set; } = string.Empty;

        public string CustomerName { get; set; } = string.Empty;

        public DateTimeOffset? HarvestedAt { get; set; }

        public string? BatchNumber { get; set; }

        public string? CropName { get; set; }

        public string PackageLotNumber { get; set; } = string.Empty;

        public string? SeedLots { get; set; }

        public string? Technician { get; set; }

        public Guid? FacilityId { get; set; }

        public string? FacilityName { get; set; }

        public DateOnly? TargetDeliveryDate { get; set; }
    }
}

public sealed record ReportRange(DateTimeOffset? Start, DateTimeOffset? EndExclusive);

/// <summary>
/// Report periods are always bounded: a missing end is today, a missing start
/// is <see cref="DefaultDays"/> days back from the end, and a period may span
/// at most <see cref="MaxDays"/> days (inclusive).
/// </summary>
public static class ReportDates
{
    public const int DefaultDays = 90;
    public const int MaxDays = 366;

    public static (DateOnly From, DateOnly To, IResult? Error) Resolve(DateOnly? from, DateOnly? to, DateOnly today)
    {
        var end = to ?? (from is { } f && f > today ? f : today);
        var start = from ?? end.AddDays(-(DefaultDays - 1));
        if (start > end)
        {
            return (start, end, EndpointHelpers.Invalid("from", "The from date cannot be after the to date."));
        }

        if (end.DayNumber - start.DayNumber + 1 > MaxDays)
        {
            return (start, end, EndpointHelpers.Invalid("from", $"A report period can span at most {MaxDays} days."));
        }

        return (start, end, null);
    }
}

/// <summary>Turns farm-local report dates into UTC instants: [start of from, start of the day after to).</summary>
public static class ReportWindow
{
    public static ReportRange ToUtcRange(DateOnly? from, DateOnly? to, string? timeZoneId)
    {
        var zone = Zone(timeZoneId);
        return new ReportRange(
            from is { } f ? StartOfDay(f, zone) : null,
            to is { } t ? StartOfDay(t.AddDays(1), zone) : null);
    }

    public static DateOnly LocalDate(DateTimeOffset instant, string? timeZoneId)
    {
        var local = Instant.FromDateTimeOffset(instant).InZone(Zone(timeZoneId)).Date;
        return new DateOnly(local.Year, local.Month, local.Day);
    }

    private static DateTimeOffset StartOfDay(DateOnly day, DateTimeZone zone) =>
        zone.AtStartOfDay(new LocalDate(day.Year, day.Month, day.Day)).ToDateTimeOffset().ToUniversalTime();

    private static DateTimeZone Zone(string? timeZoneId) => FarmClock.ResolveZone(timeZoneId);
}

public sealed record YieldReportRowDto(
    string Id,
    string CropName,
    string Variety,
    string Category,
    int TraysCut,
    decimal TotalBiomassKg,
    decimal AvgYieldGrams,
    decimal? RecipeTargetGrams,
    decimal? VariancePercent,
    decimal? SeedConversionRatio,
    int? CycleDaysActual,
    int CycleDaysPlanned,
    decimal? CullRatePercent,
    decimal? TraySuccessPercent,
    Guid FacilityId,
    string FacilityName,
    string? HarvestDate,
    string? FirstHarvestDate);

public sealed record LossReportRowDto(
    string Id,
    string FailureCause,
    string Category,
    int? TraysLost,
    decimal? WasteGrams,
    decimal? PercentageOfLoss,
    string? CorrelatedSeedLot,
    string PrimaryCropAffected,
    decimal? FinancialLossUsd,
    string? CorrectiveAction,
    string? RecordedDate,
    Guid? FacilityId,
    string? FacilityName,
    string? Currency);

public sealed record ProductSalesRowDto(
    Guid ProductId,
    string ProductName,
    string ProductType,
    Guid? CropVarietyId,
    int Packs);

public sealed record EconomicsReportRowDto(
    string Id,
    string CropName,
    decimal? SeedCostPerTray,
    decimal? SubstrateCostPerTray,
    decimal? PackagingCostPerTray,
    decimal? SanitationCostPerTray,
    decimal? TotalBomCogsPerTray,
    decimal? WholesaleRevenuePerTray,
    decimal? NetContributionPerTray,
    decimal? GrossMarginPercent,
    int TraysHarvested,
    decimal? AvgYieldPerTrayGrams,
    decimal? CostPerGram,
    string Category,
    Guid? FacilityId,
    string? FacilityName,
    string Currency);

public sealed record CapacityReportRowDto(
    string Id,
    string RoomName,
    string HubFacility,
    int TotalSlots,
    int OccupiedSlots,
    decimal? UtilizationRatePercent,
    decimal? TurnaroundCyclesPerMonth,
    string? OptimalTemperature,
    string? OptimalHumidity,
    string Status,
    Guid FacilityId);

public sealed record TraceabilityReportRowDto(
    string Id,
    string OrderId,
    string CustomerName,
    string? HarvestDate,
    string? BatchId,
    string? CropName,
    string? RackLocation,
    string? SeedLotCertificate,
    string? Technician,
    string? SafetyStatus,
    string PackageLotNumber,
    Guid? FacilityId,
    string? FacilityName,
    string? TargetDeliveryDate);
