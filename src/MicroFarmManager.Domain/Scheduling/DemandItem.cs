using MicroFarmManager.Domain.Common;

namespace MicroFarmManager.Domain.Scheduling;

/// <summary>
/// A dated demand occurrence. Standing orders are materialized into these
/// before planning; the engine never plans from an infinite recurrence rule.
/// </summary>
public sealed record DemandItem
{
    public required OrderLineId OrderLineId { get; init; }

    public required CustomerId CustomerId { get; init; }

    public required VarietyId VarietyId { get; init; }

    public required DateOnly DeliveryDate { get; init; }

    public FulfillmentForm FulfillmentForm { get; init; } = FulfillmentForm.FreshCut;

    /// <summary>Customer demand truth for weight-based forms.</summary>
    public decimal QuantityGrams { get; init; }

    /// <summary>Whole trays ordered when the fulfillment form is a live tray.</summary>
    public int LiveTrayCount { get; init; }
}
