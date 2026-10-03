using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Application.Planning;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Infrastructure.Planning;

/// <summary>
/// Commits a production plan into Planned batches and advances allocation
/// progress on the covered sales order lines.
///
/// Allocation is proportional: a group that only covers part of its demand
/// allocates part of each line (rounded down to whole units, never above the
/// ordered quantity), so lines are never marked fully allocated before the
/// harvest exists. Order fulfillment follows the lines and only moves forward:
/// Unfulfilled to PartiallyAllocated to Allocated.
///
/// Commits are serialized per farm and idempotent per key: the version row,
/// batches and allocation updates persist in one transaction. Replaying a key
/// for the same facility and horizon returns the stored result; the same key
/// for a different request is rejected.
/// </summary>
public sealed class EfProductionPlanStore(MicroFarmDbContext db) : IProductionPlanStore
{
    private readonly MicroFarmDbContext _db = db;

    public async Task<PlanCommitOutcome> CommitAsync(
        PlanCommitCommand command,
        Func<CancellationToken, Task<ProductionPlanProposal>> buildProposal,
        CancellationToken cancellationToken = default)
    {
        var organizationId = command.FarmId.Value;
        var requestHash = RequestHash(command);

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var lockKey = $"plan-commit:{organizationId}";
        await _db.Database
            .ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken)
            .ConfigureAwait(false);

