using MicroFarmManager.Domain.Common;

namespace MicroFarmManager.Domain.Scheduling;

public enum ProductionTaskType
{
    Soak = 0,
    Sow = 1,
    MoveToLight = 2,
    Harvest = 3,
}

/// <summary>
/// A proposed task. <paramref name="DueAtLocal" /> is farm-local wall clock time;
/// persistence converts it to UTC using the farm's IANA time zone.
/// </summary>
public sealed record PlannedTask(
    ProductionTaskType Type,
    DateTime DueAtLocal,
    int Trays,
    VarietyId VarietyId,
    string Description);
