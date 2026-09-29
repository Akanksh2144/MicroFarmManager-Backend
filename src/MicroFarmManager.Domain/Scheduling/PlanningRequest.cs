using MicroFarmManager.Domain.Common;

namespace MicroFarmManager.Domain.Scheduling;

/// <summary>
/// Everything the planner needs. The engine is a pure function of this input.
/// </summary>
public sealed record PlanningRequest
{
    public required FarmId FarmId { get; init; }

    /// <summary>Today in the farm's local time zone.</summary>
    public required DateOnly PlanningDate { get; init; }

    public required IReadOnlyList<DemandItem> Demand { get; init; }

    public required IReadOnlyList<CultivationRecipe> Recipes { get; init; }

    public IReadOnlyList<ExistingSupply> ExistingSupply { get; init; } = Array.Empty<ExistingSupply>();

    /// <summary>
    /// Warnings raised while materializing the request (unmappable products,
    /// missing weights). The engine carries them into the proposal unchanged.
    /// </summary>
    public IReadOnlyList<PlanWarning> ProviderWarnings { get; init; } = Array.Empty<PlanWarning>();

    public PlanningPolicy Policy { get; init; } = PlanningPolicy.Default;

    public CapacitySnapshot Capacity { get; init; } = CapacitySnapshot.Unlimited();
}
