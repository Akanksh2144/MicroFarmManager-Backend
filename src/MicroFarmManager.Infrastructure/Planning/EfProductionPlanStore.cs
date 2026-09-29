using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Application.Planning;
using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MicroFarmManager.Infrastructure.Planning;

/// <summary>
/// Commits an approved production plan proposal into executable BatchRecords
/// and advances allocation progress on the covered sales order lines.
///
/// Allocation is proportional: a group that only covers part of its demand
/// allocates part of each line (rounded down to whole units, never above the
/// ordered quantity), so lines are never marked fully allocated before the
/// harvest exists. Order fulfillment follows the lines and only moves forward:
/// Unfulfilled to PartiallyAllocated to Allocated.
///
/// The commit is idempotent per key: the version row, batches, and allocation
/// updates persist in one transaction. Replaying the same key with an
/// identical proposal returns the stored result; the same key with a
/// different proposal is rejected.
/// </summary>
public sealed class EfProductionPlanStore(MicroFarmDbContext db) : IProductionPlanStore
{
    private readonly MicroFarmDbContext _db = db;

    public async Task<PlanCommitResult> SaveBatchesAndAllocateDemandAsync(
        FarmId farmId,
        Guid facilityId,
        ProductionPlanProposal proposal,
        Guid idempotencyKey,
        DateOnly horizonEnd,
        CancellationToken cancellationToken = default)
    {
        var proposalHash = ComputeProposalHash(proposal);

        var existing = await _db.ProductionPlanVersions
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.IdempotencyKey == idempotencyKey, cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            return ReplayOrReject(existing, proposalHash);
        }

        var timeZone = await ResolveTimeZoneAsync(facilityId, cancellationToken).ConfigureAwait(false);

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

        var batchesToInsert = new List<BatchRecord>();
        var committedSummaries = new List<CommittedBatchSummary>();
        var totalExpectedGrams = 0m;
        var totalTrays = 0;

