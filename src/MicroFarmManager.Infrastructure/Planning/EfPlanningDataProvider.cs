using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Application.Planning;
using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Infrastructure.Planning;

/// <summary>
/// Reads stored products, pending sales order demand, and currently growing
/// batches from the database to build the deterministic PlanningRequest.
///
/// Unit handling: sales order lines are ordered in product units. Demand is
/// converted to planner grams through the product's net weight (blends split
/// across varieties by recipe percentage, live trays stay as whole trays) via
/// the shared <see cref="ProductDemandConverter"/>. Lines whose product
/// cannot be mapped produce a provider warning instead of silently planning
/// the wrong quantity.
///
/// Supply handling: an active batch's expected yield is reduced by demand
/// that is already allocated to order lines, so yield grown for someone else
/// is never counted as free supply for new demand.
/// Tenant isolation is enforced automatically by MicroFarmDbContext query filters.
/// </summary>
public sealed class EfPlanningDataProvider(MicroFarmDbContext db) : IPlanningDataProvider
{
    private readonly MicroFarmDbContext _db = db;

    public async Task<PlanningRequest> BuildRequestAsync(
        FarmId farmId,
        Guid? facilityId,
        DateOnly planningDate,
        DateOnly horizonEnd,
        CancellationToken cancellationToken = default)
    {
        // 0. Products, blend components, and the farm time zone
        var products = await _db.Products
            .AsNoTracking()
            .ToDictionaryAsync(product => product.Id, cancellationToken)
            .ConfigureAwait(false);

        var blendProductIds = products.Values
            .Where(product => product.ProductType == ProductType.BlendMixCut)
            .Select(product => product.Id)
            .ToList();

        var itemsByProduct = new Dictionary<Guid, List<ProductRecipeItemRecord>>();
        if (blendProductIds.Count > 0)
        {
            var items = await _db.ProductRecipeItems
                .AsNoTracking()
                .Where(item => blendProductIds.Contains(item.ProductId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var group in items.GroupBy(item => item.ProductId))
            {
                itemsByProduct[group.Key] = group.ToList();
            }
        }

        var farmTimeZone = await _db.Organizations
            .AsNoTracking()
            .Select(organization => organization.Timezone)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var warnings = new List<PlanWarning>();
        var warnedKeys = new HashSet<string>(StringComparer.Ordinal);

        // 1. One active recipe per variety, the same rule the commit uses
        var recipes = await PlanningRecipes.LoadPerVarietyAsync(_db, varietyIds: null, cancellationToken).ConfigureAwait(false);

        var domainRecipes = recipes.Values.Select(r => new CultivationRecipe
        {
            VarietyId = VarietyId.From(r.CropVarietyId!.Value),
            Version = 1,
            SoakHours = r.SoakHours,
            BlackoutDays = (int)Math.Round(r.GerminationDays, MidpointRounding.AwayFromZero),
            LightDays = (int)Math.Round(r.LightDays, MidpointRounding.AwayFromZero),
            DaysToHarvest = (int)Math.Round(r.GerminationDays + r.LightDays, MidpointRounding.AwayFromZero),
            ExpectedSaleableYieldGramsPerTray = r.ExpectedYieldGrams > 0 ? r.ExpectedYieldGrams : 200m,
            SeedGramsPerTray = r.SeedDensityGrams,
        }).ToList();

        // 2. Fetch pending demand from sales orders within the planning horizon
        var orderLines = await (
            from o in _db.SalesOrders.AsNoTracking()
            join l in _db.SalesOrderLines.AsNoTracking() on o.Id equals l.SalesOrderId
            where l.ProductId != null
               && o.TargetDeliveryDate >= planningDate
               && o.TargetDeliveryDate <= horizonEnd
               && (o.Status == SalesOrderStatus.Confirmed || o.Status == SalesOrderStatus.Draft || o.Status == SalesOrderStatus.InPreparation)
               && o.Status != SalesOrderStatus.Cancelled
               && o.FulfillmentStatus != OrderFulfillmentStatus.Fulfilled
               && o.FulfillmentStatus != OrderFulfillmentStatus.Cancelled
               && (facilityId == null || o.FacilityId == facilityId)
            select new
            {
                LineId = l.Id,
                CustomerId = o.CustomerId,
                ProductId = l.ProductId!.Value,
                DeliveryDate = o.TargetDeliveryDate,
                QuantityOrdered = l.QuantityOrdered,
                QuantityAllocated = l.QuantityAllocated,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var demandItems = new List<DemandItem>();
        foreach (var line in orderLines)
        {
            if (!products.TryGetValue(line.ProductId, out var product))
            {
                AddWarningOnce(warnings, warnedKeys,
                    $"missing-product:{line.ProductId}",
                    new PlanWarning(
                        PlanWarningCode.UnplannableProduct,
                        $"Order line {line.LineId} references a product that no longer exists, so its demand is excluded from the plan."));
                continue;
            }

            var unallocated = Math.Max(0, line.QuantityOrdered - line.QuantityAllocated);
            if (unallocated <= 0)
            {
                continue;
            }

            var conversion = ProductDemandConverter.ConvertUnits(product, ItemsFor(product), unallocated);
            AddWarningsOnce(warnings, warnedKeys, $"demand:{product.Id}", conversion.Warnings);

            foreach (var converted in conversion.Demands)
            {
                demandItems.Add(new DemandItem
                {
                    OrderLineId = OrderLineId.From(line.LineId),
                    CustomerId = CustomerId.From(line.CustomerId),
                    VarietyId = VarietyId.From(converted.VarietyId),
                    DeliveryDate = line.DeliveryDate,
                    FulfillmentForm = converted.Form,
                    QuantityGrams = converted.Grams,
                    LiveTrayCount = converted.Form == FulfillmentForm.LiveTray ? converted.Units : 0,
                });
            }
        }

        // 3. Fetch active growing batches, netted against already-allocated demand
        var activeBatches = await _db.Batches
            .AsNoTracking()
            .Where(b => b.CropVarietyId != null
                && (facilityId == null || b.FacilityId == facilityId)
                && (b.Status == BatchStatus.Planned
                    || b.Status == BatchStatus.Soaking
                    || b.Status == BatchStatus.Germinating
                    || b.Status == BatchStatus.Growing))
            .OrderBy(b => b.PlannedHarvestAt)
            .ThenBy(b => b.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Yield already promised to allocated order lines, per variety. All
        // open orders count here, not just the horizon: allocated demand
        // anywhere holds a claim on growing supply.
        var allocatedLines = await (
            from o in _db.SalesOrders.AsNoTracking()
            join l in _db.SalesOrderLines.AsNoTracking() on o.Id equals l.SalesOrderId
            where l.ProductId != null
               && l.QuantityAllocated > 0
               && o.Status != SalesOrderStatus.Cancelled
               && o.FulfillmentStatus != OrderFulfillmentStatus.Fulfilled
               && o.FulfillmentStatus != OrderFulfillmentStatus.Cancelled
               && (facilityId == null || o.FacilityId == facilityId)
            select new
            {
                ProductId = l.ProductId!.Value,
                AllocatedUnits = Math.Min(l.QuantityAllocated, l.QuantityOrdered),
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var promisedGramsByVariety = new Dictionary<Guid, decimal>();
        foreach (var line in allocatedLines)
        {
            if (!products.TryGetValue(line.ProductId, out var product))
            {
                continue;
            }

            var conversion = ProductDemandConverter.ConvertUnits(product, ItemsFor(product), line.AllocatedUnits);
            AddWarningsOnce(warnings, warnedKeys, $"supply:{product.Id}", conversion.Warnings);

            foreach (var converted in conversion.Demands)
            {
                if (converted.Form == FulfillmentForm.LiveTray)
                {
                    // Live-tray demand is planned tray-for-tray; gram supply
                    // ledgers cannot cover it, so it is excluded from netting.
                    continue;
                }

                promisedGramsByVariety.TryGetValue(converted.VarietyId, out var promised);
                promisedGramsByVariety[converted.VarietyId] = promised + converted.Grams;
            }
        }

        var yieldByVariety = new Dictionary<Guid, decimal>();
        foreach (var batch in activeBatches)
        {
            var varietyId = batch.CropVarietyId!.Value;
            var yield = Math.Max(0m, batch.ExpectedYieldTotalGrams);
            yieldByVariety.TryGetValue(varietyId, out var total);
            yieldByVariety[varietyId] = total + yield;
        }

        var freeGramsByVariety = new Dictionary<Guid, decimal>();
        foreach (var (varietyId, yield) in yieldByVariety)
        {
            promisedGramsByVariety.TryGetValue(varietyId, out var promised);
            freeGramsByVariety[varietyId] = Math.Max(0m, yield - promised);
        }

        var existingSupply = new List<ExistingSupply>();
        foreach (var batch in activeBatches)
        {
            var varietyId = batch.CropVarietyId!.Value;
            var free = freeGramsByVariety.GetValueOrDefault(varietyId);
            if (free <= 0m)
            {
                continue;
            }

            var unallocated = Math.Min(Math.Max(0m, batch.ExpectedYieldTotalGrams), free);
            freeGramsByVariety[varietyId] = free - unallocated;
            if (unallocated <= 0m)
            {
                continue;
            }

            existingSupply.Add(new ExistingSupply
            {
                BatchId = BatchId.From(batch.Id),
                VarietyId = VarietyId.From(varietyId),
                ExpectedHarvestDate = FarmClock.DateInZone(batch.PlannedHarvestAt, farmTimeZone),
                UnallocatedGrams = unallocated,
            });
        }

        return new PlanningRequest
        {
            FarmId = farmId,
            PlanningDate = planningDate,
            Demand = demandItems,
            Recipes = domainRecipes,
            ExistingSupply = existingSupply,
            ProviderWarnings = warnings,
            Policy = PlanningPolicy.Default,
            Capacity = CapacitySnapshot.Unlimited(),
        };

        IReadOnlyList<ProductRecipeItemRecord> ItemsFor(ProductRecord product) =>
            itemsByProduct.TryGetValue(product.Id, out var items)
                ? items
                : Array.Empty<ProductRecipeItemRecord>();
    }

    private static void AddWarningsOnce(
        List<PlanWarning> warnings,
        HashSet<string> warnedKeys,
        string scope,
        IReadOnlyList<PlanWarning> candidates)
    {
        foreach (var warning in candidates)
        {
            AddWarningOnce(warnings, warnedKeys, $"{scope}:{(int)warning.Code}", warning);
        }
    }

    private static void AddWarningOnce(
        List<PlanWarning> warnings,
        HashSet<string> warnedKeys,
        string key,
        PlanWarning warning)
    {
        if (warnedKeys.Add(key))
        {
            warnings.Add(warning);
        }
    }
}

/// <summary>
/// The single rule for which recipe the planner uses for a variety, shared by
/// preview and commit so both plan with the same yields and timings.
/// </summary>
internal static class PlanningRecipes
{
    public static async Task<Dictionary<Guid, GrowingRecipeRecord>> LoadPerVarietyAsync(
        MicroFarmDbContext db,
        IReadOnlyCollection<Guid>? varietyIds,
        CancellationToken cancellationToken)
    {
        var query = db.GrowingRecipes.AsNoTracking().Where(r => r.IsActive && r.CropVarietyId != null);
        if (varietyIds is not null)
        {
            query = query.Where(r => varietyIds.Contains(r.CropVarietyId!.Value));
        }

        var recipes = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        return recipes
            .GroupBy(r => r.CropVarietyId!.Value)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(r => r.IsDefault).ThenByDescending(r => r.CreatedAt).ThenBy(r => r.Id).First());
    }
}
