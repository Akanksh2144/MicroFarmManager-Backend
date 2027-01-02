using NpgsqlTypes;
using MicroFarmManager.Application.Abstractions;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Who in a brand can take orders to customers.</summary>
internal static class DeliveryRiders
{
    /// <summary>Whether all of these people are in the team now and may deliver.</summary>
    public static async Task<bool> CanDeliverAsync(
        NpgsqlDataSource dataSource, Guid orgId, IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select count(distinct m.user_id)
            from public.organization_memberships m
            where m.organization_id = @org_id and m.user_id = any(@ids) and m.status = 'active'
              and 'deliveries:complete' in (select private.membership_permission_codes(m.id))
            """);
        var ids = userIds.Distinct().ToArray();
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
        return await command.ExecuteScalarAsync(cancellationToken) is long found && found == ids.Length;
    }
}

/// <summary>
/// The part of a day a stop is in. A rider does them in this order, and the best order is found inside each one, so nobody
/// who was promised the morning waits behind somebody near by who was promised the evening.
/// </summary>
/// <param name="Early">0 for what should have gone on an earlier day.</param>
/// <param name="Until">When it has to be there, in ticks. Without a time it goes last.</param>
/// <param name="Kind">Express first among those that end together.</param>
internal readonly record struct DeliveryRun(int Early, long Until, int Kind, long From) : IComparable<DeliveryRun>
{
    public static DeliveryRun Of(DateOnly day, DateOnly date, string? choice, DateTimeOffset? from, DateTimeOffset? until) =>
        date < day
            ? default
            : new DeliveryRun(1, until?.UtcTicks ?? long.MaxValue, choice == DeliveryKinds.Express ? 0 : 1, from?.UtcTicks ?? 0);

    public int CompareTo(DeliveryRun other) => (Early, Until, Kind, From).CompareTo((other.Early, other.Until, other.Kind, other.From));

    public static bool operator <(DeliveryRun left, DeliveryRun right) => left.CompareTo(right) < 0;

    public static bool operator >(DeliveryRun left, DeliveryRun right) => left.CompareTo(right) > 0;

    public static bool operator <=(DeliveryRun left, DeliveryRun right) => left.CompareTo(right) <= 0;

    public static bool operator >=(DeliveryRun left, DeliveryRun right) => left.CompareTo(right) >= 0;
}

/// <summary>What the delivery day works out from the orders.</summary>
internal static class DeliveryDay
{
    /// <summary>An Express order without a rider turns red after this long.</summary>
    public static readonly TimeSpan ExpressWait = TimeSpan.FromMinutes(10);

    /// <summary>Any other order needs its rider this long before its time starts.</summary>
    public static readonly TimeSpan RiderLead = TimeSpan.FromHours(1);

    /// <summary>When an order without a rider becomes urgent. Null when it has one, or when only a day was promised.</summary>
    public static DateTimeOffset? RiderNeededBy(bool isOpen, Guid? riderId, string? choice, DateTimeOffset? from) =>
        !isOpen || riderId is not null || from is not { } start ? null
        : choice == DeliveryKinds.Express ? start + ExpressWait
        : start - RiderLead;

    /// <summary>The stops as the rider does them, each with its place in their day. Nobody's stops have no number.</summary>
    public static List<DeliveryDayStop> InOrder(DateOnly day, IEnumerable<(DeliveryDayStop Stop, short? Saved)> stops)
    {
        var numbers = new Dictionary<Guid, int>();
        return stops
            .OrderBy(s => DeliveryRun.Of(day, s.Stop.Date, s.Stop.Choice, s.Stop.From, s.Stop.Until))
            .ThenBy(s => s.Stop.DeliveredAt ?? DateTimeOffset.MaxValue)
            .ThenBy(s => s.Saved ?? short.MaxValue)
            .ThenBy(s => s.Stop.PostalCode, StringComparer.Ordinal)
            .ThenBy(s => s.Stop.OrderNumber, StringComparer.Ordinal)
            .Select(s => s.Stop.RiderId is not { } rider
                ? s.Stop
                : s.Stop with { Number = numbers[rider] = numbers.GetValueOrDefault(rider) + 1 })
            .ToList();
    }

    /// <summary>How far ahead staff can agree a new time.</summary>
    public const int NewTimeDaysAhead = 14;

    /// <summary>
    /// The days and times staff can agree with a customer. They may use a time that closed or is full, because they know
    /// what the riders can still do, but not one that's over. Today is always there, for "later today".
    /// </summary>
    public static List<DeliveryNewDay> NewTimes(
        IReadOnlyCollection<short> areaDays,
        IReadOnlyCollection<DeliverySlot> slots,
        IReadOnlyDictionary<(Guid Slot, DateOnly Day), int> orders,
        DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        var days = new List<DeliveryNewDay>();
        for (var i = 0; i <= NewTimeDaysAhead; i++)
        {
            var day = today.AddDays(i);
            var weekday = (short)day.DayOfWeek;
            if (i > 0 && areaDays.Count > 0 && !areaDays.Contains(weekday))
            {
                continue;
            }

            days.Add(new DeliveryNewDay(day, slots
                .Where(s => (s.Days.Length == 0 || s.Days.Contains(weekday)) && day.ToDateTime(s.Until) > now)
                .Select(s => new DeliveryNewTime(
                    s.Id,
                    DeliveryChoices.Text(s.From),
                    DeliveryChoices.Text(s.Until),
                    s.MostOrders is { } most && orders.GetValueOrDefault((s.Id, day)) >= most,
                    day.AddDays(-s.CutoffDaysBefore).ToDateTime(s.CutoffTime) <= now))
                .ToList()));
        }

        return days;
    }
}

/// <param name="Date">The day asked for.</param>
/// <param name="Today">The day it is where the brand is.</param>
/// <param name="Now">The server's clock, so a phone with the wrong time still counts down right.</param>
/// <param name="CanFindPlaces">The server can look up where an address is.</param>
/// <param name="Start">Where riders set off from, when the brand has placed it on the map. The best order needs it.</param>
/// <param name="IsCut">There were more stops than this can show.</param>
public sealed record DeliveryDayResponse(
    DateOnly Date, DateOnly Today, DateTimeOffset Now, string? Timezone, bool CanFindPlaces, DeliveryPoint? Start,
    IReadOnlyList<DeliveryDayRider> Riders, IReadOnlyList<DeliveryDayStop> Stops, bool IsCut);

public sealed record DeliveryPoint(double Latitude, double Longitude);

/// <param name="CanDeliver">False for somebody who left or lost the right, but still has stops that day.</param>
/// <param name="DeliversOnly">Delivering is their whole job. Owners and managers can deliver too, but aren't listed until they have a stop.</param>
/// <param name="IsOff">Staff wrote down that they're off that day.</param>
/// <param name="Holds">The cash they have to bring back. Null for somebody who may not see it.</param>
public sealed record DeliveryDayRider(Guid Id, string Name, string? Phone, bool CanDeliver, bool DeliversOnly, bool IsOff, decimal? Holds);

/// <param name="Status">confirmed, in_preparation, packed, out_for_delivery or delivered.</param>
/// <param name="Date">The day it should go. Earlier than the day asked for when it's still waiting.</param>
/// <param name="Area">Null outside every area.</param>
/// <param name="Choice">express, today, tomorrow or pick_day. Null for an order that only has a date.</param>
/// <param name="From">When the promised time starts. Null when only the day was promised.</param>
/// <param name="Number">Its place in the rider's day, from 1.</param>
/// <param name="RiderNeededBy">When it turns urgent that nobody has it.</param>
/// <param name="ToTake">What the customer still has to pay.</param>
/// <param name="IsRoughPlace">The point on the map may be wrong, because the address was only partly understood.</param>
/// <param name="LegMeters">The planned way from the stop before.</param>
/// <param name="CameBack">It was brought back from the door and waits for staff.</param>
/// <param name="HandedBack">Why the rider asked to give it back.</param>
public sealed record DeliveryDayStop(
    Guid Id, string OrderNumber, string Status, DateOnly Date, string Customer, string? Phone,
    string AddressLine1, string? AddressLine2, string City, string PostalCode, string? Instructions,
    Guid? AreaId, string? Area, string? Choice, DateTimeOffset? From, DateTimeOffset? Until,
    Guid? RiderId, int? Number, DateTimeOffset? RiderNeededBy,
    decimal ToTake, string Currency, int Items,
    double? Latitude, double? Longitude, bool IsRoughPlace, int? LegMeters,
    DateTimeOffset? StartedAt, DateTimeOffset? DeliveredAt, DeliveryTry? LastTry, bool CameBack, string? HandedBack);

/// <param name="Outcome">skip or again while the rider keeps it, failed when it came back.</param>
/// <param name="Reason">shut, not_home, wrong_address, refused or other.</param>
public sealed record DeliveryTry(string Outcome, string Reason, string? Note, DateTimeOffset At);

/// <param name="Times">None when the area has no times left that day, so only the day can be agreed.</param>
public sealed record DeliveryNewDay(DateOnly Date, IReadOnlyList<DeliveryNewTime> Times);

/// <param name="From">HH:mm where the brand is.</param>
/// <param name="IsClosed">Customers can't order for it any more.</param>
public sealed record DeliveryNewTime(Guid SlotId, string From, string Until, bool IsFull, bool IsClosed);

/// <summary>A stop and who should have it.</summary>
/// <param name="RiderId">Null for nobody.</param>
/// <param name="Place">Its saved place in that rider's line. Null puts it last in its time.</param>
public sealed record GivenStop(Guid OrderId, Guid? RiderId, short? Place);

public sealed record GiveStopsRequest(IReadOnlyList<GivenStop>? Stops);

/// <param name="Before">Who had them, to undo it with.</param>
public sealed record GiveStopsResponse(IReadOnlyList<GivenStop> Before);

public sealed record SetOffRequest(IReadOnlyList<Guid>? OrderIds);

/// <param name="Method">cash or upi. Null when nothing was taken.</param>
public sealed record StopDeliveredRequest(string? Method, decimal? Amount);

/// <param name="Reason">shut, not_home, wrong_address, refused or other.</param>
/// <param name="Next">When to try again. Null brings it back to the shop.</param>
public sealed record StopNotDeliveredRequest(string? Reason, string? Note, AgreedTime? Next);

/// <param name="SlotId">Null for any time that day.</param>
public sealed record AgreedTime(DateOnly? Date, Guid? SlotId);

/// <summary>What was agreed, to tell the customer.</summary>
public sealed record AgreedTimeResponse(DateOnly Date, DateTimeOffset? From, DateTimeOffset? Until);

/// <summary>Who takes an order. The rest is only for putting back what it was.</summary>
/// <param name="CarriedBy">own or courier.</param>
public sealed record StopCarrier(string? CarriedBy, Guid? RiderId, short? Place, Guid? SlotId);

public sealed record PlaceStopsRequest(IReadOnlyList<Guid>? OrderIds);

/// <param name="Placed">How many now have a point on the map.</param>
public sealed record PlaceStopsResponse(int Placed);
