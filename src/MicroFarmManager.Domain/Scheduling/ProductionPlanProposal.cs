using MicroFarmManager.Domain.Common;

namespace MicroFarmManager.Domain.Scheduling;

/// <summary>
/// The engine output. A proposal is persisted as a plan version; it never
/// rewrites completed operational history on its own.
/// </summary>
public sealed record ProductionPlanProposal
{
    public required FarmId FarmId { get; init; }

    public required DateOnly PlanningDate { get; init; }

    public required IReadOnlyList<ProductionPlanGroup> Groups { get; init; }

    public required IReadOnlyList<PlanWarning> Warnings { get; init; }

    public int TotalTrays => Groups.Sum(group => group.PhysicalTrays);

    /// <summary>
    /// Automatic recalculation is allowed while work is reversible. Capacity
    /// pressure, late starts and shortfalls need a grower decision.
    /// </summary>
    public bool RequiresApproval => Warnings.Any(warning =>
        warning.Code is PlanWarningCode.CapacityExceeded
            or PlanWarningCode.SowDateInPast
            or PlanWarningCode.ProjectedShortfall
            or PlanWarningCode.MissingRecipe
            or PlanWarningCode.InvalidRecipeYield);
}
