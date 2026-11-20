namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// First delivery from fixed lead days: earliest delivery weekday on or after order + lead.
/// Weekdays use <see cref="DayOfWeek"/> integers (Sunday = 0 … Saturday = 6).
/// </summary>
public static class CustomerSubscriptionLeadTime
{
    public static DateOnly ResolveFirstDeliveryDate(
        DateOnly orderDate,
        int leadDays,
        IReadOnlyList<short> deliveryWeekdays)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(leadDays);

        if (deliveryWeekdays.Count == 0)
        {
            throw new ArgumentException("At least one delivery weekday is required.", nameof(deliveryWeekdays));
        }

        var allowed = new HashSet<short>(deliveryWeekdays);
        var minDate = orderDate.AddDays(leadDays);

        for (var offset = 0; offset < 14; offset++)
        {
            var candidate = minDate.AddDays(offset);
            if (allowed.Contains((short)candidate.DayOfWeek))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("No delivery weekday found within two weeks of the lead date.");
    }
}
