using MicroFarmManager.Domain.Common;
using MicroFarmManager.Domain.Scheduling;

namespace MicroFarmManager.Application.Planning;

/// <summary>
/// Persists batches generated from a committed production plan proposal
/// and marks corresponding demand allocations.
/// </summary>
public interface IProductionPlanStore
{
    Task<PlanCommitResult> SaveBatchesAndAllocateDemandAsync(
        FarmId farmId,
        Guid facilityId,
        ProductionPlanProposal proposal,
        CancellationToken cancellationToken = default);
}
