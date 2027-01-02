using System.Globalization;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// A brand's own riders: how their day is going, the cash they hold, and the days they worked. For the people who give out
/// stops. What a rider is paid isn't here.
/// </summary>
public static partial class RiderEndpoints
{
    private const int MostAtOnce = 62;
    private const int DaysAround = 366;
    private const int MostHandovers = 50;

    private static readonly string[] Dispatchers = DeliveryDispatch.PermissionCodes;

    public static IEndpointRouteBuilder MapRiderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/deliveries/riders").RequireAuthorization().RequireActiveMember().RequireModule(Modules.Riders);
        group.MapGet("/", ListAsync).WithName("ListRiders").RequirePermission(Dispatchers).Produces<RidersResponse>();
        group.MapGet("/{riderId:guid}", GetAsync).WithName("GetRider").RequirePermission(Dispatchers).Produces<RiderResponse>();
        group.MapPut("/{riderId:guid}/days", SetDaysAsync).WithName("SetRiderDays").RequirePermission(Dispatchers).Produces<RiderDaysResponse>();
        group.MapPost("/{riderId:guid}/cash", TakeCashAsync).WithName("TakeRiderCash").RequirePermission(Dispatchers).Produces<CashTakenResponse>().WithIdempotency();
        group.MapPost("/{riderId:guid}/cash/{handoverId:guid}/undo", UndoCashAsync).WithName("UndoRiderCash").RequirePermission(Dispatchers).WithIdempotency();
        group.MapPut("/cash/{paymentId:guid}", MoveCashAsync).WithName("MoveRiderCash").RequirePermission(Dispatchers);
        return app;
    }

    /// <summary>
    /// Everybody whose job is delivering, and anybody else who holds cash, delivered this month or has stops today. Somebody
    /// who left stays while they hold cash.
    /// </summary>
    private const string RidersSql = """
        with brand as (
            select org.id, (now() at time zone coalesce(nullif(org.timezone, ''), 'UTC'))::date as today, upper(btrim(org.currency)) as currency
            from public.organizations org where org.id = @org_id
        ), cash as (
            select c.user_id, sum(c.still_has) as holds, count(*)::integer as orders, min(p.collected_at) as since
            from private.rider_cash(@org_id, @rider_id) c
            join public.payments p on p.id = c.payment_id
            group by c.user_id
        ), given as (
            select h.rider_user_id as user_id, max(h.created_at) as at
            from public.rider_cash_handovers h
            where h.organization_id = @org_id and h.undone_at is null and (@rider_id::uuid is null or h.rider_user_id = @rider_id)
            group by h.rider_user_id
        ), work as (
            select w.user_id, w.day, w.last_at from brand b
            cross join lateral private.rider_work(@org_id, date_trunc('month', b.today)::date, b.today, @rider_id) w
        ), days as (
            select d.user_id, count(*)::integer as worked
            from (
                select w.user_id, w.day from work w
                left join public.rider_days r on r.organization_id = @org_id and r.user_id = w.user_id and r.day = w.day
                where r.day is null or w.last_at > r.updated_at
                union
                select r.user_id, r.day from public.rider_days r, brand b
                where r.organization_id = @org_id and r.is_working and r.day between date_trunc('month', b.today)::date and b.today
                  and (@rider_id::uuid is null or r.user_id = @rider_id)
            ) d
            group by d.user_id
        ), stops as (
            select o.assigned_driver_user_id as user_id, count(*)::integer as stops,
                   count(*) filter (where o.status = 'delivered')::integer as delivered
            from public.sales_orders o, brand b
            where o.organization_id = @org_id and o.assigned_driver_user_id is not null
              and (@rider_id::uuid is null or o.assigned_driver_user_id = @rider_id)
              and (o.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery') and o.target_delivery_date <= b.today
                   or o.status = 'delivered' and o.delivered_at >= @day_start and o.delivered_at < @day_end)
              {0}
            group by o.assigned_driver_user_id
        )
        select u.id, coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1), 'Rider'), nullif(btrim(m.phone), ''),
               coalesce(m.status = 'active' and 'deliveries:complete' = any(codes.held), false), coalesce(m.status = 'deactivated', true),
               coalesce(d.is_working is false, false), coalesce(stops.stops, 0), coalesce(stops.delivered, 0),
               coalesce(cash.holds, 0), coalesce(cash.orders, 0), cash.since, given.at, coalesce(days.worked, 0), b.today, b.currency
        from brand b
        join auth.users u on @rider_id::uuid is null or u.id = @rider_id
        left join public.organization_memberships m on m.organization_id = b.id and m.user_id = u.id
        left join lateral (
            select coalesce(array_agg(code::text), array[]::text[]) as held from private.membership_permission_codes(m.id) code) codes on true
        left join cash on cash.user_id = u.id
        left join given on given.user_id = u.id
        left join days on days.user_id = u.id
        left join stops on stops.user_id = u.id
        left join public.rider_days d on d.organization_id = b.id and d.user_id = u.id and d.day = b.today
        where u.id in (select m.user_id from public.organization_memberships m where m.organization_id = b.id
                       union select c.user_id from cash c)
          and (@rider_id::uuid is not null
               or cash.holds > 0
               or m.status = 'active' and (
                   codes.held @> array['deliveries:complete'] and codes.held <@ array['deliveries:view', 'deliveries:complete']
                   or days.worked > 0 or stops.stops > 0
                   or exists (select 1 from public.delivery_zones z where z.organization_id = b.id and z.usual_rider_user_id = u.id and z.is_active)))
        order by 2, 1;
        """;

    private static readonly string RidersWithStopsSql = RidersSql.Replace("{0}", DeliveryStopFilters.NotAwaitingPrepaid, StringComparison.Ordinal);

    private static async Task<(List<RiderRow> Riders, DateOnly Today, string Currency)> LoadAsync(
        NpgsqlConnection conn, Guid orgId, Guid? riderId, CancellationToken cancellationToken)
    {
        var timezone = await TimezoneAsync(conn, orgId, cancellationToken);
        var today = FarmClock.DateInZone(DateTimeOffset.UtcNow, timezone);
        await using var cmd = new NpgsqlCommand(RidersWithStopsSql, conn);
        cmd.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("rider_id", NpgsqlDbType.Uuid, riderId)
            .AddTyped("day_start", NpgsqlDbType.TimestampTz, FarmClock.ToUtc(today, TimeOnly.MinValue, timezone).ToUniversalTime())
            .AddTyped("day_end", NpgsqlDbType.TimestampTz, FarmClock.ToUtc(today.AddDays(1), TimeOnly.MinValue, timezone).ToUniversalTime());
        var riders = new List<RiderRow>();
        var currency = "INR";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            DateTimeOffset? At(int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<DateTimeOffset>(i);
            riders.Add(new RiderRow(
                reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetBoolean(3), reader.GetBoolean(4),
                reader.GetBoolean(5), reader.GetInt32(6), reader.GetInt32(7), reader.GetDecimal(8), reader.GetInt32(9), At(10), At(11), reader.GetInt32(12)));
            today = reader.GetFieldValue<DateOnly>(13);
            currency = reader.GetString(14);
        }

        return (riders, today, currency);
    }

    private static async Task<IResult> ListAsync(
        HttpContext http, [FromServices] ITenantContext tenant, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var (riders, today, currency) = await LoadAsync(conn, tenant.FarmId.Value, null, cancellationToken);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new RidersResponse(today, currency, riders.Sum(r => r.Holds), riders));
    }

    /// <param name="month">yyyy-MM. Empty for this month.</param>
    private static async Task<IResult> GetAsync(
        Guid riderId,
        string? month,
        HttpContext http,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var first = default(DateOnly);
        if (month is not null && !DateOnly.TryParseExact($"{month}-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out first))
        {
            return EndpointHelpers.Invalid("month", "Say the month like 2027-01.");
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var (riders, today, currency) = await LoadAsync(conn, orgId, riderId, cancellationToken);
        if (riders.Count == 0)
        {
            return NoRider();
        }

        var from = month is null ? new DateOnly(today.Year, today.Month, 1) : first;
        var until = from.AddMonths(1).AddDays(-1);
        await using var cmd = new NpgsqlCommand($"""
            select p.id, p.sales_order_id, upper(so.order_number),
                   case when @all_facilities or so.facility_id = any(@facility_ids) then coalesce(nullif(btrim(so.delivery_recipient_name), ''), c.name) end,
                   p.amount, held.still_has, p.collected_at
            from private.rider_cash(@org_id, @rider_id) held
            join public.payments p on p.id = held.payment_id
            left join public.sales_orders so on so.id = p.sales_order_id and so.organization_id = p.organization_id
            left join public.customers c on c.id = p.customer_id and c.organization_id = p.organization_id
            order by p.collected_at desc, p.id;

            select h.id, h.held, h.counted, h.short, h.note, h.created_at, {NameSql("h.received_by_user_id")}, h.undone_at, {NameSql("h.undone_by_user_id")}
            from public.rider_cash_handovers h
            where h.organization_id = @org_id and h.rider_user_id = @rider_id
            order by h.created_at desc, h.id
            limit @most + 1;

            select d.day, sum(d.delivered)::integer, sum(d.tried)::integer, r.is_working, sum(d.open)::integer,
                   coalesce(r.is_working or max(d.last_at) > r.updated_at, max(d.last_at) is not null), {NameSql("r.set_by_user_id")}, r.updated_at
            from (
                select w.day, w.delivered, w.tried, 0 as open, w.last_at
                from private.rider_work(@org_id, @from, @until, @rider_id) w
                union all
                select m.day, 0, 0, 0, null
                from public.rider_days m
                where m.organization_id = @org_id and m.user_id = @rider_id and m.day between @from and @until
                union all
                select o.target_delivery_date, 0, 0, 1, null
                from public.sales_orders o
                where o.organization_id = @org_id and o.assigned_driver_user_id = @rider_id and o.target_delivery_date between greatest(@from, @today) and @until
                  and o.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery')
                  {DeliveryStopFilters.NotAwaitingPrepaid}
            ) d
            left join public.rider_days r on r.organization_id = @org_id and r.user_id = @rider_id and r.day = d.day
            group by d.day, r.is_working, r.set_by_user_id, r.updated_at
            order by d.day;

            select (coalesce(m.accepted_at, m.created_at) at time zone coalesce(nullif(org.timezone, ''), 'UTC'))::date
            from public.organization_memberships m
            join public.organizations org on org.id = m.organization_id
            where m.organization_id = @org_id and m.user_id = @rider_id;
            """, conn);
        cmd.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("rider_id", NpgsqlDbType.Uuid, riderId)
            .AddTyped("all_facilities", NpgsqlDbType.Boolean, scope.AllFacilities)
            .AddTyped("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, scope.FacilityIds)
            .AddTyped("from", NpgsqlDbType.Date, from)
            .AddTyped("until", NpgsqlDbType.Date, until)
            .AddTyped("today", NpgsqlDbType.Date, today)
            .AddTyped("most", NpgsqlDbType.Integer, MostHandovers);
        var cash = new List<RiderCash>();
        var handovers = new List<RiderHandover>();
        var days = new List<RiderDay>();
        DateOnly? joined = null;
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            while (await reader.ReadAsync(cancellationToken))
            {
                cash.Add(new RiderCash(
                    reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), Text(2), Text(3),
                    reader.GetDecimal(4), reader.GetDecimal(5), reader.GetFieldValue<DateTimeOffset>(6)));
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                handovers.Add(new RiderHandover(
                    reader.GetGuid(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3), Text(4),
                    reader.GetFieldValue<DateTimeOffset>(5), Text(6), reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7), Text(8)));
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                days.Add(new RiderDay(
                    reader.GetFieldValue<DateOnly>(0), reader.GetInt32(1), reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetBoolean(3) ? Worked : Off, reader.GetInt32(4),
                    reader.GetBoolean(5), Text(6), reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7)));
            }

            await reader.NextResultAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0))
            {
                joined = reader.GetFieldValue<DateOnly>(0);
            }
        }

        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new RiderResponse(
            riders[0], today, currency, cash, handovers.Take(MostHandovers).ToList(), handovers.Count > MostHandovers,
            new RiderMonth(from.ToString("yyyy-MM", CultureInfo.InvariantCulture), days.Count(d => d.Day <= today && d.HasWorked), days), joined));
    }

    private const string Worked = "worked";
    private const string Off = "off";

    /// <summary>Writes down days that were different, or takes that back. Nothing that's already given to them is moved.</summary>
    private static async Task<IResult> SetDaysAsync(
        Guid riderId,
        SetRiderDaysRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        var marks = request.Days ?? [];
        if (marks.Count is 0 or > MostAtOnce || marks.Select(d => d.Day).Distinct().Count() != marks.Count)
        {
            return EndpointHelpers.Invalid("days", $"Pick 1 to {MostAtOnce} different days.");
        }

        if (marks.Any(d => d.Mark is not (null or Worked or Off)))
        {
            return EndpointHelpers.Invalid("days", "Say worked or off.");
        }

        var orgId = tenant.FarmId.Value;
        List<RiderDayStops> stops = [];
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            DateOnly today;
            await using (var find = EndpointHelpers.Sql(conn, tx, """
                select (now() at time zone coalesce(nullif(org.timezone, ''), 'UTC'))::date
                from public.organizations org
                join public.organization_memberships m on m.organization_id = org.id and m.user_id = @rider_id
                where org.id = @org_id
                """))
            {
                find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("rider_id", NpgsqlDbType.Uuid, riderId);
                if (await find.ExecuteScalarAsync(cancellationToken) is not { } found)
                {
                    return NoRider();
                }

                today = found is DateOnly date ? date : DateOnly.FromDateTime((DateTime)found);
            }

            if (marks.Any(d => d.Day < today.AddDays(-DaysAround) || d.Day > today.AddDays(DaysAround)))
            {
                return EndpointHelpers.Invalid("days", "Pick days within a year.");
            }

            if (marks.Any(d => d.Mark == Worked && d.Day > today))
            {
                return EndpointHelpers.Invalid("days", "That day hasn't come yet.");
            }

            await using var save = EndpointHelpers.Sql(conn, tx, $"""
                with asked as (
                    select * from unnest(@days, @marks) as a (day, mark)
                ), cleared as (
                    delete from public.rider_days d using asked a
                    where d.organization_id = @org_id and d.user_id = @rider_id and d.day = a.day and a.mark is null
                ), written as (
                    insert into public.rider_days as d (organization_id, user_id, day, is_working, set_by_user_id)
                    select @org_id, @rider_id, a.day, a.mark = '{Worked}', @user_id from asked a where a.mark is not null
                    on conflict (organization_id, user_id, day) do update
                    set is_working = excluded.is_working, set_by_user_id = excluded.set_by_user_id
                )
                select o.target_delivery_date, count(*)::integer
                from public.sales_orders o
                join asked a on a.day = o.target_delivery_date and a.mark = '{Off}'
                where o.organization_id = @org_id and o.assigned_driver_user_id = @rider_id and o.target_delivery_date >= @today
                  and o.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery')
                  {DeliveryStopFilters.NotAwaitingPrepaid}
                group by 1
                order by 1
                """);
            save.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("rider_id", NpgsqlDbType.Uuid, riderId)
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
                .AddTyped("today", NpgsqlDbType.Date, today)
                .AddTyped("days", NpgsqlDbType.Array | NpgsqlDbType.Date, marks.Select(d => d.Day).ToArray())
                .AddTyped("marks", NpgsqlDbType.Array | NpgsqlDbType.Text, marks.Select(d => d.Mark).ToArray());
            await using var reader = await save.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                stops.Add(new RiderDayStops(reader.GetFieldValue<DateOnly>(0), reader.GetInt32(1)));
            }

            return Results.Ok(new RiderDaysResponse(stops));
        }, cancellationToken);
        if (EndpointHelpers.IsSuccess(saved))
        {
            Publish(realtime, orgId, riderId);
        }

        return saved;
    }

    private static string NameSql(string user) => $"""
        (select coalesce(nullif(btrim(n.display_name), ''), split_part(a.email, '@', 1))
         from auth.users a
         left join public.organization_memberships n on n.user_id = a.id and n.organization_id = @org_id
         where a.id = {user})
        """;

    private static async Task<string?> TimezoneAsync(NpgsqlConnection conn, Guid orgId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("select timezone from public.organizations where id = @org_id", conn);
        cmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>Other screens that show riders look again.</summary>
    private static void Publish(IRealtimeEventService realtime, Guid orgId, Guid? riderId) =>
        realtime.Publish(orgId, "delivery.updated", new { riderId });

    private static IResult NoRider() => EndpointHelpers.NotFound("That rider isn't in this team.");

    private static IResult Conflict(string detail, string code, IDictionary<string, object?>? more = null) => Results.Problem(
        title: "Something changed",
        detail: detail,
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?>(more ?? new Dictionary<string, object?>()) { ["code"] = code });
}

