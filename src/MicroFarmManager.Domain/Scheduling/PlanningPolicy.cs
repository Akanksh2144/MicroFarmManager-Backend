namespace MicroFarmManager.Domain.Scheduling;

/// <summary>
/// Farm-configurable planning assumptions. v1 uses a single explicit safety
/// buffer rather than stacking germination, waste and variance buffers.
/// </summary>
public sealed record PlanningPolicy
{
    /// <summary>Single manual safety buffer, expressed as a percentage.</summary>
    public decimal SafetyBufferPercent { get; init; } = 10m;

    /// <summary>Days between harvest and delivery. Zero means harvest on the delivery day.</summary>
    public int HarvestLeadDays { get; init; }

    /// <summary>How many days of demand may be pooled into one harvest window.</summary>
    public int PoolingWindowDays { get; init; }

    public TimeOnly SowTime { get; init; } = new(8, 0);

    public TimeOnly HarvestTime { get; init; } = new(6, 0);

    public static PlanningPolicy Default { get; } = new();
}
