using MicroFarmManager.Domain.Scheduling;

namespace MicroFarmManager.Application.Planning;

/// <summary>
/// Persists batches generated from a production plan, advances demand
/// allocation on the covered order lines, and records an idempotent plan
/// version. The store serializes commits per farm and builds the proposal
/// inside that critical section so batches committed concurrently are
/// counted as existing supply.
/// </summary>
public interface IProductionPlanStore
{
    Task<PlanCommitOutcome> CommitAsync(
        PlanCommitCommand command,
        Func<CancellationToken, Task<ProductionPlanProposal>> buildProposal,
        CancellationToken cancellationToken = default);
}
