using MicroFarmManager.Domain.Common;

namespace MicroFarmManager.Domain.Scheduling;

/// <summary>
/// An immutable recipe version. Plans always reference a specific version so
/// historical calculations stay reproducible when growers tune their recipes.
/// </summary>
public sealed record CultivationRecipe
{
    public required VarietyId VarietyId { get; init; }

    public int Version { get; init; } = 1;

    /// <summary>Hours of soaking before sowing. Zero means no soak step.</summary>
    public decimal SoakHours { get; init; }

    public int BlackoutDays { get; init; }

    public int LightDays { get; init; }

    /// <summary>Days from sowing to harvest.</summary>
    public required int DaysToHarvest { get; init; }

    /// <summary>Saleable grams per tray after normal harvest waste.</summary>
    public required decimal ExpectedSaleableYieldGramsPerTray { get; init; }

    public decimal SeedGramsPerTray { get; init; }
}
