using System.Globalization;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>How fast an order goes out. The names match delivery_choices.kind in the database.</summary>
internal static class DeliveryKinds
{
    public const string Express = "express";
    public const string Today = "today";
    public const string Tomorrow = "tomorrow";
    public const string PickDay = "pick_day";

    /// <summary>"3 to 5 days", for everywhere outside the brand's areas.</summary>
    public const string Standard = "standard";

    /// <summary>What an area can have, fastest first.</summary>
    public static readonly string[] InArea = [Express, Today, Tomorrow, PickDay];
}

/// <summary>Who takes an order to the customer.</summary>
internal static class DeliveryCarriers
{
    public const string Own = "own";
    public const string Courier = "courier";
    public const string Off = "off";
}

/// <param name="Days">0 (Sunday) to 6. Empty means every day the area delivers.</param>
/// <param name="MostOrders">What it takes on one day. Null is no limit.</param>
internal sealed record DeliverySlot(
    Guid Id, short[] Days, TimeOnly From, TimeOnly Until, short CutoffDaysBefore, TimeOnly CutoffTime, int? MostOrders);

/// <param name="MostOpen">Express stops while this many aren't delivered yet. Null is no limit.</param>
internal sealed record DeliveryExpress(short Minutes, TimeOnly From, TimeOnly Until, short? MostOpen);

internal sealed record DeliveryChoice(string Kind, string CarriedBy, decimal Charge, decimal? FreeAbove, DeliveryExpress? Express);

/// <summary>Everything that decides what a pincode can have at a moment.</summary>
/// <param name="Area">Null when the pincode is in none of the brand's areas.</param>
/// <param name="Choices">The area's own, or the one for everywhere else.</param>
/// <param name="Orders">How many orders each time already has on a day.</param>
internal sealed record DeliverySetup(
    CoveringZone? Area,
    string? NoAreaReason,
    decimal MinimumOrder,
    IReadOnlyList<DeliverySlot> Slots,
    IReadOnlyList<DeliveryChoice> Choices,
    IReadOnlyDictionary<(Guid Slot, DateOnly Day), int> Orders,
    int OpenExpress,
    bool HasRiders,
    bool HasCouriers,
    string? Timezone);

/// <summary>What was chosen for an order, kept on it as it was that day.</summary>
/// <param name="From">When the promised time starts. Null when only the day is promised.</param>
/// <param name="FreeAbove">No charge when the items come to this much.</param>
internal sealed record DeliveryPromise(
    string Choice, string CarriedBy, Guid? AreaId, Guid? SlotId, DateOnly Day,
    DateTimeOffset? From, DateTimeOffset? Until, decimal Charge, decimal? FreeAbove, decimal MinimumOrder)
{
    public decimal Price(decimal items) => FreeAbove is { } enough && items >= enough ? 0m : Charge;
}

/// <summary>
/// The one place that says what a pincode can have, when and for how much. New order and app checkout ask it, and the
/// website will. It asks the same question again as an order is saved, so two people can't take the last place.
/// </summary>
internal static class DeliveryChoices
{
    /// <summary>How far ahead a day can be picked.</summary>
    public const int DaysAhead = 30;

    public const string TimeFull = "delivery_time_full";
    public const string NotAvailable = "delivery_not_available";

