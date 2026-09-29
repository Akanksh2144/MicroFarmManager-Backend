namespace MicroFarmManager.Application.Planning;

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
