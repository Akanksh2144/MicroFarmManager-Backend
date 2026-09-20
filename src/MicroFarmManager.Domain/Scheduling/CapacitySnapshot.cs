namespace MicroFarmManager.Domain.Scheduling;

public readonly record struct CapacityConflict(DateOnly Date, long Required, int Capacity);

/// <summary>
/// Rack capacity expressed as tray slots per day. The planner clones the
/// snapshot so planning never mutates caller state.
/// </summary>
public sealed class CapacitySnapshot
{
    private readonly Dictionary<DateOnly, int> _occupied;

    public CapacitySnapshot(int totalTraySlots, IReadOnlyDictionary<DateOnly, int>? occupiedTraysByDate = null)
    {
        if (totalTraySlots < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalTraySlots), "Tray slots cannot be negative.");
        }

        TotalTraySlots = totalTraySlots;
        _occupied = occupiedTraysByDate is null
            ? new Dictionary<DateOnly, int>()
            : new Dictionary<DateOnly, int>(occupiedTraysByDate);
    }

    public int TotalTraySlots { get; }

    public static CapacitySnapshot Unlimited() => new(int.MaxValue);

    public int OccupiedOn(DateOnly date) => _occupied.TryGetValue(date, out var value) ? value : 0;

    public long AvailableOn(DateOnly date) => (long)TotalTraySlots - OccupiedOn(date);

    public CapacityConflict? FindConflict(DateOnly startInclusive, DateOnly endInclusive, int trays)
    {
        if (trays <= 0)
        {
            return null;
        }

        for (var date = startInclusive; date <= endInclusive; date = date.AddDays(1))
        {
            var required = (long)OccupiedOn(date) + trays;
            if (required > TotalTraySlots)
            {
                return new CapacityConflict(date, required, TotalTraySlots);
            }
        }

        return null;
    }

    public void Reserve(DateOnly startInclusive, DateOnly endInclusive, int trays)
    {
        if (trays <= 0)
        {
            return;
        }

        for (var date = startInclusive; date <= endInclusive; date = date.AddDays(1))
        {
            var current = OccupiedOn(date);
            _occupied[date] = current > int.MaxValue - trays ? int.MaxValue : current + trays;
        }
    }

    public CapacitySnapshot Clone() => new(TotalTraySlots, _occupied);
}