    public static async Task<DeliverySetup> LoadAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid organizationId, string? pincode, CancellationToken cancellationToken)
    {
        var coverage = await AppDeliveryCoverage.CheckAsync(conn, tx, organizationId, pincode, requireShisoListing: false, cancellationToken);
        await using var cmd = new NpgsqlCommand("""
            select o.timezone, coalesce(z.minimum_order_amount, 0),
                   exists (select 1 from private.organization_module_codes(o.id) code where code = @riders),
                   exists (select 1 from private.organization_module_codes(o.id) code where code = @couriers),
                   private.open_express_orders(o.id, z.id)
            from public.organizations o
            left join public.delivery_zones z on z.id = @zone_id and z.organization_id = o.id
            where o.id = @org_id;

            select id, days, starts_at, ends_at, cutoff_days_before, cutoff_time, most_orders
            from public.delivery_slots
            where zone_id = @zone_id and organization_id = @org_id
            order by starts_at, ends_at, id;

            select kind, carried_by, charge, free_above, express_minutes, express_from, express_until, express_most_open
            from public.delivery_choices
            where organization_id = @org_id and zone_id is not distinct from @zone_id;

            select slot_id, delivery_date, orders
            from private.delivery_slot_orders(@org_id, @zone_id, current_date - 1, current_date + @days_ahead + 1);
            """, conn, tx);
        cmd.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("zone_id", NpgsqlDbType.Uuid, coverage.Zone?.Id)
            .AddTyped("riders", NpgsqlDbType.Text, Modules.Riders)
            .AddTyped("couriers", NpgsqlDbType.Text, Modules.Couriers)
            .AddTyped("days_ahead", NpgsqlDbType.Integer, DaysAhead);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var setup = new DeliverySetup(
            coverage.Zone,
            coverage.Reason,
            reader.GetDecimal(1),
            [],
            [],
            new Dictionary<(Guid, DateOnly), int>(),
            reader.GetInt32(4),
            reader.GetBoolean(2),
            reader.GetBoolean(3),
            reader.IsDBNull(0) ? null : reader.GetString(0));

        var slots = new List<DeliverySlot>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            slots.Add(ReadSlot(reader, 0));
        }

        var choices = new List<DeliveryChoice>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            choices.Add(ReadChoice(reader, 0));
        }

        var orders = new Dictionary<(Guid, DateOnly), int>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            orders[(reader.GetGuid(0), reader.GetFieldValue<DateOnly>(1))] = reader.GetInt32(2);
        }

        return setup with { Slots = slots, Choices = choices, Orders = orders };
    }

    internal static DeliverySlot ReadSlot(NpgsqlDataReader reader, int at) => new(
        reader.GetGuid(at),
        reader.GetFieldValue<short[]>(at + 1),
        reader.GetFieldValue<TimeOnly>(at + 2),
        reader.GetFieldValue<TimeOnly>(at + 3),
        reader.GetInt16(at + 4),
        reader.GetFieldValue<TimeOnly>(at + 5),
        reader.IsDBNull(at + 6) ? null : reader.GetInt32(at + 6));

    internal static DeliveryChoice ReadChoice(NpgsqlDataReader reader, int at) => new(
        reader.GetString(at),
        reader.GetString(at + 1),
        reader.GetDecimal(at + 2),
        reader.IsDBNull(at + 3) ? null : reader.GetDecimal(at + 3),
        reader.IsDBNull(at + 4)
            ? null
            : new DeliveryExpress(
                reader.GetInt16(at + 4),
                reader.GetFieldValue<TimeOnly>(at + 5),
                reader.GetFieldValue<TimeOnly>(at + 6),
                reader.IsDBNull(at + 7) ? null : reader.GetInt16(at + 7)));

    /// <summary>What the pincode can have at <paramref name="utcNow"/>. What's closed is left out, and a full time says so.</summary>
    public static DeliveryOffers Offers(DeliverySetup setup, DateTimeOffset utcNow)
    {
        var now = FarmClock.LocalTimeInZone(utcNow, setup.Timezone);
        var today = DateOnly.FromDateTime(now);
        // Without riders or couriers there's nobody to offer, and orders have a date only, as before.
        var isOn = setup.HasRiders || setup.HasCouriers;
        var on = setup.Choices.Where(c => c.CarriedBy switch
        {
            DeliveryCarriers.Own => setup.HasRiders,
            DeliveryCarriers.Courier => setup.HasCouriers,
            _ => false,
        }).ToDictionary(c => c.Kind, StringComparer.Ordinal);

        if (setup.Area is not { } area)
        {
            return new DeliveryOffers(
                null,
                !isOn ? DeliveryStates.DateOnly : setup.NoAreaReason == AppDeliveryCoverage.NoDeliveryAreas ? DeliveryStates.NoAreas : DeliveryStates.Outside,
                isOn && on.TryGetValue(DeliveryKinds.Standard, out var anywhere) ? [Offer(anywhere, [])] : []);
        }

        var name = new DeliveryOfferArea(area.Id, area.Name, setup.MinimumOrder);
        if (!isOn || setup.Choices.Count == 0)
        {
            return new DeliveryOffers(name, DeliveryStates.DateOnly, []);
        }

        var offers = new List<DeliveryOffer>();
        if (on.TryGetValue(DeliveryKinds.Express, out var express) && express.Express is { } quick
            && AppDeliveryCoverage.DeliversOnWeekday(area, (int)today.DayOfWeek)
            && TimeOnly.FromDateTime(now) is var clock && clock >= quick.From && clock < quick.Until
            && (quick.MostOpen is not { } most || setup.OpenExpress < most))
        {
            offers.Add(Offer(express, []) with { Minutes = quick.Minutes });
        }

        foreach (var (kind, day) in new[] { (DeliveryKinds.Today, today), (DeliveryKinds.Tomorrow, today.AddDays(1)) })
        {
            if (on.TryGetValue(kind, out var choice) && Day(setup, area, day, now) is { } open)
            {
                offers.Add(Offer(choice, [open]));
            }
        }

        if (on.TryGetValue(DeliveryKinds.PickDay, out var pick))
        {
            // Today and tomorrow are left to their own choices, which can cost something else.
            var days = Enumerable.Range(0, DaysAhead + 1)
                .Where(i => i switch { 0 => !on.ContainsKey(DeliveryKinds.Today), 1 => !on.ContainsKey(DeliveryKinds.Tomorrow), _ => true })
                .Select(i => Day(setup, area, today.AddDays(i), now))
                .OfType<DeliveryDayOffer>()
                .ToList();
            if (days.Count > 0)
            {
                offers.Add(Offer(pick, days));
            }
        }

        return new DeliveryOffers(name, DeliveryStates.Choose, offers);
    }

    private static DeliveryOffer Offer(DeliveryChoice choice, IReadOnlyList<DeliveryDayOffer> days) =>
        new(choice.Kind, choice.CarriedBy, choice.Charge, choice.FreeAbove, null, days);

    /// <summary>The times still open on a day, none when the area has no times, or null when orders for it have closed.</summary>
    private static DeliveryDayOffer? Day(DeliverySetup setup, CoveringZone area, DateOnly day, DateTime now)
    {
        if (setup.Slots.Count == 0)
        {
            return AppDeliveryCoverage.DeliveryProblem(area, day, now) is null ? new DeliveryDayOffer(day, []) : null;
        }

        var weekday = (short)day.DayOfWeek;
        if (!AppDeliveryCoverage.DeliversOnWeekday(area, weekday))
        {
            return null;
        }

        var times = setup.Slots
            .Where(s => (s.Days.Length == 0 || s.Days.Contains(weekday)) && day.AddDays(-s.CutoffDaysBefore).ToDateTime(s.CutoffTime) > now)
            .Select(s => new DeliveryTimeOffer(
                s.Id, Text(s.From), Text(s.Until), s.MostOrders is { } most && setup.Orders.GetValueOrDefault((s.Id, day)) >= most))
            .ToList();
        return times.Count == 0 ? null : new DeliveryDayOffer(day, times);
    }

    internal static string Text(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// What was picked, checked again as the order is saved, or why it can't be had any more. Holds the time until the
    /// order is committed, so the last place goes to one of two people.
    /// </summary>
    public static async Task<(IResult? Error, DeliveryPromise? Promise)> PickAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, string? pincode, DeliveryPick pick, CancellationToken cancellationToken)
    {
        if (pick.Choice is not (DeliveryKinds.Express or DeliveryKinds.Today or DeliveryKinds.Tomorrow or DeliveryKinds.PickDay or DeliveryKinds.Standard))
        {
            return (EndpointHelpers.Invalid("delivery.choice", "Pick how fast it should go."), null);
        }

        var place = pick switch
        {
            { Choice: DeliveryKinds.Express } => $"express_orders:{organizationId}",
            { SlotId: { } slot } => $"delivery_slot:{slot}",
            _ => null,
        };
        if (place is not null)
        {
            await using var hold = EndpointHelpers.Sql(conn, tx, "select pg_advisory_xact_lock(hashtextextended(@place, 0))");
            hold.Parameters.AddWithValue("place", place);
            await hold.ExecuteNonQueryAsync(cancellationToken);
        }

        var setup = await LoadAsync(conn, tx, organizationId, pincode, cancellationToken);
        return Pick(setup, DateTimeOffset.UtcNow, pick);
    }

    internal static (IResult? Error, DeliveryPromise? Promise) Pick(DeliverySetup setup, DateTimeOffset utcNow, DeliveryPick pick)
    {
        var offers = Offers(setup, utcNow);
        if (offers.Choices.FirstOrDefault(c => c.Kind == pick.Choice) is not { } offer)
        {
            return (Gone("That delivery isn't available any more. Pick another."), null);
        }

        var promise = new DeliveryPromise(
            offer.Kind, offer.CarriedBy, setup.Area?.Id, null, FarmClock.DateInZone(utcNow, setup.Timezone),
            null, null, offer.Charge, offer.FreeAbove, setup.MinimumOrder);
        if (offer.Kind == DeliveryKinds.Standard)
        {
            return (null, promise);
        }

        if (offer.Minutes is { } minutes)
        {
            return (null, promise with { From = utcNow, Until = utcNow.AddMinutes(minutes) });
        }

        if (offer.Kind == DeliveryKinds.PickDay && pick.Date is null)
        {
            return (EndpointHelpers.Invalid("delivery.date", "Pick a day."), null);
        }

        // Somebody who picked "tomorrow" before midnight means the day they saw.
        if (offer.Days.FirstOrDefault(d => pick.Date is null || d.Date == pick.Date) is not { } day)
        {
            return (Gone("Orders for that day have closed. Pick another."), null);
        }

        promise = promise with { Day = day.Date };
        if (day.Times.Count == 0)
        {
            return (null, promise);
        }

        if (pick.SlotId is not { } slotId)
        {
            return (EndpointHelpers.Invalid("delivery.slotId", "Pick a time."), null);
        }

        if (day.Times.FirstOrDefault(t => t.SlotId == slotId) is not { } time)
        {
            return (Gone("Orders for that time have closed. Pick another."), null);
        }

        if (time.IsFull)
        {
            return (Full("That time is full. Pick another."), null);
        }

        var slot = setup.Slots.First(s => s.Id == slotId);
        return (null, promise with
        {
            SlotId = slotId,
            From = FarmClock.ToUtc(day.Date, slot.From, setup.Timezone),
            Until = FarmClock.ToUtc(day.Date, slot.Until, setup.Timezone),
        });
    }

    /// <summary>
    /// What a day means for an app that only knows dates: the choice that covers it, without a time. Returns no promise
    /// and no problem when the area has no choices, so the old rules and charges apply.
    /// </summary>
    public static (string? Problem, DeliveryPromise? Promise) ForDay(DeliverySetup setup, DateTimeOffset utcNow, DateOnly day)
    {
        var offers = Offers(setup, utcNow);
        if (offers.State != DeliveryStates.Choose)
        {
            return (null, null);
        }

        var found = offers.Choices
            .Where(c => c.Kind != DeliveryKinds.Express)
            .SelectMany(c => c.Days, (offer, at) => (offer, at))
            .FirstOrDefault(d => d.at.Date == day);
        if (found.offer is null)
        {
            var last = FarmClock.DateInZone(utcNow, setup.Timezone).AddDays(DaysAhead);
            return (day > last ? $"Pick a day in the next {DaysAhead} days."
                : !AppDeliveryCoverage.DeliversOnWeekday(setup.Area!, (int)day.DayOfWeek) ? "This farm does not deliver to your area on that day."
                : "Orders for that delivery day have closed.", null);
        }

        return found.at.Times.Count > 0 && found.at.Times.All(t => t.IsFull)
            ? ("That delivery day is full. Pick another.", null)
            : (null, new DeliveryPromise(
                found.offer.Kind, found.offer.CarriedBy, setup.Area!.Id, null, day, null, null,
                found.offer.Charge, found.offer.FreeAbove, setup.MinimumOrder));
    }

    /// <summary>
    /// The lowest charge a brand's customers can get, for a place that shows one before it knows the address. Null while
    /// any of its areas still uses the old charges.
    /// </summary>
    public static async Task<DeliveryFrom?> FromAsync(NpgsqlConnection conn, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select c.charge, c.free_above, (
                select min(z.minimum_order_amount) from public.delivery_zones z where z.organization_id = @org_id and z.is_active)
            from public.delivery_choices c
            join public.delivery_zones area on area.id = c.zone_id and area.organization_id = c.organization_id and area.is_active
            where c.organization_id = @org_id
              and case c.carried_by when 'own' then @riders when 'courier' then @couriers end
                  in (select private.organization_module_codes(@org_id))
              and not exists (
                  select 1 from public.delivery_zones z
                  where z.organization_id = @org_id and z.is_active
                    and not exists (select 1 from public.delivery_choices s where s.zone_id = z.id and s.organization_id = z.organization_id))
            order by c.charge, c.free_above nulls last
            limit 1
            """, conn);
        cmd.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("riders", NpgsqlDbType.Text, Modules.Riders)
            .AddTyped("couriers", NpgsqlDbType.Text, Modules.Couriers);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new DeliveryFrom(reader.GetDecimal(0), reader.IsDBNull(1) ? null : reader.GetDecimal(1), reader.GetDecimal(2))
            : null;
    }

    private static IResult Full(string detail) => Refused(detail, TimeFull);

    private static IResult Gone(string detail) => Refused(detail, NotAvailable);

    private static IResult Refused(string detail, string code) => Results.Problem(
        title: "Pick another delivery",
        detail: detail,
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}

/// <param name="MinimumOrder">The lowest one among the areas.</param>
internal sealed record DeliveryFrom(decimal Charge, decimal? FreeAbove, decimal MinimumOrder);

internal static class DeliveryStates
{
    /// <summary>Pick one of the choices. None means nothing can be had there right now.</summary>
    public const string Choose = "choose";

    /// <summary>Nobody has set choices for it, so an order has a date and the old charges.</summary>
    public const string DateOnly = "date_only";

    public const string Outside = "outside";
    public const string NoAreas = "no_areas";
}

/// <summary>What someone picked for an order.</summary>
/// <param name="Choice">express, today, tomorrow, pick_day or standard.</param>
/// <param name="Date">The day they saw. Needed for pick_day.</param>
/// <param name="SlotId">The time, when the area has times.</param>
public sealed record DeliveryPick(string? Choice, DateOnly? Date, Guid? SlotId);

/// <param name="State">choose, date_only, outside or no_areas.</param>
public sealed record DeliveryOffers(DeliveryOfferArea? Area, string State, IReadOnlyList<DeliveryOffer> Choices);

/// <param name="MinimumOrder">0 for none.</param>
public sealed record DeliveryOfferArea(Guid Id, string Name, decimal MinimumOrder);

/// <param name="CarriedBy">own or courier. For staff only: a customer is never told.</param>
/// <param name="Minutes">How soon Express promises it. Null for the others.</param>
/// <param name="Days">One day for today and tomorrow, each open one for pick_day, and none for express and standard.</param>
public sealed record DeliveryOffer(
    string Kind, string CarriedBy, decimal Charge, decimal? FreeAbove, short? Minutes, IReadOnlyList<DeliveryDayOffer> Days);

/// <param name="Times">None when the area has no times, so only the day is promised.</param>
public sealed record DeliveryDayOffer(DateOnly Date, IReadOnlyList<DeliveryTimeOffer> Times);

/// <param name="From">HH:mm where the brand is.</param>
public sealed record DeliveryTimeOffer(Guid SlotId, string From, string Until, bool IsFull);
