using MicroFarmManager.Domain.Common;

namespace MicroFarmManager.Domain.Scheduling;

/// <summary>
/// Pooled demand for one variety and harvest window, converted into a
/// concrete whole-tray production instruction.
/// </summary>
public sealed record ProductionPlanGroup
{
    public required VarietyId VarietyId { get; init; }

    public required FulfillmentForm FulfillmentForm { get; init; }

    public required DateOnly HarvestDate { get; init; }

    public required DateOnly SowDate { get; init; }

    public required DateOnly LightStartDate { get; init; }

    public DateTime? SoakStartsAt { get; init; }

    public required IReadOnlyList<OrderLineId> OrderLines { get; init; }

    public required decimal DemandGrams { get; init; }

    public required decimal BufferedDemandGrams { get; init; }

    public required decimal CoveredByExistingGrams { get; init; }

    /// <summary>Planning truth: the true fractional requirement.</summary>
    public required decimal TrayEquivalents { get; init; }

    /// <summary>Execution truth: whole physical trays.</summary>
    public required int PhysicalTrays { get; init; }

    public required decimal ProjectedOutputGrams { get; init; }

    public required decimal ProjectedSurplusGrams { get; init; }

    public required decimal ProjectedShortfallGrams { get; init; }

    public required IReadOnlyList<PlannedTask> Tasks { get; init; }

    /// <summary>Human-readable trace of every calculation step.</summary>
    public required IReadOnlyList<string> Explanation { get; init; }
}