/// <param name="Today">The day it is where the brand is.</param>
/// <param name="Holds">What all riders hold together.</param>
public sealed record RidersResponse(DateOnly Today, string Currency, decimal Holds, IReadOnlyList<RiderRow> Riders);

/// <param name="CanDeliver">False for somebody who left, is paused or lost the right, but still has something here.</param>
/// <param name="HasLeft">Not in the team any more.</param>
/// <param name="Stops">What they have today, done or not.</param>
/// <param name="Holds">The cash they have to bring back.</param>
/// <param name="HeldOrders">How many payments that cash came from.</param>
/// <param name="HoldsSince">When they took the oldest of it.</param>
/// <param name="LastHandover">When they last handed cash over.</param>
/// <param name="DaysWorked">This month, up to today.</param>
public sealed record RiderRow(
    Guid Id, string Name, string? Phone, bool CanDeliver, bool HasLeft, bool IsOffToday, int Stops, int Delivered,
    decimal Holds, int HeldOrders, DateTimeOffset? HoldsSince, DateTimeOffset? LastHandover, int DaysWorked);

/// <param name="Cash">The payments they still hold, newest first.</param>
/// <param name="Handovers">Newest first.</param>
/// <param name="Joined">When they joined the team. Null once they left.</param>
public sealed record RiderResponse(
    RiderRow Rider, DateOnly Today, string Currency, IReadOnlyList<RiderCash> Cash,
    IReadOnlyList<RiderHandover> Handovers, bool HasMoreHandovers, RiderMonth Month, DateOnly? Joined);

