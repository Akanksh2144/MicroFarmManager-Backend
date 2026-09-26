using MicroFarmManager.Application.Planning;
using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Infrastructure.Planning;

/// <summary>
/// Reads stored recipes, pending sales order demand, and currently growing
/// batches from the database to build the deterministic PlanningRequest.
/// Tenant isolation is enforced automatically by MicroFarmDbContext query filters.
/// </summary>
public sealed class EfPlanningDataProvider(MicroFarmDbContext db) : IPlanningDataProvider
{
    private readonly MicroFarmDbContext _db = db;

    public async Task<PlanningRequest> BuildRequestAsync(
        FarmId farmId,
        DateOnly planningDate,
        DateOnly horizonEnd,
        CancellationToken cancellationToken = default)
    {
        // 1. Fetch active growing recipes with assigned variety
        var recipes = await _db.GrowingRecipes
            .AsNoTracking()
            .Where(r => r.IsActive && r.CropVarietyId != null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var domainRecipes = recipes.Select(r => new CultivationRecipe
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
            where o.TargetDeliveryDate >= planningDate
               && o.TargetDeliveryDate <= horizonEnd
               && (o.Status == SalesOrderStatus.Confirmed || o.Status == SalesOrderStatus.Draft || o.Status == SalesOrderStatus.InPreparation)
               && o.FulfillmentStatus != OrderFulfillmentStatus.Fulfilled
               && o.FulfillmentStatus != OrderFulfillmentStatus.Cancelled
            select new
            {
                LineId = l.Id,
                CustomerId = o.CustomerId,
                ProductId = l.ProductId,
                DeliveryDate = o.TargetDeliveryDate,
                QuantityOrdered = l.QuantityOrdered,
                QuantityAllocated = l.QuantityAllocated,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var demandItems = new List<DemandItem>();
        foreach (var line in orderLines)
        {
            var unallocated = Math.Max(0, line.QuantityOrdered - line.QuantityAllocated);
            if (unallocated <= 0)
            {
                continue;
            }

            demandItems.Add(new DemandItem
            {
                OrderLineId = OrderLineId.From(line.LineId),
                CustomerId = CustomerId.From(line.CustomerId),
                VarietyId = VarietyId.From(line.ProductId),
                DeliveryDate = line.DeliveryDate,
                FulfillmentForm = FulfillmentForm.FreshCut,
                QuantityGrams = unallocated,
                LiveTrayCount = 0,
            });
        }

        // 3. Fetch active growing batches as existing supply to offset against demand
        var activeBatches = await _db.Batches
            .AsNoTracking()
            .Where(b => b.CropVarietyId != null
                && (b.Status == BatchStatus.Planned
                    || b.Status == BatchStatus.Soaking
                    || b.Status == BatchStatus.Germinating
                    || b.Status == BatchStatus.Growing))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var existingSupply = activeBatches.Select(b => new ExistingSupply
        {
            BatchId = BatchId.From(b.Id),
            VarietyId = VarietyId.From(b.CropVarietyId!.Value),
            ExpectedHarvestDate = DateOnly.FromDateTime(b.PlannedHarvestAt.UtcDateTime),
            UnallocatedGrams = b.ExpectedYieldTotalGrams,
        }).ToList();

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
