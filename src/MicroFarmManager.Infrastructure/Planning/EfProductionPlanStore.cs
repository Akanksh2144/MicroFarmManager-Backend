using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Application.Planning;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Infrastructure.Planning;

/// <summary>
/// Commits a production plan into Planned batches. Order lines are not
/// touched: the committed batches become existing supply, so re-planning the
/// same demand yields no new trays. Commits are serialized per farm and made
/// idempotent through production_plan_versions.
/// </summary>
public sealed class EfProductionPlanStore(MicroFarmDbContext db) : IProductionPlanStore
{
    private static readonly JsonSerializerOptions SummaryJson = new(JsonSerializerDefaults.Web);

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

        var previous = await _db.Database
            .SqlQuery<StoredPlanVersion>($"""
                select proposal_hash as "ProposalHash", summary::text as "Summary"
                from public.production_plan_versions
                where organization_id = {organizationId} and idempotency_key = {command.IdempotencyKey}
                """)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (previous is not null)
        {
            return previous.ProposalHash == requestHash && previous.Summary is not null
                ? new PlanCommitOutcome(
                    PlanCommitStatus.Replayed,
                    JsonSerializer.Deserialize<PlanCommitResult>(previous.Summary, SummaryJson),
                    null)
                : new PlanCommitOutcome(PlanCommitStatus.KeyReusedWithDifferentRequest, null, null);
        }

        var proposal = await buildProposal(cancellationToken).ConfigureAwait(false);
        if (proposal.RequiresApproval && !command.ApproveWarnings)
        {
            return new PlanCommitOutcome(PlanCommitStatus.ApprovalRequired, null, proposal);
        }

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

            var newOutputGrams = Math.Max(0m, group.ProjectedOutputGrams - group.CoveredByExistingGrams);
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
                PlannedSowAt = AtEight(group.SowDate),
                PlannedLightAt = AtEight(group.LightStartDate),
                PlannedHarvestAt = AtEight(group.HarvestDate),
                PlannedSoakAt = group.SoakStartsAt is { } soak ? new DateTimeOffset(soak, TimeSpan.Zero) : null,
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

        var result = new PlanCommitResult(
            batches.Count,
            batches.Sum(b => b.TrayCountPlanned),
            batches.Sum(b => b.ExpectedYieldTotalGrams),
            summaries);

        _db.Batches.AddRange(batches);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var summaryJson = JsonSerializer.Serialize(result, SummaryJson);
        await _db.Database.ExecuteSqlInterpolatedAsync($"""
            insert into public.production_plan_versions
                (organization_id, facility_id, idempotency_key, planning_date, horizon_end, proposal_hash,
                 batches_created, trays_planned, expected_yield_grams, summary)
            values
                ({organizationId}, {command.FacilityId}, {command.IdempotencyKey}, {command.PlanningDate}, {command.HorizonEnd}, {requestHash},
                 {result.BatchesCreated}, {result.TotalTraysPlanned}, {Math.Round(result.TotalExpectedYieldGrams, 2)}, {summaryJson}::jsonb)
            """, cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlanCommitOutcome(PlanCommitStatus.Committed, result, proposal);
    }

    private static DateTimeOffset AtEight(DateOnly date) => new(date.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero);

    private static string RequestHash(PlanCommitCommand command) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{command.FacilityId}|{command.PlanningDate:yyyy-MM-dd}|{command.HorizonEnd:yyyy-MM-dd}")));

    private sealed class StoredPlanVersion
    {
        public string ProposalHash { get; set; } = string.Empty;

        public string? Summary { get; set; }
    }
}