/// <param name="Customer">Null for an order of a place the caller can't see.</param>
/// <param name="StillHas">Less than <paramref name="Amount"/> when part of it was handed over.</param>
public sealed record RiderCash(
    Guid PaymentId, Guid? OrderId, string? OrderNumber, string? Customer, decimal Amount, decimal StillHas, DateTimeOffset At);

/// <param name="Held">What it was counted against.</param>
/// <param name="Short">How much was missing. Below zero when there was more than they held.</param>
public sealed record RiderHandover(
    Guid Id, decimal Held, decimal Counted, decimal Short, string? Note, DateTimeOffset At, string? ReceivedBy, DateTimeOffset? UndoneAt, string? UndoneBy)
{
    /// <summary>What stayed with them, for change.</summary>
    public decimal Kept => Held - Counted - Short;
}

/// <param name="Month">yyyy-MM.</param>
/// <param name="Worked">Days worked, up to today.</param>
/// <param name="Days">Only the days with something in them.</param>
public sealed record RiderMonth(string Month, int Worked, IReadOnlyList<RiderDay> Days);

/// <param name="Mark">worked or off, when staff wrote it down.</param>
/// <param name="OpenStops">What they still have to deliver that day.</param>
/// <param name="HasWorked">Staff said so, or something was delivered or tried. On a day off, only when that came after it was written down.</param>
public sealed record RiderDay(
    DateOnly Day, int Delivered, int Tried, string? Mark, int OpenStops, bool HasWorked, string? MarkedBy, DateTimeOffset? MarkedAt);

public sealed record SetRiderDaysRequest(IReadOnlyList<RiderDayMark>? Days);

/// <param name="Mark">worked, off, or null to take back what was written down.</param>
public sealed record RiderDayMark(DateOnly Day, string? Mark);

/// <param name="Stops">The days off they still have stops on.</param>
public sealed record RiderDaysResponse(IReadOnlyList<RiderDayStops> Stops);

public sealed record RiderDayStops(DateOnly Day, int Stops);
