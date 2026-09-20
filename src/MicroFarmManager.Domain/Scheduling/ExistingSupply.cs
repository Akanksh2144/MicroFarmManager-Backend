using MicroFarmManager.Domain.Common;

namespace MicroFarmManager.Domain.Scheduling;

/// <summary>
/// Output that is already growing or already harvested and not yet allocated
/// to an order line. Consumed before new trays are planned.
/// </summary>
public sealed record ExistingSupply
{
    public required BatchId BatchId { get; init; }

    public required VarietyId VarietyId { get; init; }

    public required DateOnly ExpectedHarvestDate { get; init; }

    public required decimal UnallocatedGrams { get; init; }
}
