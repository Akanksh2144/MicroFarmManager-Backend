using MicroFarmManager.Application.Planning;
using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Infrastructure.Planning;

/// <summary>
/// Reads stored recipes, confirmed sales order demand, growing batches and
/// unreserved packaged stock to build the deterministic PlanningRequest.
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
        var recipes = await PlanningRecipes.LoadPerVarietyAsync(_db, varietyIds: null, cancellationToken).ConfigureAwait(false);

        var domainRecipes = recipes.Values.Select(r => new CultivationRecipe
        {
            VarietyId = VarietyId.From(r.CropVarietyId!.Value),
            Version = 1,
            SoakHours = r.SoakHours,
            BlackoutDays = (int)Math.Round(r.GerminationDays, MidpointRounding.AwayFromZero),
            LightDays = (int)Math.Round(r.LightDays, MidpointRounding.AwayFromZero),
            DaysToHarvest = (int)Math.Round(r.GerminationDays + r.LightDays, MidpointRounding.AwayFromZero),
            ExpectedSaleableYieldGramsPerTray = r.ExpectedYieldGrams,
            SeedGramsPerTray = r.SeedDensityGrams,
        }).ToList();

        // Order lines are in product units; the planner works in grams of a crop variety.
        var orderLines = await (
            from o in _db.SalesOrders.AsNoTracking()
            join l in _db.SalesOrderLines.AsNoTracking() on o.Id equals l.SalesOrderId
            join p in _db.Products.AsNoTracking() on l.ProductId equals p.Id
            where o.TargetDeliveryDate >= planningDate
               && o.TargetDeliveryDate <= horizonEnd
               && (o.Status == SalesOrderStatus.Confirmed || o.Status == SalesOrderStatus.InPreparation)
               && (facilityId == null || o.FacilityId == facilityId)
               && p.CropVarietyId != null
               && p.TargetNetWeightGrams > 0
               && l.QuantityOrdered > l.QuantityAllocated
            select new
            {
                LineId = l.Id,
                o.CustomerId,
                VarietyId = p.CropVarietyId!.Value,
                DeliveryDate = o.TargetDeliveryDate,
                UnitsOpen = l.QuantityOrdered - l.QuantityAllocated,
                GramsPerUnit = p.TargetNetWeightGrams!.Value,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var demandItems = orderLines.Select(line => new DemandItem
        {
            OrderLineId = OrderLineId.From(line.LineId),
            CustomerId = CustomerId.From(line.CustomerId),
            VarietyId = VarietyId.From(line.VarietyId),
            DeliveryDate = line.DeliveryDate,
            FulfillmentForm = FulfillmentForm.FreshCut,
            QuantityGrams = line.UnitsOpen * line.GramsPerUnit,
        }).ToList();

        var activeBatches = await _db.Batches
            .AsNoTracking()
            .Where(b => b.CropVarietyId != null
                && (facilityId == null || b.FacilityId == facilityId)
                && (b.Status == BatchStatus.Planned
                    || b.Status == BatchStatus.Soaking
                    || b.Status == BatchStatus.Germinating
                    || b.Status == BatchStatus.Growing
                    || b.Status == BatchStatus.Harvesting))
            .Select(b => new
            {
                b.Id,
                VarietyId = b.CropVarietyId!.Value,
                b.PlannedHarvestAt,
                b.ExpectedYieldTotalGrams,
                HarvestedGrams = _db.HarvestLogs
                    .Where(h => h.BatchId == b.Id)
                    .Sum(h => (decimal?)(h.NetYieldGrams ?? (h.GrossYieldGrams - h.CullWasteGrams))) ?? 0m,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var existingSupply = activeBatches
            .Select(b => new ExistingSupply
            {
                BatchId = BatchId.From(b.Id),
                VarietyId = VarietyId.From(b.VarietyId),
                ExpectedHarvestDate = DateOnly.FromDateTime(b.PlannedHarvestAt.UtcDateTime),
                UnallocatedGrams = Math.Max(0m, b.ExpectedYieldTotalGrams - b.HarvestedGrams),
            })
            .Where(s => s.UnallocatedGrams > 0m)
            .ToList();

        // Harvested, packed and unreserved stock is supply available today.
        var packagedStock = await (
            from s in _db.PackagedStock.AsNoTracking()
            join p in _db.Products.AsNoTracking() on s.ProductId equals p.Id
            where (s.Status == PackagedStockStatus.Available || s.Status == PackagedStockStatus.Allocated)
               && s.UnitsOnHand > s.UnitsReserved
               && s.BestByDate >= planningDate
               && (facilityId == null || s.FacilityId == facilityId)
               && p.CropVarietyId != null
               && (s.ActualNetWeightGrams > 0 || p.TargetNetWeightGrams > 0)
            select new
            {
                s.Id,
                VarietyId = p.CropVarietyId!.Value,
                Units = s.UnitsOnHand - s.UnitsReserved,
                GramsPerUnit = s.ActualNetWeightGrams ?? p.TargetNetWeightGrams!.Value,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        existingSupply.AddRange(packagedStock.Select(s => new ExistingSupply
        {
            BatchId = BatchId.From(s.Id),
            VarietyId = VarietyId.From(s.VarietyId),
            ExpectedHarvestDate = planningDate,
            UnallocatedGrams = s.Units * s.GramsPerUnit,
        }));

        return new PlanningRequest
        {
            FarmId = farmId,
            PlanningDate = planningDate,
            Demand = demandItems,
            Recipes = domainRecipes,
            ExistingSupply = existingSupply,
            Policy = PlanningPolicy.Default,
            Capacity = CapacitySnapshot.Unlimited(),
        };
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
