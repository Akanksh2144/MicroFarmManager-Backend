using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;

namespace MicroFarmManager.Application.Planning;

public sealed record PlanCommitCommand(
    FarmId FarmId,
    Guid FacilityId,
    DateOnly PlanningDate,
    DateOnly HorizonEnd,
    Guid IdempotencyKey,
    bool ApproveWarnings);

public enum PlanCommitStatus
{
    Committed,
    Replayed,
    KeyReusedWithDifferentRequest,
    ApprovalRequired,
}

public sealed record PlanCommitOutcome(
    PlanCommitStatus Status,
    PlanCommitResult? Result,
    ProductionPlanProposal? Proposal);

public sealed record PlanCommitResult(
    int BatchesCreated,
    int TotalTraysPlanned,
    decimal TotalExpectedYieldGrams,
    IReadOnlyList<CommittedBatchSummary> Batches,
    Guid? PlanVersionId = null,
    bool WasReplayed = false);

public sealed record CommittedBatchSummary(
    Guid BatchId,
    string BatchNumber,
    Guid CropVarietyId,
    string RecipeName,
    int TrayCount,
    DateOnly SowDate,
    DateOnly HarvestDate,
    decimal ExpectedYieldGrams);