        foreach (var group in proposal.Groups)
        {
            if (group.PhysicalTrays <= 0)
            {
                continue;
            }

            recipesByVariety.TryGetValue(group.VarietyId.Value, out var recipe);

            // Policy times are farm-wall values; persist them as UTC instants.
            var plannedSowAt = FarmClock.ToUtc(group.SowDate, proposal.Policy.SowTime, timeZone);
            var plannedHarvestAt = FarmClock.ToUtc(group.HarvestDate, proposal.Policy.HarvestTime, timeZone);
            var plannedLightAt = FarmClock.ToUtc(group.LightStartDate, proposal.Policy.SowTime, timeZone);
            DateTimeOffset? plannedSoakAt = group.SoakStartsAt.HasValue
                ? FarmClock.ToUtc(group.SoakStartsAt.Value, timeZone)
                : null;

            var batchId = Guid.NewGuid();
            var batchNumber = $"B-{group.SowDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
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
                group.SowDate,
                group.HarvestDate,
                expectedYieldTotal));

            totalTrays += group.PhysicalTrays;
            totalExpectedGrams += expectedYieldTotal;
        }

        // Allocate covered demand on the referenced order lines, proportionally.
        var touchedLineIds = proposal.Groups.SelectMany(g => g.OrderLines).Select(l => l.Value).Distinct().ToList();
        if (touchedLineIds.Count > 0)
        {
            var touchedOrderIds = await _db.SalesOrderLines
                .Where(l => touchedLineIds.Contains(l.Id))
                .Select(l => l.SalesOrderId)
                .Distinct()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            // Tracked: allocation increments below are persisted by SaveChanges.
            var orderLines = await _db.SalesOrderLines
                .Where(l => touchedOrderIds.Contains(l.SalesOrderId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var linesById = orderLines.ToDictionary(l => l.Id);
            var newUnitsByLine = new Dictionary<Guid, int>();

            foreach (var group in proposal.Groups)
            {
                var coverageRatio = group.FulfillmentForm == FulfillmentForm.LiveTray || group.DemandGrams <= 0m
                    ? 1m
                    : Math.Min(1m, group.ProjectedOutputGrams / group.DemandGrams);

                foreach (var orderLineId in group.OrderLines.Select(l => l.Value).Distinct())
                {
                    if (!linesById.TryGetValue(orderLineId, out var line))
                    {
                        continue;
                    }

                    var alreadyAdded = newUnitsByLine.GetValueOrDefault(orderLineId);
                    var unallocated = Math.Max(0, line.QuantityOrdered - line.QuantityAllocated - alreadyAdded);
                    if (unallocated <= 0)
                    {
                        continue;
                    }

                    if (!products.TryGetValue(line.ProductId, out var product))
                    {
                        continue;
                    }

                    if (group.FulfillmentForm == FulfillmentForm.LiveTray)
                    {
                        // Live trays are sown tray-for-tray against the order.
                        newUnitsByLine[orderLineId] = alreadyAdded + unallocated;
                        continue;
                    }

                    var conversion = ProductDemandConverter.ConvertUnits(product, ItemsFor(product), unallocated);
                    var gramsPerUnit = conversion.Demands.FirstOrDefault(d => d.GramsPerUnit.HasValue)?.GramsPerUnit;
                    if (gramsPerUnit is null or <= 0m)
                    {
                        continue;
                    }

                    var lineGramsInGroup = conversion.Demands
                        .Where(d => d.VarietyId == group.VarietyId.Value && d.Form != FulfillmentForm.LiveTray)
                        .Sum(d => d.Grams);

                    var coveredUnits = (int)Math.Floor(lineGramsInGroup * coverageRatio / gramsPerUnit.Value);
                    coveredUnits = Math.Clamp(coveredUnits, 0, unallocated);
                    if (coveredUnits > 0)
                    {
                        newUnitsByLine[orderLineId] = alreadyAdded + coveredUnits;
                    }
                }
            }

            foreach (var (lineId, newUnits) in newUnitsByLine)
            {
                linesById[lineId].QuantityAllocated += newUnits;
            }

            var orders = await _db.SalesOrders
                .Where(o => touchedOrderIds.Contains(o.Id))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var order in orders)
            {
                var orderAllLines = orderLines.Where(l => l.SalesOrderId == order.Id).ToList();
                if (orderAllLines.Count == 0)
                {
                    continue;
                }

                if (orderAllLines.Any(l => newUnitsByLine.ContainsKey(l.Id))
                    && order.Status == SalesOrderStatus.Draft)
                {
                    order.Status = SalesOrderStatus.Confirmed;
                }

                // Fulfillment only moves forward along Unfulfilled, PartiallyAllocated, Allocated.
                if (order.FulfillmentStatus is OrderFulfillmentStatus.Fulfilled
                    or OrderFulfillmentStatus.PartiallyFulfilled
                    or OrderFulfillmentStatus.Cancelled)
                {
                    continue;
                }

                if (orderAllLines.All(l => l.QuantityAllocated >= l.QuantityOrdered))
                {
                    order.FulfillmentStatus = OrderFulfillmentStatus.Allocated;
                }
                else if (orderAllLines.Any(l => l.QuantityAllocated > 0)
                    && order.FulfillmentStatus == OrderFulfillmentStatus.Unfulfilled)
                {
                    order.FulfillmentStatus = OrderFulfillmentStatus.PartiallyAllocated;
                }
            }
        }

        var version = new ProductionPlanVersionRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = farmId.Value,
            FacilityId = facilityId,
            IdempotencyKey = idempotencyKey,
            PlanningDate = proposal.PlanningDate,
            HorizonEnd = horizonEnd,
            ProposalHash = proposalHash,
            BatchesCreated = batchesToInsert.Count,
            TraysPlanned = totalTrays,
            ExpectedYieldGrams = totalExpectedGrams,
            Summary = JsonSerializer.Serialize(committedSummaries),
        };

        if (batchesToInsert.Count > 0)
        {
            _db.Batches.AddRange(batchesToInsert);
        }

        _db.ProductionPlanVersions.Add(version);

        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg
            && pg.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // A concurrent commit won the race on this key; replay its result.
            _db.ChangeTracker.Clear();

            var raced = await _db.ProductionPlanVersions
                .AsNoTracking()
                .FirstOrDefaultAsync(v => v.IdempotencyKey == idempotencyKey, cancellationToken)
                .ConfigureAwait(false);

            if (raced is null)
            {
                throw;
            }

            return ReplayOrReject(raced, proposalHash);
        }

        return new PlanCommitResult(
            batchesToInsert.Count,
            totalTrays,
            totalExpectedGrams,
            committedSummaries,
            version.Id,
            WasReplayed: false);

        IReadOnlyList<ProductRecipeItemRecord> ItemsFor(ProductRecord product) =>
            itemsByProduct.TryGetValue(product.Id, out var items)
                ? items
                : Array.Empty<ProductRecipeItemRecord>();
    }

    private async Task<string?> ResolveTimeZoneAsync(Guid facilityId, CancellationToken cancellationToken)
    {
        var facilityTimeZone = await _db.Facilities
            .AsNoTracking()
            .Where(f => f.Id == facilityId)
            .Select(f => f.Timezone)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (facilityTimeZone is null)
        {
            throw new InvalidOperationException("Facility not found.");
        }

        if (!string.IsNullOrWhiteSpace(facilityTimeZone))
        {
            return facilityTimeZone;
        }

        return await _db.Organizations
            .AsNoTracking()
            .Select(o => o.Timezone)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private static PlanCommitResult ReplayOrReject(ProductionPlanVersionRecord existing, string proposalHash)
    {
        if (!string.Equals(existing.ProposalHash, proposalHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Idempotency key was already used with a different request.");
        }

        var summaries = string.IsNullOrWhiteSpace(existing.Summary)
            ? new List<CommittedBatchSummary>()
            : JsonSerializer.Deserialize<List<CommittedBatchSummary>>(existing.Summary)
                ?? new List<CommittedBatchSummary>();

        return new PlanCommitResult(
            existing.BatchesCreated,
            existing.TraysPlanned,
            existing.ExpectedYieldGrams,
            summaries,
            existing.Id,
            WasReplayed: true);
    }

    private static string ComputeProposalHash(ProductionPlanProposal proposal)
    {
        var builder = new StringBuilder();
        builder.Append(proposal.FarmId.Value).Append('|');
        builder.Append(proposal.PlanningDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|');

        var orderedGroups = proposal.Groups
            .OrderBy(g => g.VarietyId.Value)
            .ThenBy(g => g.HarvestDate)
            .ThenBy(g => g.FulfillmentForm);

        foreach (var group in orderedGroups)
        {
            builder.Append(FormattableString.Invariant(
                $"{group.VarietyId.Value}:{group.FulfillmentForm}:{group.HarvestDate:yyyy-MM-dd}:{group.SowDate:yyyy-MM-dd}:{group.LightStartDate:yyyy-MM-dd}:{group.PhysicalTrays}:{group.DemandGrams}:{group.BufferedDemandGrams}:{group.CoveredByExistingGrams}:{group.ProjectedOutputGrams}:"));

            foreach (var lineId in group.OrderLines.Select(l => l.Value).OrderBy(id => id))
            {
                builder.Append(lineId).Append(',');
            }

            builder.Append(';');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }
}
