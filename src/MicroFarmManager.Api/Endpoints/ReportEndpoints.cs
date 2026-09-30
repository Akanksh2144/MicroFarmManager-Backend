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
    public static IEndpointRouteBuilder MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/reports").RequireAuthorization().RequireActiveMember();

        // 1. Agronomic Yield Report
        group.MapGet("/yield", async (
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

            var batchesQuery = db.Batches.AsNoTracking().Where(b => b.ActualHarvestAt != null && b.CropVarietyId != null);
            if (filter.AllowedFacilities is { } allowed)
            {
                batchesQuery = batchesQuery.Where(b => allowed.Contains(b.FacilityId));
            }

            if (filter.Range.Start is { } start)
            {
                batchesQuery = batchesQuery.Where(b => b.ActualHarvestAt >= start);
            }

            if (filter.Range.EndExclusive is { } end)
            {
                batchesQuery = batchesQuery.Where(b => b.ActualHarvestAt < end);
            }

            var batches = await batchesQuery
                .OrderByDescending(b => b.ActualHarvestAt)
                .Take(500)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var batchIds = batches.Select(b => b.Id).ToList();
            var harvestByBatch = await db.HarvestLogs
                .AsNoTracking()
                .Where(h => batchIds.Contains(h.BatchId))
                .GroupBy(h => h.BatchId)
                .Select(g => new
                {
                    BatchId = g.Key,
                    Trays = g.Sum(h => h.TraysHarvested),
                    Grams = g.Sum(h => h.NetYieldGrams ?? (h.GrossYieldGrams - h.CullWasteGrams)),
                    Gross = g.Sum(h => h.GrossYieldGrams),
                    Waste = g.Sum(h => h.CullWasteGrams),
                })
                .ToDictionaryAsync(x => x.BatchId, cancellationToken)
                .ConfigureAwait(false);

            var names = await VarietyNamesAsync(db, batches.Select(b => b.CropVarietyId!.Value), cancellationToken).ConfigureAwait(false);
            var facilityNames = await FacilityNamesAsync(db, cancellationToken).ConfigureAwait(false);

            var rows = new List<YieldReportRowDto>();
            var totalTraysCut = 0;
            var totalBiomassGrams = 0m;

            foreach (var g in batches.GroupBy(b => (b.FacilityId, VarietyId: b.CropVarietyId!.Value)).OrderBy(g => g.Key.FacilityId))
            {
                if (!names.TryGetValue(g.Key.VarietyId, out var name))
                {
                    continue;
                }

                // Only batches with a recorded harvest contribute yield.
                var measured = g
                    .Select(b => harvestByBatch.TryGetValue(b.Id, out var h)
                        ? (Batch: b, Trays: h.Trays, Grams: h.Grams)
                        : b.ActualYieldTotalGrams is { } actual
                            ? (Batch: b, Trays: b.TrayCountStarted ?? b.TrayCountPlanned, Grams: actual)
                            : (Batch: b, Trays: 0, Grams: 0m))
                    .Where(m => m.Trays > 0)
                    .ToList();

                if (measured.Count == 0)
                {
                    continue;
                }

                var traysCut = measured.Sum(m => m.Trays);
                var biomassGrams = measured.Sum(m => m.Grams);
                var avgYieldGrams = Math.Round(biomassGrams / traysCut, 1);

                var targets = measured.Where(m => m.Batch.ExpectedYieldPerTrayGrams > 0).Select(m => m.Batch.ExpectedYieldPerTrayGrams).ToList();
                decimal? avgTarget = targets.Count > 0 ? Math.Round(targets.Average(), 1) : null;
                decimal? variance = avgTarget is > 0 ? Math.Round((avgYieldGrams - avgTarget.Value) / avgTarget.Value * 100m, 1) : null;

                var densities = measured.Where(m => m.Batch.SeedDensityGrams > 0).Select(m => m.Batch.SeedDensityGrams).ToList();
                decimal? seedConversion = densities.Count > 0 ? Math.Round(avgYieldGrams / densities.Average(), 2) : null;

                var actualCycles = measured
                    .Where(m => m.Batch.ActualSowAt.HasValue)
                    .Select(m => (m.Batch.ActualHarvestAt!.Value - m.Batch.ActualSowAt!.Value).TotalDays)
                    .ToList();
                int? cycleActual = actualCycles.Count > 0 ? (int)Math.Round(actualCycles.Average()) : null;
                var cyclePlanned = (int)Math.Round(measured.Average(m => m.Batch.GerminationDays + m.Batch.LightDays));

                var logged = g.Where(b => harvestByBatch.ContainsKey(b.Id)).Select(b => (Batch: b, Harvest: harvestByBatch[b.Id])).ToList();
                var grossGrams = logged.Sum(l => l.Harvest.Gross);
                decimal? cullRate = grossGrams > 0 ? Math.Round(logged.Sum(l => l.Harvest.Waste) / grossGrams * 100m, 1) : null;
                var started = logged.Where(l => l.Batch.TrayCountStarted > 0).ToList();
                var traysStarted = started.Sum(l => l.Batch.TrayCountStarted!.Value);
                decimal? traySuccess = traysStarted > 0
                    ? Math.Min(100m, Math.Round(started.Sum(l => (decimal)l.Harvest.Trays) / traysStarted * 100m, 1))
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
                    g.Key.FacilityId,
                    facilityNames.GetValueOrDefault(g.Key.FacilityId, string.Empty),
                    filter.LocalDate(measured.Max(m => m.Batch.ActualHarvestAt)),
                    filter.LocalDate(measured.Min(m => m.Batch.ActualHarvestAt))));
            }

            return Results.Ok(new
            {
                rows,
                filters = filter.Echo(facilityNames),
                kpis = new
                {
                    totalTrays = totalTraysCut,
                    totalBiomassKg = Math.Round(totalBiomassGrams / 1000m, 2),
                    avgYieldGrams = totalTraysCut > 0 ? Math.Round(totalBiomassGrams / totalTraysCut, 1) : (decimal?)null,
                    avgVariancePercent = AverageOrNull(rows.Select(r => r.VariancePercent), 1),
                    avgSeedConversionRatio = AverageOrNull(rows.Select(r => r.SeedConversionRatio), 2),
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
            var start = filter.Range.Start;
            var end = filter.Range.EndExclusive;
            var allowed = filter.AllowedFacilities;

            var terminatedQuery = db.Batches.AsNoTracking().Where(b => b.Status == BatchStatus.Terminated);
            if (allowed is not null)
            {
                terminatedQuery = terminatedQuery.Where(b => allowed.Contains(b.FacilityId));
            }

            if (start is { } s)
            {
                terminatedQuery = terminatedQuery.Where(b => (b.CompletedAt ?? b.UpdatedAt) >= s);
            }

            if (end is { } e)
            {
                terminatedQuery = terminatedQuery.Where(b => (b.CompletedAt ?? b.UpdatedAt) < e);
            }

            var terminated = await terminatedQuery
                .OrderByDescending(b => b.CompletedAt ?? b.UpdatedAt)
                .Take(200)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var cullQuery =
                from h in db.HarvestLogs.AsNoTracking()
                join b in db.Batches.AsNoTracking() on h.BatchId equals b.Id
                where h.CullWasteGrams > 0
                select new { h.BatchId, h.HarvestLotNumber, h.CullWasteGrams, h.HarvestedAt, b.RecipeName, b.FacilityId };
            if (allowed is not null)
            {
                cullQuery = cullQuery.Where(c => allowed.Contains(c.FacilityId));
            }

            if (start is { } cs)
            {
                cullQuery = cullQuery.Where(c => c.HarvestedAt >= cs);
            }

            if (end is { } ce)
            {
                cullQuery = cullQuery.Where(c => c.HarvestedAt < ce);
            }

            var culls = await cullQuery
                .OrderByDescending(c => c.HarvestedAt)
                .Take(200)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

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
            var terminatedTrays = 0;
            var lossByCurrency = new Dictionary<string, decimal>(StringComparer.Ordinal);

            foreach (var b in terminated)
            {
                var trays = b.TrayCountStarted ?? b.TrayCountPlanned;
                materials.TryGetValue(b.Id, out var used);
                terminatedTrays += trays;
                foreach (var (currency, cost) in used?.Costs ?? new Dictionary<string, decimal>())
                {
                    lossByCurrency[currency] = lossByCurrency.GetValueOrDefault(currency) + cost;
                }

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

            var closedQuery = db.Batches.AsNoTracking()
                .Where(b => b.Status == BatchStatus.Completed || b.Status == BatchStatus.Terminated);
            if (allowed is not null)
            {
                closedQuery = closedQuery.Where(b => allowed.Contains(b.FacilityId));
            }

            if (start is { } rs)
            {
                closedQuery = closedQuery.Where(b => (b.CompletedAt ?? b.UpdatedAt) >= rs);
            }

            if (end is { } re)
            {
                closedQuery = closedQuery.Where(b => (b.CompletedAt ?? b.UpdatedAt) < re);
            }

            var closedTrays = await closedQuery
                .SumAsync(b => (int?)(b.TrayCountStarted ?? b.TrayCountPlanned), cancellationToken)
                .ConfigureAwait(false) ?? 0;
            var allTerminatedTrays = await closedQuery
                .Where(b => b.Status == BatchStatus.Terminated)
                .SumAsync(b => (int?)(b.TrayCountStarted ?? b.TrayCountPlanned), cancellationToken)
                .ConfigureAwait(false) ?? 0;

            var organizationCurrency = await OrganizationCurrencyAsync(db, cancellationToken).ConfigureAwait(false);
            decimal? singleCurrencyLoss = lossByCurrency.Count == 1 ? Math.Round(lossByCurrency.Single().Value, 2) : null;

            return Results.Ok(new
            {
                rows,
                filters = filter.Echo(facilityNames),
                kpis = new
                {
                    totalTraysLost = terminatedTrays,
                    totalCullWasteKg = Math.Round(culls.Sum(c => c.CullWasteGrams) / 1000m, 2),
                    totalFinancialLoss = singleCurrencyLoss,
                    totalFinancialLossUsd = singleCurrencyLoss,
                    financialLossByCurrency = lossByCurrency.ToDictionary(p => p.Key, p => Math.Round(p.Value, 2)),
                    currency = lossByCurrency.Count == 1 ? lossByCurrency.Single().Key : organizationCurrency,
                    primaryLossCause = rows
                        .Where(r => r.TraysLost.HasValue)
                        .GroupBy(r => r.FailureCause)
                        .OrderByDescending(g => g.Sum(r => r.TraysLost))
                        .Select(g => g.Key)
                        .FirstOrDefault(),
                    lossRatePercent = closedTrays > 0 ? Math.Round(allTerminatedTrays * 100m / closedTrays, 1) : (decimal?)null,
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

            var deliveredQuery =
                from l in db.SalesOrderLines.AsNoTracking()
                join o in db.SalesOrders.AsNoTracking() on l.SalesOrderId equals o.Id
                where o.Status == SalesOrderStatus.Delivered
                select new { o.Currency, o.FacilityId, o.ActualDeliveryDate, o.TargetDeliveryDate, Amount = l.LineTotal ?? l.QuantityFulfilled * l.UnitPrice };
            if (allowed is not null)
            {
                deliveredQuery = deliveredQuery.Where(d => allowed.Contains(d.FacilityId));
            }

            if (filter.From is { } fromDay)
            {
                deliveredQuery = deliveredQuery.Where(d => (d.ActualDeliveryDate ?? d.TargetDeliveryDate) >= fromDay);
            }

            if (filter.To is { } toDay)
            {
                deliveredQuery = deliveredQuery.Where(d => (d.ActualDeliveryDate ?? d.TargetDeliveryDate) <= toDay);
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

        // Inventory usage from the transaction ledger (quantities in each item's base unit).
        group.MapGet("/inventory-usage", async (
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var rows = await db.Database
                .SqlQuery<InventoryUsageRow>($"""
                    select coalesce(consumable_item_id, seed_lot_id) as "ItemId",
                           coalesce(sum(-quantity_delta) filter (
                               where transaction_type = 'batch_consumption' and quantity_delta < 0
                                 and transacted_at >= now() - interval '28 days'), 0) as "Consumed28Days",
                           coalesce(sum(-quantity_delta * unit_cost) filter (
                               where transaction_type = 'spoilage_waste' and quantity_delta < 0), 0) as "WasteValue30Days"
                    from public.inventory_transactions
                    where organization_id = {orgId}
                      and transacted_at >= now() - interval '30 days'
                      and coalesce(consumable_item_id, seed_lot_id) is not null
                    group by 1
                    """)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(rows.Select(r => new
            {
                itemId = r.ItemId,
                weeklyConsumption = Math.Round(r.Consumed28Days / 4m, 2),
                wasteValue30Days = Math.Round(r.WasteValue30Days, 2),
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
            var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
            var pattern = term is null ? null : $"%{term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";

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
                    order by o.target_delivery_date desc, o.order_number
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

        Guid[]? allowed = facilityId is { } only ? [only] : scope.AllFacilities ? null : scope.FacilityIds;
        return (new ReportFilter(facilityId, allowed, timeZone, from, to, ReportWindow.ToUtcRange(from, to, timeZone)), null);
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
        DateOnly? From,
        DateOnly? To,
        ReportRange Range)
    {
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

    private static DateTimeZone Zone(string? timeZoneId) =>
        (string.IsNullOrWhiteSpace(timeZoneId) ? null : DateTimeZoneProviders.Tzdb.GetZoneOrNull(timeZoneId.Trim()))
        ?? DateTimeZone.Utc;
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