        var existing = await _db.ProductionPlanVersions
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.IdempotencyKey == command.IdempotencyKey, cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            return string.Equals(existing.ProposalHash, requestHash, StringComparison.Ordinal)
                ? new PlanCommitOutcome(PlanCommitStatus.Replayed, Replay(existing), null)
                : new PlanCommitOutcome(PlanCommitStatus.KeyReusedWithDifferentRequest, null, null);
        }

        var proposal = await buildProposal(cancellationToken).ConfigureAwait(false);
        if (proposal.RequiresApproval && !command.ApproveWarnings)
        {
            return new PlanCommitOutcome(PlanCommitStatus.ApprovalRequired, null, proposal);
        }

        var timeZone = await ResolveTimeZoneAsync(command.FacilityId, cancellationToken).ConfigureAwait(false);

        var varietyIds = proposal.Groups.Select(g => g.VarietyId.Value).Distinct().ToList();
        var recipesByVariety = await PlanningRecipes
            .LoadPerVarietyAsync(_db, varietyIds, cancellationToken)
            .ConfigureAwait(false);

        var batches = new List<BatchRecord>();
        var summaries = new List<CommittedBatchSummary>();

        foreach (var group in proposal.Groups)
        {
            if (group.PhysicalTrays <= 0 || !recipesByVariety.TryGetValue(group.VarietyId.Value, out var recipe))
            {
                continue;
            }

            // Projected output includes the existing supply that covers part of the demand.
            var newOutputGrams = Math.Max(0m, group.ProjectedOutputGrams - group.CoveredByExistingGrams);

            // Policy times are farm-wall values; persist them as UTC instants.
            var batch = new BatchRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = organizationId,
                FacilityId = command.FacilityId,
                CropVarietyId = group.VarietyId.Value,
                GrowingRecipeId = recipe.Id,
                BatchNumber = $"B-{group.SowDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
                Status = BatchStatus.Planned,
                TrayCountPlanned = group.PhysicalTrays,
                ProductionType = BatchProductionType.SingleVariety,
                RecipeName = recipe.Name,
                TraySize = recipe.TraySize,
                Medium = recipe.Medium,
                SeedDensityGrams = recipe.SeedDensityGrams,
                SoakHours = recipe.SoakHours,
                GerminationDays = recipe.GerminationDays,
                LightDays = recipe.LightDays,
                ExpectedYieldPerTrayGrams = recipe.ExpectedYieldGrams,
                ExpectedYieldTotalGrams = newOutputGrams,
                PlannedSowAt = FarmClock.ToUtc(group.SowDate, proposal.Policy.SowTime, timeZone),
                PlannedLightAt = FarmClock.ToUtc(group.LightStartDate, proposal.Policy.SowTime, timeZone),
                PlannedHarvestAt = FarmClock.ToUtc(group.HarvestDate, proposal.Policy.HarvestTime, timeZone),
                PlannedSoakAt = group.SoakStartsAt is { } soak ? FarmClock.ToUtc(soak, timeZone) : null,
                Notes = $"Created by the production planner for {group.DemandGrams:0.##} g of pooled demand.",
            };

            batches.Add(batch);
            summaries.Add(new CommittedBatchSummary(
                batch.Id,
                batch.BatchNumber,
                group.VarietyId.Value,
                recipe.Name,
                group.PhysicalTrays,
                group.SowDate,
                group.HarvestDate,
                newOutputGrams));
        }

        await AllocateCoveredDemandAsync(proposal, cancellationToken).ConfigureAwait(false);

        var result = new PlanCommitResult(
            batches.Count,
            batches.Sum(b => b.TrayCountPlanned),
            batches.Sum(b => b.ExpectedYieldTotalGrams),
            summaries);

        var version = new ProductionPlanVersionRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            FacilityId = command.FacilityId,
            IdempotencyKey = command.IdempotencyKey,
            PlanningDate = command.PlanningDate,
            HorizonEnd = command.HorizonEnd,
            ProposalHash = requestHash,
            BatchesCreated = result.BatchesCreated,
            TraysPlanned = result.TotalTraysPlanned,
            ExpectedYieldGrams = Math.Round(result.TotalExpectedYieldGrams, 2),
            Summary = JsonSerializer.Serialize(summaries),
        };

        _db.Batches.AddRange(batches);
        _db.ProductionPlanVersions.Add(version);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new PlanCommitOutcome(PlanCommitStatus.Committed, result with { PlanVersionId = version.Id }, proposal);
    }

    private async Task AllocateCoveredDemandAsync(ProductionPlanProposal proposal, CancellationToken cancellationToken)
    {
        var touchedLineIds = proposal.Groups.SelectMany(g => g.OrderLines).Select(l => l.Value).Distinct().ToList();
        if (touchedLineIds.Count == 0)
        {
            return;
        }

        var products = await _db.Products
            .AsNoTracking()
            .ToDictionaryAsync(product => product.Id, cancellationToken)
            .ConfigureAwait(false);

        var blendProductIds = products.Values
            .Where(product => product.ProductType == ProductType.BlendMixCut)
            .Select(product => product.Id)
            .ToList();

        var itemsByProduct = blendProductIds.Count == 0
            ? []
            : (await _db.ProductRecipeItems
                    .AsNoTracking()
                    .Where(item => blendProductIds.Contains(item.ProductId))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .GroupBy(item => item.ProductId)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<ProductRecipeItemRecord>)group.ToList());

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
                if (unallocated <= 0 || line.ProductId is not { } productId || !products.TryGetValue(productId, out var product))
                {
                    continue;
                }

                if (group.FulfillmentForm == FulfillmentForm.LiveTray)
                {
                    // Live trays are sown tray-for-tray against the order.
                    newUnitsByLine[orderLineId] = alreadyAdded + unallocated;
                    continue;
                }

                var items = itemsByProduct.TryGetValue(product.Id, out var found) ? found : [];
                var conversion = ProductDemandConverter.ConvertUnits(product, items, unallocated);
                var gramsPerUnit = conversion.Demands.FirstOrDefault(d => d.GramsPerUnit.HasValue)?.GramsPerUnit;
                if (gramsPerUnit is null or <= 0m)
                {
                    continue;
                }

                var lineGramsInGroup = conversion.Demands
                    .Where(d => d.VarietyId == group.VarietyId.Value && d.Form != FulfillmentForm.LiveTray)
                    .Sum(d => d.Grams);

                var coveredUnits = Math.Clamp((int)Math.Floor(lineGramsInGroup * coverageRatio / gramsPerUnit.Value), 0, unallocated);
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

            if (orderAllLines.Any(l => newUnitsByLine.ContainsKey(l.Id)) && order.Status == SalesOrderStatus.Draft)
            {
                order.Status = SalesOrderStatus.Confirmed;
            }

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

    private async Task<string?> ResolveTimeZoneAsync(Guid facilityId, CancellationToken cancellationToken)
    {
        var facilityTimeZone = await _db.Facilities
            .AsNoTracking()
            .Where(f => f.Id == facilityId)
            .Select(f => f.Timezone)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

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

    private static PlanCommitResult Replay(ProductionPlanVersionRecord existing)
    {
        var summaries = string.IsNullOrWhiteSpace(existing.Summary)
            ? []
            : JsonSerializer.Deserialize<List<CommittedBatchSummary>>(existing.Summary) ?? [];

        return new PlanCommitResult(
            existing.BatchesCreated,
            existing.TraysPlanned,
            existing.ExpectedYieldGrams,
            summaries,
            existing.Id,
            WasReplayed: true);
    }

    private static string RequestHash(PlanCommitCommand command) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{command.FacilityId}|{command.PlanningDate:yyyy-MM-dd}|{command.HorizonEnd:yyyy-MM-dd}")));
}
