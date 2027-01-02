using System.Globalization;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// A brand's delivery areas with everything about them in one place: the pincodes, the usual rider, the times of day,
/// and what each speed costs and who takes it. Farms use <see cref="DeliveryZoneEndpoints"/>, which knows only the days.
/// </summary>
public static class DeliveryAreaEndpoints
{
    private const int MaxTimes = 24;
    private const decimal MaxCharge = 100_000m;
    private const decimal MaxAmount = 1_000_000m;
    private const string ManagePermission = "deliveries:manage";

    public static IEndpointRouteBuilder MapDeliveryAreaEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/delivery-areas").RequireAuthorization().RequireActiveMember();
        group.MapGet("/choices", ChoicesAsync).WithName("ListDeliveryChoices").RequirePermission("orders:create", "orders:edit", "deliveries:view", ManagePermission);

        group.MapGet("/", ListAsync).WithName("ListDeliveryAreas").RequireModule(Modules.Riders).RequirePermission("deliveries:view", ManagePermission);
        group.MapPost("/", CreateAsync).WithName("CreateDeliveryArea").RequireModule(Modules.Riders).RequirePermission(ManagePermission);
        group.MapPut("/{id:guid}", UpdateAsync).WithName("UpdateDeliveryArea").RequireModule(Modules.Riders).RequirePermission(ManagePermission);
        group.MapDelete("/{id:guid}", DeleteAsync).WithName("DeleteDeliveryArea").RequireModule(Modules.Riders).RequirePermission(ManagePermission);
        return app;
    }

    /// <summary>What an order to this pincode can have now, for someone adding it.</summary>
    private static async Task<IResult> ChoicesAsync(
        string? postalCode,
        HttpResponse response,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        // Another order can take the last place at any moment.
        response.Headers.CacheControl = "no-store";
        if (DeliveryAreas.NormalizePostalCode(postalCode) is not { } pincode)
        {
            return EndpointHelpers.Invalid(nameof(postalCode), "Enter a pincode.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var setup = await DeliveryChoices.LoadAsync(conn, null, tenant.FarmId.Value, pincode, cancellationToken);
        return Results.Ok(DeliveryChoices.Offers(setup, DateTimeOffset.UtcNow));
    }

    private static async Task<IResult> ListAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var areas = await LoadAsync(conn, null, tenant.FarmId.Value, null, cancellationToken);
        await using var cmd = new NpgsqlCommand("""
            select m.user_id, coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1), 'Rider')
            from public.organization_memberships m
            join auth.users u on u.id = m.user_id
            where m.organization_id = @org_id and m.status = 'active'
              and 'deliveries:complete' in (select private.membership_permission_codes(m.id))
            order by 2;

            select exists (select 1 from private.organization_module_codes(@org_id) code where code = @couriers);
            """, conn);
        cmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value).AddTyped("couriers", NpgsqlDbType.Text, Modules.Couriers);
        var riders = new List<DeliveryRider>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            riders.Add(new DeliveryRider(reader.GetGuid(0), reader.GetString(1)));
        }

        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return Results.Ok(new DeliveryAreasResponse(areas, riders, reader.GetBoolean(0)));
    }

    private static Task<IResult> CreateAsync(
        [FromBody] DeliveryAreaRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        SaveAsync(null, request, tenant.FarmId.Value, dataSource, cancellationToken);

    private static Task<IResult> UpdateAsync(
        Guid id,
        [FromBody] DeliveryAreaRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        SaveAsync(id, request, tenant.FarmId.Value, dataSource, cancellationToken);

    /// <summary>Saves the whole area in one go, so its times and its choices never disagree.</summary>
    private static async Task<IResult> SaveAsync(
        Guid? id, DeliveryAreaRequest request, Guid orgId, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        if (EndpointHelpers.TrimOrNull(request.Name) is null)
        {
            return EndpointHelpers.Invalid("name", "Name the area, such as Kondapur.");
        }

        if (request.PostalCodes is not { Count: > 0 } && request.Cities is not { Count: > 0 })
        {
            return EndpointHelpers.Invalid("postalCodes", "Add a city or at least one pincode.");
        }

        if (request.MinimumOrder is < 0 or > MaxAmount || !IsMoney(request.MinimumOrder))
        {
            return EndpointHelpers.Invalid("minimumOrder", "Enter an amount with at most two decimals.");
        }

        var (wrongTime, times) = ReadTimes(request.Times ?? []);
        if (wrongTime is not null)
        {
            return wrongTime;
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        var hasCouriers = await HasCouriersAsync(conn, tx, orgId, cancellationToken);
        var (wrongChoice, choices) = ReadChoices(request.Choices ?? [], hasCouriers);
        if (wrongChoice is not null)
        {
            return wrongChoice;
        }

        // An app that only knows days still reads the area's own closing time, so it follows the time that closes last.
        var last = times!.OrderBy(t => t.CutoffDaysBefore).ThenByDescending(t => t.CutoffTime).FirstOrDefault();
        var zone = new DeliveryZoneEndpoints.ZoneRequest(
            request.Name,
            request.FacilityId,
            request.Days ?? [],
            last?.CutoffDaysBefore ?? request.CutoffDaysBefore ?? 1,
            last is null ? request.CutoffTime ?? "18:00" : DeliveryChoices.Text(last.CutoffTime),
            request.MinimumOrder ?? 0m,
            null,
            null,
            null,
            request.PostalCodes ?? [],
            request.Cities ?? [],
            request.IsActive ?? true);
        var (error, zoneId) = await DeliveryZoneEndpoints.WriteAsync(conn, tx, id, zone, orgId, cancellationToken);
        if (error is not null)
        {
            return error;
        }

        if (!await SaveRiderAsync(conn, tx, orgId, zoneId, request.UsualRiderId, cancellationToken))
        {
            return EndpointHelpers.Invalid("usualRiderId", "Pick someone in your team who can deliver.");
        }

        if (!await SaveTimesAsync(conn, tx, orgId, zoneId, times!, cancellationToken))
        {
            return EndpointHelpers.Invalid("times", "One of these times was removed by someone else. Open the area again.");
        }

        await SaveChoicesAsync(conn, tx, orgId, zoneId, choices!, cancellationToken);
        var saved = (await LoadAsync(conn, tx, orgId, zoneId, cancellationToken)).Single();
        await tx.CommitAsync(cancellationToken);
        return id is null ? Results.Created($"/api/v1/delivery-areas/{zoneId}", saved) : Results.Ok(saved);
    }

    /// <summary>Orders already placed keep what they were promised.</summary>
    private static async Task<IResult> DeleteAsync(
        Guid id,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand("delete from public.delivery_zones where id = @id and organization_id = @org_id");
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 0
            ? EndpointHelpers.NotFound("No delivery area with that id.")
            : Results.NoContent();
    }

    private static bool IsMoney(decimal? amount) => amount is not { } given || decimal.Round(given, 2) == given;

    private static bool IsTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text?.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    private static (IResult? Error, List<DeliverySlot>? Times) ReadTimes(IReadOnlyList<DeliveryTimeRequest> given)
    {
        if (given.Count > MaxTimes)
        {
            return (EndpointHelpers.Invalid("times", $"An area can have up to {MaxTimes} times."), null);
        }

        var times = new List<DeliverySlot>();
        for (var i = 0; i < given.Count; i++)
        {
            var time = given[i];
            var at = $"times[{i}]";
            (IResult?, List<DeliverySlot>?) Wrong(string field, string message) => (EndpointHelpers.Invalid($"{at}.{field}", message), null);

            if (!IsTime(time.From, out var from) || !IsTime(time.Until, out var until))
            {
                return Wrong("from", "Enter when the time starts and ends.");
            }

            if (until <= from)
            {
                return Wrong("until", "End the time after it starts.");
            }

            var days = (time.Days ?? []).Distinct().Order().ToArray();
            if (days.Any(d => d is < 0 or > 6))
            {
                return Wrong("days", "Days are 0 (Sunday) to 6 (Saturday).");
            }

            if (time.CutoffDaysBefore is not { } before || before is < 0 or > 7 || !IsTime(time.CutoffTime, out var cutoff))
            {
                return Wrong("cutoffTime", "Say when orders close.");
            }

            if (before == 0 && cutoff >= until)
            {
                return Wrong("cutoffTime", "Close orders before the time ends.");
            }

            if (time.MostOrders is < 1 or > 10_000)
            {
                return Wrong("mostOrders", "Enter 1 to 10,000 orders, or leave it empty.");
            }

            // Two times at once would share the same riders, while each counts its own most orders.
            if (times.FirstOrDefault(t => t.From < until && from < t.Until
                    && (t.Days.Length == 0 || days.Length == 0 || t.Days.Intersect(days).Any())) is { } other)
            {
                return Wrong("from", $"This overlaps {DeliveryChoices.Text(other.From)} to {DeliveryChoices.Text(other.Until)}. Change the time or the days.");
            }

            times.Add(new DeliverySlot(time.Id ?? Guid.Empty, days, from, until, before, cutoff, time.MostOrders));
        }

        return (null, times);
    }

    /// <summary>Every kind an area can have. One that isn't named is off. None at all leaves the area on its date and the old charges.</summary>
    private static (IResult? Error, List<DeliveryChoice>? Choices) ReadChoices(IReadOnlyList<DeliveryChoiceRequest> given, bool hasCouriers)
    {
        if (given.Count == 0)
        {
            return (null, []);
        }

        if (given.FirstOrDefault(c => !DeliveryKinds.InArea.Contains(c.Kind)) is { } unknown)
        {
            return (EndpointHelpers.Invalid("choices", $"{unknown.Kind ?? "Nothing"} isn't a delivery choice."), null);
        }

        if (given.GroupBy(c => c.Kind).Any(g => g.Count() > 1))
        {
            return (EndpointHelpers.Invalid("choices", "Send each delivery choice once."), null);
        }

        var choices = new List<DeliveryChoice>();
        foreach (var kind in DeliveryKinds.InArea)
        {
            var choice = given.FirstOrDefault(c => c.Kind == kind) ?? new DeliveryChoiceRequest(kind, DeliveryCarriers.Off, 0m, null, null);
            IResult Wrong(string field, string message) => EndpointHelpers.Invalid($"choices.{kind}.{field}", message);

            if (choice.CarriedBy is not (DeliveryCarriers.Own or DeliveryCarriers.Courier or DeliveryCarriers.Off))
            {
                return (Wrong("carriedBy", "Pick who delivers."), null);
            }

            if (choice.CarriedBy == DeliveryCarriers.Courier && !hasCouriers)
            {
                return (Wrong("carriedBy", "Turn on couriers first."), null);
            }

            if (choice.Charge is not { } charge || charge is < 0 or > MaxCharge || !IsMoney(charge))
            {
                return (Wrong("charge", "Enter a charge, or 0 for free."), null);
            }

            if (choice.FreeAbove is <= 0 or > MaxAmount || !IsMoney(choice.FreeAbove))
            {
                return (Wrong("freeAbove", "Enter an amount above 0, or leave it empty."), null);
            }

            DeliveryExpress? express = null;
            if (kind == DeliveryKinds.Express)
            {
                var asked = choice.Express ?? new DeliveryExpressRequest(45, "09:00", "21:00", null);
                if (asked.Minutes is < 10 or > 600)
                {
                    return (Wrong("minutes", "Enter 10 to 600 minutes."), null);
                }

                if (!IsTime(asked.From, out var from) || !IsTime(asked.Until, out var until) || until <= from)
                {
                    return (Wrong("until", "End Express after it starts."), null);
                }

                if (asked.MostOpen is < 1 or > 1000)
                {
                    return (Wrong("mostOpen", "Enter 1 to 1,000 orders, or leave it empty."), null);
                }

                express = new DeliveryExpress(asked.Minutes, from, until, asked.MostOpen);
            }

            choices.Add(new DeliveryChoice(kind, choice.CarriedBy, charge, choice.FreeAbove, express));
        }

        return (null, choices);
    }

    private static async Task<bool> HasCouriersAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, "select exists (select 1 from private.organization_module_codes(@org_id) code where code = @couriers)");
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("couriers", Modules.Couriers);
        return await cmd.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<bool> SaveRiderAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid zoneId, Guid? riderId, CancellationToken cancellationToken)
    {
        // Someone who left since they were picked doesn't stop the rest from being saved.
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            update public.delivery_zones z
            set usual_rider_user_id = @rider_id
            where z.id = @zone_id and z.organization_id = @org_id
              and (@rider_id is null or z.usual_rider_user_id = @rider_id or exists (
                  select 1 from public.organization_memberships m
                  where m.organization_id = @org_id and m.user_id = @rider_id and m.status = 'active'
                    and 'deliveries:complete' in (select private.membership_permission_codes(m.id))))
            """);
        cmd.Parameters
            .AddTyped("rider_id", NpgsqlDbType.Uuid, riderId)
            .AddTyped("zone_id", NpgsqlDbType.Uuid, zoneId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Times keep their id, so orders already in them still count. False when one that was sent isn't there any more.</summary>
    private static async Task<bool> SaveTimesAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid zoneId, IReadOnlyList<DeliverySlot> times, CancellationToken cancellationToken)
    {
        await using (var remove = EndpointHelpers.Sql(conn, tx, """
            delete from public.delivery_slots where zone_id = @zone_id and organization_id = @org_id and not (id = any(@ids))
            """))
        {
            remove.Parameters.AddWithValue("zone_id", zoneId);
            remove.Parameters.AddWithValue("org_id", orgId);
            remove.Parameters.AddWithValue("ids", times.Select(t => t.Id).Where(t => t != Guid.Empty).ToArray());
            await remove.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var time in times)
        {
            var isNew = time.Id == Guid.Empty;
            await using var save = EndpointHelpers.Sql(conn, tx, isNew
                ? """
                  insert into public.delivery_slots
                      (organization_id, zone_id, days, starts_at, ends_at, cutoff_days_before, cutoff_time, most_orders)
                  values (@org_id, @zone_id, @days, @from, @until, @before, @cutoff, @most)
                  """
                : """
                  update public.delivery_slots
                  set days = @days, starts_at = @from, ends_at = @until, cutoff_days_before = @before, cutoff_time = @cutoff, most_orders = @most
                  where id = @id and zone_id = @zone_id and organization_id = @org_id
                  """);
            save.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, time.Id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("zone_id", NpgsqlDbType.Uuid, zoneId)
                .AddTyped("days", NpgsqlDbType.Array | NpgsqlDbType.Smallint, time.Days)
                .AddTyped("from", NpgsqlDbType.Time, time.From)
                .AddTyped("until", NpgsqlDbType.Time, time.Until)
                .AddTyped("before", NpgsqlDbType.Smallint, time.CutoffDaysBefore)
                .AddTyped("cutoff", NpgsqlDbType.Time, time.CutoffTime)
                .AddTyped("most", NpgsqlDbType.Integer, time.MostOrders);
            if (await save.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return false;
            }
        }

        return true;
    }

    private static async Task SaveChoicesAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid zoneId, IReadOnlyList<DeliveryChoice> choices, CancellationToken cancellationToken)
    {
        if (choices.Count == 0)
        {
            await using var clear = EndpointHelpers.Sql(conn, tx, "delete from public.delivery_choices where zone_id = @zone_id and organization_id = @org_id");
            clear.Parameters.AddWithValue("zone_id", zoneId);
            clear.Parameters.AddWithValue("org_id", orgId);
            await clear.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        foreach (var choice in choices)
        {
            await using var save = EndpointHelpers.Sql(conn, tx, """
                insert into public.delivery_choices
                    (organization_id, zone_id, kind, carried_by, charge, free_above, express_minutes, express_from, express_until, express_most_open)
                values (@org_id, @zone_id, @kind, @carried_by, @charge, @free_above, @minutes, @from, @until, @most_open)
                on conflict (organization_id, zone_id, kind) do update
                set carried_by = excluded.carried_by, charge = excluded.charge, free_above = excluded.free_above,
                    express_minutes = excluded.express_minutes, express_from = excluded.express_from,
                    express_until = excluded.express_until, express_most_open = excluded.express_most_open
                """);
            save.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("zone_id", NpgsqlDbType.Uuid, zoneId)
                .AddTyped("kind", NpgsqlDbType.Text, choice.Kind)
                .AddTyped("carried_by", NpgsqlDbType.Text, choice.CarriedBy)
                .AddTyped("charge", NpgsqlDbType.Numeric, choice.Charge)
                .AddTyped("free_above", NpgsqlDbType.Numeric, choice.FreeAbove)
                .AddTyped("minutes", NpgsqlDbType.Smallint, choice.Express?.Minutes)
                .AddTyped("from", NpgsqlDbType.Time, choice.Express?.From)
                .AddTyped("until", NpgsqlDbType.Time, choice.Express?.Until)
                .AddTyped("most_open", NpgsqlDbType.Smallint, choice.Express?.MostOpen);
            await save.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<List<DeliveryAreaResponse>> LoadAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid orgId, Guid? zoneId, CancellationToken cancellationToken)
    {
        var zones = await DeliveryZoneEndpoints.LoadAsync(conn, tx, orgId, zoneId, cancellationToken);
        await using var cmd = new NpgsqlCommand("""
            select z.id, z.usual_rider_user_id, coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1), 'Rider')
            from public.delivery_zones z
            join auth.users u on u.id = z.usual_rider_user_id
            join public.organization_memberships m
                on m.user_id = u.id and m.organization_id = z.organization_id and m.status = 'active'
            where z.organization_id = @org_id and (@zone_id is null or z.id = @zone_id);

            select zone_id, id, days, starts_at, ends_at, cutoff_days_before, cutoff_time, most_orders
            from public.delivery_slots
            where organization_id = @org_id and (@zone_id is null or zone_id = @zone_id)
            order by starts_at, ends_at, id;

            select zone_id, kind, carried_by, charge, free_above, express_minutes, express_from, express_until, express_most_open
            from public.delivery_choices
            where organization_id = @org_id and zone_id is not null and (@zone_id is null or zone_id = @zone_id)
            order by array_position(@kinds, kind);
            """, conn, tx);
        cmd.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("zone_id", NpgsqlDbType.Uuid, zoneId)
            .AddTyped("kinds", NpgsqlDbType.Array | NpgsqlDbType.Text, DeliveryKinds.InArea);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var riders = new Dictionary<Guid, DeliveryRider>();
        while (await reader.ReadAsync(cancellationToken))
        {
            riders[reader.GetGuid(0)] = new DeliveryRider(reader.GetGuid(1), reader.GetString(2));
        }

        var times = new List<(Guid Zone, DeliveryTimeResponse Time)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var slot = DeliveryChoices.ReadSlot(reader, 1);
            times.Add((reader.GetGuid(0), new DeliveryTimeResponse(
                slot.Id, slot.Days, DeliveryChoices.Text(slot.From), DeliveryChoices.Text(slot.Until),
                slot.CutoffDaysBefore, DeliveryChoices.Text(slot.CutoffTime), slot.MostOrders)));
        }

        var choices = new List<(Guid Zone, DeliveryChoiceResponse Choice)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var choice = DeliveryChoices.ReadChoice(reader, 1);
            choices.Add((reader.GetGuid(0), new DeliveryChoiceResponse(
                choice.Kind, choice.CarriedBy, choice.Charge, choice.FreeAbove,
                choice.Express is { } express
                    ? new DeliveryExpressRequest(express.Minutes, DeliveryChoices.Text(express.From), DeliveryChoices.Text(express.Until), express.MostOpen)
                    : null)));
        }

        return [.. zones.Select(z => new DeliveryAreaResponse(
            z.Id, z.Name, z.FacilityId, z.IsActive, riders.GetValueOrDefault(z.Id),
            z.DeliveryDays, z.CutoffDaysBefore, z.CutoffTime, z.MinimumOrderAmount, z.PostalCodes, z.Cities,
            [.. times.Where(t => t.Zone == z.Id).Select(t => t.Time)],
            [.. choices.Where(c => c.Zone == z.Id).Select(c => c.Choice)]))];
    }
}

/// <summary>A whole area as it should be. What's left out is emptied.</summary>
/// <param name="Days">0 (Sunday) to 6. Empty means every day.</param>
/// <param name="CutoffDaysBefore">When orders close for a day. Only used when the area has no times.</param>
/// <param name="Cities">Cities by their short name, from the list of cities.</param>
/// <param name="Choices">Empty keeps the area on a plain date and the brand's old charges.</param>
public sealed record DeliveryAreaRequest(
    string? Name,
    Guid? FacilityId,
    Guid? UsualRiderId,
    List<short>? Days,
    short? CutoffDaysBefore,
    string? CutoffTime,
    decimal? MinimumOrder,
    List<string>? PostalCodes,
    List<string>? Cities,
    bool? IsActive,
    List<DeliveryTimeRequest>? Times,
    List<DeliveryChoiceRequest>? Choices);

/// <param name="Id">Null for a new time.</param>
/// <param name="Days">Empty means every day the area delivers.</param>
/// <param name="CutoffDaysBefore">0 closes on the day itself, 1 the day before.</param>
/// <param name="MostOrders">Null is no limit.</param>
public sealed record DeliveryTimeRequest(
    Guid? Id, List<short>? Days, string? From, string? Until, short? CutoffDaysBefore, string? CutoffTime, int? MostOrders);

/// <param name="Kind">express, today, tomorrow or pick_day.</param>
/// <param name="CarriedBy">own, courier or off.</param>
public sealed record DeliveryChoiceRequest(string? Kind, string? CarriedBy, decimal? Charge, decimal? FreeAbove, DeliveryExpressRequest? Express);

/// <param name="Minutes">How soon an order is promised.</param>
/// <param name="From">HH:mm. Orders are taken from here until <paramref name="Until"/>.</param>
/// <param name="MostOpen">Express stops while this many aren't delivered yet. Null is no limit.</param>
public sealed record DeliveryExpressRequest(short Minutes, string? From, string? Until, short? MostOpen);

public sealed record DeliveryRider(Guid Id, string Name);

/// <param name="Riders">Everyone who can deliver, to pick the usual rider from.</param>
/// <param name="HasCouriers">Couriers are on, so a choice can go to one.</param>
public sealed record DeliveryAreasResponse(IReadOnlyList<DeliveryAreaResponse> Areas, IReadOnlyList<DeliveryRider> Riders, bool HasCouriers);

/// <param name="Choices">Empty for an area nobody has set choices for. Its orders have a date and the old charges.</param>
public sealed record DeliveryAreaResponse(
    Guid Id,
    string Name,
    Guid FacilityId,
    bool IsActive,
    DeliveryRider? UsualRider,
    short[] Days,
    short CutoffDaysBefore,
    string CutoffTime,
    decimal MinimumOrder,
    string[] PostalCodes,
    string[] Cities,
    IReadOnlyList<DeliveryTimeResponse> Times,
    IReadOnlyList<DeliveryChoiceResponse> Choices);

public sealed record DeliveryTimeResponse(
    Guid Id, short[] Days, string From, string Until, short CutoffDaysBefore, string CutoffTime, int? MostOrders);

public sealed record DeliveryChoiceResponse(string Kind, string CarriedBy, decimal Charge, decimal? FreeAbove, DeliveryExpressRequest? Express);
