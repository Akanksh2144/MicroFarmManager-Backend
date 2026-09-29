using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;

namespace MicroFarmManager.Application.Planning;

/// <summary>
/// Persists batches generated from a committed production plan proposal,
/// advances demand allocation on the covered order lines, and records an
/// idempotent plan version.
/// </summary>
public interface IProductionPlanStore
{
    Task<PlanCommitResult> SaveBatchesAndAllocateDemandAsync(
        FarmId farmId,
        Guid facilityId,
        ProductionPlanProposal proposal,
        Guid idempotencyKey,
        DateOnly horizonEnd,
        CancellationToken cancellationToken = default);
}
