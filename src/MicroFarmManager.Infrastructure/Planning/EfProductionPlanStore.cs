using MicroFarmManager.Application.Planning;
using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Infrastructure.Planning;

/// <summary>
/// Commits an approved production plan proposal into executable BatchRecords
/// and updates allocation progress on customer sales orders.
/// </summary>
public sealed class EfProductionPlanStore(MicroFarmDbContext db) : IProductionPlanStore
{
    private readonly MicroFarmDbContext _db = db;

    public async Task<PlanCommitResult> SaveBatchesAndAllocateDemandAsync(
        FarmId farmId,
        Guid facilityId,
        ProductionPlanProposal proposal,
        CancellationToken cancellationToken = default)
    {
        var batchesToInsert = new List<BatchRecord>();
        var committedSummaries = new List<CommittedBatchSummary>();
        var totalExpectedGrams = 0m;
        var totalTrays = 0;

        // Preload active recipes for the varieties in the plan groups
        var varietyIds = proposal.Groups.Select(g => g.VarietyId.Value).Distinct().ToList();
        var recipes = await _db.GrowingRecipes
            .AsNoTracking()
            .Where(r => r.IsActive && r.CropVarietyId != null && varietyIds.Contains(r.CropVarietyId.Value))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var recipesByVariety = recipes
            .GroupBy(r => r.CropVarietyId!.Value)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(r => r.IsDefault).ThenByDescending(r => r.CreatedAt).First());

        foreach (var group in proposal.Groups)
        {
            if (group.PhysicalTrays <= 0)
            {
                continue;
            }

            recipesByVariety.TryGetValue(group.VarietyId.Value, out var recipe);

            var sowDate = group.SowDate;
            var harvestDate = group.HarvestDate;
            var lightDate = group.LightStartDate;

            var plannedHarvestAt = new DateTimeOffset(harvestDate.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero);
            var plannedSowAt = new DateTimeOffset(sowDate.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero);
            var plannedLightAt = new DateTimeOffset(lightDate.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero);
            DateTimeOffset? plannedSoakAt = group.SoakStartsAt.HasValue
                ? new DateTimeOffset(group.SoakStartsAt.Value, TimeSpan.Zero)
                : null;

            var batchId = Guid.NewGuid();
            var batchNumber = $"B-{sowDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
            var recipeName = recipe?.Name ?? "Standard Recipe";
            var expectedYieldTotal = group.ProjectedOutputGrams;

            var batch = new BatchRecord
            {
                Id = batchId,
                OrganizationId = farmId.Value,
                FacilityId = facilityId,
                CropVarietyId = group.VarietyId.Value,
                GrowingRecipeId = recipe?.Id,
                BatchNumber = batchNumber,
                Status = BatchStatus.Planned,
                TrayCountPlanned = group.PhysicalTrays,
                ProductionType = BatchProductionType.SingleVariety,
                RecipeName = recipeName,
                TraySize = recipe?.TraySize ?? TraySize.Tray1020Shallow,
                Medium = recipe?.Medium ?? GrowingMedium.Soil,
                SeedDensityGrams = recipe?.SeedDensityGrams ?? 0m,
                SoakHours = recipe?.SoakHours ?? 0m,
                GerminationDays = recipe?.GerminationDays ?? 3m,
                LightDays = recipe?.LightDays ?? 7m,
                ExpectedYieldPerTrayGrams = recipe?.ExpectedYieldGrams ?? (group.PhysicalTrays > 0 ? Math.Round(expectedYieldTotal / group.PhysicalTrays, 1) : 200m),
                ExpectedYieldTotalGrams = expectedYieldTotal,
                PlannedHarvestAt = plannedHarvestAt,
                PlannedSowAt = plannedSowAt,
                PlannedLightAt = plannedLightAt,
                PlannedSoakAt = plannedSoakAt,
                Notes = $"Auto-created by Production Planner for {group.DemandGrams:0.##}g pooled demand",
            };

            batchesToInsert.Add(batch);
            committedSummaries.Add(new CommittedBatchSummary(
                batchId,
                batchNumber,
                group.VarietyId.Value,
                recipeName,
                group.PhysicalTrays,
                sowDate,
                harvestDate,
                expectedYieldTotal));

            totalTrays += group.PhysicalTrays;
            totalExpectedGrams += expectedYieldTotal;
        }

        // Allocate demand on referenced order lines
        var allLineIds = proposal.Groups.SelectMany(g => g.OrderLines).Select(l => l.Value).Distinct().ToList();
        if (allLineIds.Count > 0)
        {
            var lines = await _db.SalesOrderLines
                .Where(l => allLineIds.Contains(l.Id))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var orderIds = lines.Select(l => l.SalesOrderId).Distinct().ToList();
            var orders = await _db.SalesOrders
                .Where(o => orderIds.Contains(o.Id))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var line in lines)
            {
                line.QuantityAllocated = line.QuantityOrdered;
            }

            foreach (var order in orders)
            {
                if (order.Status == SalesOrderStatus.Draft)
                {
                    order.Status = SalesOrderStatus.Confirmed;
                }
                order.FulfillmentStatus = OrderFulfillmentStatus.Allocated;
            }
        }

        if (batchesToInsert.Count > 0)
        {
            _db.Batches.AddRange(batchesToInsert);
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return new PlanCommitResult(
            batchesToInsert.Count,
            totalTrays,
            totalExpectedGrams,
            committedSummaries);
    }
}
