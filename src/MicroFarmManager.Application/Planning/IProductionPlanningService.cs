using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;

namespace MicroFarmManager.Application.Planning;

public interface IProductionPlanningService
{
    /// <summary>Runs the engine against a caller-supplied request.</summary>
    ProductionPlanProposal Preview(PlanningRequest request);

    /// <summary>Loads farm data for the horizon and runs the engine.</summary>
    Task<ProductionPlanProposal> PreviewAsync(
        FarmId farmId,
        DateOnly planningDate,
        DateOnly horizonEnd,
        CancellationToken cancellationToken = default);

    /// <summary>Loads farm data, generates the plan, and persists batches to database.</summary>
    Task<PlanCommitResult> CommitPlanAsync(
        FarmId farmId,
        Guid facilityId,
        DateOnly planningDate,
        DateOnly horizonEnd,
        Guid idempotencyKey,
        CancellationToken cancellationToken = default);
}
