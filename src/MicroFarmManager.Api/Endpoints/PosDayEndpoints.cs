using System.Security.Claims;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The shop's day. On the device, staff start it, write down cash put in and taken out, count and close. In the panel, the
/// owner reads every day. The device names each thing it sends, so sending one again changes nothing, and what it did
/// without internet comes later with the time it was done.
/// </summary>
public static class PosDayEndpoints
{
    private const int MaxReason = 120;
    private const int MaxNote = 300;
    private const int MostDays = 30;

    public static IEndpointRouteBuilder MapPosDayEndpoints(this IEndpointRouteBuilder app)
    {
        var device = app.MapGroup($"{PosDevices.Path}/days").RequireAuthorization(PosDevices.Policy).RequirePosSwitchedOn();
        device.MapPost("/", StartAsync).WithName("StartPosDay").Produces<PosOpenDayResponse>();
        device.MapPost("/{id:guid}/cash", MoveCashAsync).WithName("MovePosCash").Produces<PosOpenDayResponse>();
        device.MapPost("/{id:guid}/cash/{entryId:guid}/remove", RemoveCashAsync).WithName("RemovePosCash").Produces<PosOpenDayResponse>();
        device.MapPost("/{id:guid}/count", CountAsync).WithName("CountPosCash").Produces<PosDayResponse>();
        device.MapPost("/{id:guid}/close", CloseAsync).WithName("ClosePosDay").Produces<PosDayResponse>();

        var panel = app.MapGroup("/api/v1/pos-days").RequireAuthorization().RequireActiveMember().RequireModule(Modules.Pos);
        panel.MapGet("/", ListAsync).WithName("ListPosDays").RequirePermission("analytics:financial_view", "analytics:view").Produces<PosDaysResponse>();
        panel.MapGet("/{id:guid}", GetAsync).WithName("GetPosDay").RequirePermission("analytics:financial_view", "analytics:view")
            .Produces<PosDayDetailsResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        return app;
    }

    // --- On the device ---

    /// <summary>Starts the day. When one is open already, that's the answer, so a counter never has two.</summary>
    private static Task<IResult> StartAsync(
        PosStartDayRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (request.Id == Guid.Empty || !IsMoney(request.OpeningCash))
        {
            return Task.FromResult(EndpointHelpers.Invalid(nameof(request.OpeningCash), "Enter the cash in the drawer. 0 if there's none."));
        }

        return DoAsync(dataSource, user, tenant, request, async (conn, tx, orgId, counterId, person, at) =>
        {
            await using (var wait = EndpointHelpers.Sql(conn, tx, "select pg_advisory_xact_lock(hashtextextended('pos_day:' || @counter_id, 0))"))
            {
                wait.Parameters.AddTyped("counter_id", NpgsqlDbType.Text, counterId.ToString());
                await wait.ExecuteNonQueryAsync(cancellationToken);
            }

            // Never before the last one was closed, or a sale could be in both.
            await using var start = EndpointHelpers.Sql(conn, tx, """
                insert into public.pos_days (id, organization_id, counter_id, opened_at, opened_by, opening_cash)
                select @id, @org_id, @counter_id,
                       greatest(@at, (select max(d.closed_at) from public.pos_days d where d.counter_id = @counter_id and d.organization_id = @org_id)),
                       @staff_id, @cash
                where not exists (select 1 from public.pos_days d where d.id = @id)
                  and not exists (select 1 from public.pos_days d where d.counter_id = @counter_id and d.organization_id = @org_id and d.closed_at is null)
                """);
            start.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, request.Id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("counter_id", NpgsqlDbType.Uuid, counterId)
                .AddTyped("at", NpgsqlDbType.TimestampTz, at)
                .AddTyped("staff_id", NpgsqlDbType.Uuid, person.Id)
                .AddTyped("cash", NpgsqlDbType.Numeric, request.OpeningCash);
            await start.ExecuteNonQueryAsync(cancellationToken);
            return await AtCounterAsync(conn, tx, orgId, counterId, cancellationToken);
        }, cancellationToken);
    }

    private static Task<IResult> MoveCashAsync(
        Guid id,
        PosCashRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (request.Id == Guid.Empty || request.Kind is not (PosDays.In or PosDays.Out))
        {
            return Task.FromResult(EndpointHelpers.Invalid(nameof(request.Kind), "Cash goes in or out."));
        }

        if (!IsMoney(request.Amount) || request.Amount == 0)
        {
            return Task.FromResult(EndpointHelpers.Invalid(nameof(request.Amount), "Enter how much."));
        }

        if (EndpointHelpers.TrimOrNull(request.Reason) is not { Length: <= MaxReason } reason)
        {
            return Task.FromResult(EndpointHelpers.Invalid(nameof(request.Reason), $"Say what it's for, in up to {MaxReason} letters."));
        }

        return DoAsync(dataSource, user, tenant, request, async (conn, tx, orgId, counterId, person, at) =>
        {
            if (await HoldAsync(conn, tx, orgId, counterId, id, cancellationToken) is not { } day)
            {
                return NoDay();
            }

            if (IsOver(day, request.Late, at))
            {
                return DayClosed();
            }

            await using var save = EndpointHelpers.Sql(conn, tx, """
                insert into public.pos_cash_entries (id, organization_id, day_id, staff_id, kind, amount, reason, happened_at)
                values (@id, @org_id, @day_id, @staff_id, @kind, @amount, @reason, @at)
                on conflict (id) do nothing
                """);
            save.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, request.Id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("day_id", NpgsqlDbType.Uuid, id)
                .AddTyped("staff_id", NpgsqlDbType.Uuid, person.Id)
                .AddTyped("kind", NpgsqlDbType.Text, request.Kind)
                .AddTyped("amount", NpgsqlDbType.Numeric, request.Amount)
                .AddTyped("reason", NpgsqlDbType.Text, reason)
                .AddTyped("at", NpgsqlDbType.TimestampTz, at < day.OpenedAt ? day.OpenedAt : at);
            await save.ExecuteNonQueryAsync(cancellationToken);
            return await AtCounterAsync(conn, tx, orgId, counterId, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>Something written down by mistake. The owner still sees it, and who took it off.</summary>
    private static Task<IResult> RemoveCashAsync(
        Guid id,
        Guid entryId,
        PosRemoveCashRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        DoAsync(dataSource, user, tenant, request, async (conn, tx, orgId, counterId, person, at) =>
        {
            if (await HoldAsync(conn, tx, orgId, counterId, id, cancellationToken) is not { } day)
            {
                return NoDay();
            }

            if (IsOver(day, request.Late, at))
            {
                return DayClosed();
            }

            await using var remove = EndpointHelpers.Sql(conn, tx, """
                update public.pos_cash_entries set removed_at = @at, removed_by = @staff_id
                where id = @id and day_id = @day_id and organization_id = @org_id and removed_at is null
                """);
            remove.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, entryId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("day_id", NpgsqlDbType.Uuid, id)
                .AddTyped("staff_id", NpgsqlDbType.Uuid, person.Id)
                .AddTyped("at", NpgsqlDbType.TimestampTz, at);
            await remove.ExecuteNonQueryAsync(cancellationToken);
            return await AtCounterAsync(conn, tx, orgId, counterId, cancellationToken);
        }, cancellationToken);

    /// <summary>
    /// Staff say what they counted, and only then hear what should be there. Each count is kept, so the owner sees when
    /// somebody counted again.
    /// </summary>
    private static Task<IResult> CountAsync(
        Guid id,
        PosCountRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (request.Id == Guid.Empty || !IsMoney(request.Counted))
        {
            return Task.FromResult(EndpointHelpers.Invalid(nameof(request.Counted), "Enter the cash you counted. 0 if there's none."));
        }

        return DoAsync(dataSource, user, tenant, request, async (conn, tx, orgId, counterId, person, at) =>
        {
            if (await HoldAsync(conn, tx, orgId, counterId, id, cancellationToken) is not { } held)
            {
                return NoDay();
            }

            var day = (await PosDays.LoadAsync(conn, tx, orgId, id, cancellationToken))!;
            if (day.Counts.FirstOrDefault(c => c.Id == request.Id) is { } before)
            {
                return Results.Ok(PosDayResponse.From(day, before.Counted));
            }

            if (held.ClosedAt is not null)
            {
                return DayClosed();
            }

            await using var save = EndpointHelpers.Sql(conn, tx, """
                insert into public.pos_cash_counts (id, organization_id, day_id, staff_id, counted, expected, counted_at)
                values (@id, @org_id, @day_id, @staff_id, @counted, @expected, @at)
                """);
            save.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, request.Id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("day_id", NpgsqlDbType.Uuid, id)
                .AddTyped("staff_id", NpgsqlDbType.Uuid, person.Id)
                .AddTyped("counted", NpgsqlDbType.Numeric, request.Counted)
                // Nobody was shown anything when it was counted without internet.
                .AddTyped("expected", NpgsqlDbType.Numeric, request.IsNow() ? day.Expected : null)
                .AddTyped("at", NpgsqlDbType.TimestampTz, at < held.OpenedAt ? held.OpenedAt : at);
            await save.ExecuteNonQueryAsync(cancellationToken);
            return Results.Ok(PosDayResponse.From(day, request.Counted!.Value));
        }, cancellationToken);
    }

    /// <summary>
    /// Closes the day with a count. The day ends at the moment of that count, so what's sold after it is never missing from
    /// the drawer.
    /// </summary>
    private static Task<IResult> CloseAsync(
        Guid id,
        PosCloseDayRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (!IsMoney(request.Left))
        {
            return Task.FromResult(EndpointHelpers.Invalid(nameof(request.Left), "Enter how much stays in the drawer. 0 if none does."));
        }

        var note = EndpointHelpers.TrimOrNull(request.Note);
        if (note is { Length: > MaxNote })
        {
            return Task.FromResult(EndpointHelpers.Invalid(nameof(request.Note), $"Keep the note to {MaxNote} letters."));
        }

        return DoAsync(dataSource, user, tenant, request, async (conn, tx, orgId, counterId, person, _) =>
        {
            if (await HoldAsync(conn, tx, orgId, counterId, id, cancellationToken) is not { } held)
            {
                return NoDay();
            }

            var day = (await PosDays.LoadAsync(conn, tx, orgId, id, cancellationToken))!;
            var count = day.Counts.FirstOrDefault(c => c.Id == request.CountId);
            if (held.ClosedAt is not null)
            {
                return count is not null && count.At == held.ClosedAt ? Results.Ok(PosDayResponse.From(day, count.Counted)) : DayClosed();
            }

            if (count is null || (request.IsNow() && await HasMovedSinceAsync(conn, tx, orgId, day, count.At, cancellationToken)))
            {
                return PosProblems.Conflict("count_again", "Count the cash again", "Something was sold or moved since it was counted.");
            }

            if (request.Left > count.Counted)
            {
                return EndpointHelpers.Invalid(nameof(request.Left), $"That's more than the {EndpointHelpers.MoneyText(count.Counted, day.Currency)} you counted.");
            }

            await using var close = EndpointHelpers.Sql(conn, tx, """
                update public.pos_days
                set closed_at = @at, closed_by = @staff_id, counted_cash = @counted, left_in_drawer = @left, note = @note
                where id = @id and organization_id = @org_id
                """);
            close.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("at", NpgsqlDbType.TimestampTz, count.At)
                .AddTyped("staff_id", NpgsqlDbType.Uuid, person.Id)
                .AddTyped("counted", NpgsqlDbType.Numeric, count.Counted)
                .AddTyped("left", NpgsqlDbType.Numeric, request.Left)
                .AddTyped("note", NpgsqlDbType.Text, note);
            await close.ExecuteNonQueryAsync(cancellationToken);
            return Results.Ok(PosDayResponse.From((await PosDays.LoadAsync(conn, tx, orgId, id, cancellationToken))!, count.Counted));
        }, cancellationToken);
    }

    private sealed record HeldDay(DateTimeOffset OpenedAt, DateTimeOffset? ClosedAt);

    private delegate Task<IResult> Step(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid counterId, PosPerson person, DateTimeOffset at);

    /// <summary>Finds out who does it and when, and runs it in one transaction.</summary>
    private static Task<IResult> DoAsync(
        NpgsqlDataSource dataSource, ClaimsPrincipal user, ITenantContext tenant, IPosStaffAction action, Step step, CancellationToken cancellationToken)
    {
        var (deviceId, counterId) = PosDevices.Of(user);
        var orgId = tenant.FarmId.Value;
        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, null, async (conn, tx) =>
        {
            PosPerson person;
            DateTimeOffset at;
            if (action.Late is { } late)
            {
                // By our clock when it's done now. Otherwise a clock that's ahead can't put it in the future, and one that lost
                // its date can't put it years back.
                await using var find = EndpointHelpers.Sql(conn, tx, """
                    select s.id, s.name, s.kind, case when @is_now or @at < now() - interval '1 year' then now() else least(@at, now()) end,
                           (select c.id from public.pos_counters c join public.pos_devices d on d.id = @device_id and d.organization_id = c.organization_id
                            where c.id = @counter_id and c.organization_id = s.organization_id and @at < d.created_at)
                    from public.pos_staff s where s.id = @id and s.organization_id = @org_id
                    """);
                find.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, late.StaffId)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("device_id", NpgsqlDbType.Uuid, deviceId)
                    .AddTyped("counter_id", NpgsqlDbType.Uuid, late.CounterId)
                    .AddTyped("is_now", NpgsqlDbType.Boolean, late.IsNow)
                    .AddTyped("at", NpgsqlDbType.TimestampTz, late.At.ToUniversalTime());
                await using var reader = await find.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return EndpointHelpers.Invalid(nameof(late.StaffId), "Say who did it.");
                }

                person = new PosPerson(reader.GetGuid(0), reader.GetString(1).Trim(), reader.GetString(2));
                at = reader.GetFieldValue<DateTimeOffset>(3);
                // Done before this device was moved to the counter it's at now.
                counterId = reader.IsDBNull(4) ? counterId : reader.GetGuid(4);
            }
            else
            {
                if (await PosSales.SellerAsync(conn, tx, orgId, deviceId, action.UnlockId ?? Guid.Empty, PosEndpoints.LongestUnlockHours, cancellationToken) is not { } opened)
                {
                    return PosProblems.Refused("locked", "The POS is locked", "Enter your PIN again.");
                }

                person = opened;
                await using var clock = EndpointHelpers.Sql(conn, tx, "select now()");
                at = new DateTimeOffset((DateTime)(await clock.ExecuteScalarAsync(cancellationToken))!, TimeSpan.Zero);
            }

            return await step(conn, tx, orgId, counterId, person, at);
        }, cancellationToken);
    }

    /// <summary>Whether whoever did it is still there for the answer.</summary>
    private static bool IsNow(this IPosStaffAction action) => action.Late is not { IsNow: false };

    /// <summary>This counter's day, held so nothing else changes it meanwhile.</summary>
    private static async Task<HeldDay?> HoldAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid counterId, Guid dayId, CancellationToken cancellationToken)
    {
        await using var hold = EndpointHelpers.Sql(conn, tx, """
            select opened_at, closed_at from public.pos_days
            where id = @id and organization_id = @org_id and counter_id = @counter_id
            for update
            """);
        hold.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, dayId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("counter_id", NpgsqlDbType.Uuid, counterId);
        await using var reader = await hold.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new HeldDay(reader.GetFieldValue<DateTimeOffset>(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1))
            : null;
    }

    /// <summary>A closed day takes nothing more, except what was done before it closed and only reached us now.</summary>
    private static bool IsOver(HeldDay day, PosLate? late, DateTimeOffset at) => day.ClosedAt is { } closed && (late is null || at > closed);

    private static async Task<bool> HasMovedSinceAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, PosDay day, DateTimeOffset countedAt, CancellationToken cancellationToken)
    {
        if (day.Cash.Any(c => c.At > countedAt || c.RemovedAt > countedAt))
        {
            return true;
        }

        await using var find = EndpointHelpers.Sql(conn, tx, """
            select exists (select 1 from public.sales_orders o
                           where o.pos_counter_id = @counter_id and o.organization_id = @org_id and o.created_at >= @at)
                -- Something was given back since, or the owner said that one of the day's returns never was.
                or exists (select 1 from public.order_refunds r
                           where r.pos_counter_id = @counter_id and r.organization_id = @org_id and r.created_at >= @opened_at
                             and (r.created_at >= @at
                                  or exists (select 1 from public.order_refund_payments m
                                             where m.refund_id = r.id and m.organization_id = r.organization_id
                                               and m.status = 'taken_back' and m.settled_at >= @at)))
            """);
        find.Parameters
            .AddTyped("counter_id", NpgsqlDbType.Uuid, day.CounterId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("opened_at", NpgsqlDbType.TimestampTz, day.OpenedAt.ToUniversalTime())
            .AddTyped("at", NpgsqlDbType.TimestampTz, countedAt.ToUniversalTime());
        return await find.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<IResult> AtCounterAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid counterId, CancellationToken cancellationToken)
    {
        var (day, last) = await PosDays.AtCounterAsync(conn, tx, organizationId, counterId, cancellationToken);
        return Results.Ok(new PosOpenDayResponse(day, last));
    }

    private static IResult NoDay() => PosProblems.Conflict("no_day", "Start the day first", "This counter has no such day. Start one.");

    private static IResult DayClosed() => PosProblems.Conflict("day_closed", "The day is closed", "This day was closed already. Start a new one.");

    private static bool IsMoney(decimal? value) => value is >= 0 and <= PosSales.MostMoney && decimal.Round(value.Value, 2) == value;

    // --- In the panel ---

    /// <summary>The newest days first, a page at a time.</summary>
    private static async Task<IResult> ListAsync(
        Guid? counterId,
        DateTimeOffset? before,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            with page as (
                select d.* from public.pos_days d
                where d.organization_id = @org_id and (@counter_id::uuid is null or d.counter_id = @counter_id)
                  and (@before::timestamptz is null or d.opened_at < @before)
                order by d.opened_at desc
                limit @most + 1
            )
            select d.id, c.name, f.name, d.opened_at, s.name, d.closed_at, e.name, d.opening_cash, d.counted_cash, d.left_in_drawer,
                   m.cash_in, m.cash_out + b.cash, x.*
            from page d
            join public.pos_counters c on c.id = d.counter_id and c.organization_id = d.organization_id
            join public.facilities f on f.id = c.facility_id and f.organization_id = c.organization_id
            join public.pos_staff s on s.id = d.opened_by and s.organization_id = d.organization_id
            left join public.pos_staff e on e.id = d.closed_by and e.organization_id = d.organization_id
            cross join lateral (
                select coalesce(sum(t.amount) filter (where t.kind = 'in'), 0) as cash_in, coalesce(sum(t.amount) filter (where t.kind = 'out'), 0) as cash_out
                from public.pos_cash_entries t where t.day_id = d.id and t.organization_id = d.organization_id and t.removed_at is null
            ) m
            cross join lateral private.pos_counter_returns(d.organization_id, d.counter_id, d.opened_at, d.closed_at) b
            cross join lateral (
                select coalesce(sum(w.sales), 0)::integer, coalesce(sum(w.taken), 0), coalesce(sum(w.cash), 0), coalesce(sum(w.upi), 0),
                       coalesce(sum(w.card), 0), coalesce(sum(w.discount), 0)
                from private.pos_counter_sales(d.organization_id, d.counter_id, d.opened_at, d.closed_at) w
            ) x
            order by d.opened_at desc;

            select c.id, c.name from public.pos_counters c
            where c.organization_id = @org_id and exists (select 1 from public.pos_days d where d.counter_id = c.id and d.organization_id = c.organization_id)
            order by c.created_at, c.letter;
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("counter_id", NpgsqlDbType.Uuid, counterId)
            .AddTyped("before", NpgsqlDbType.TimestampTz, before?.ToUniversalTime())
            .AddTyped("most", NpgsqlDbType.Integer, MostDays);
        var items = new List<PosDayRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var sales = PosDays.ReadSales(reader, 12);
            decimal? counted = reader.IsDBNull(8) ? null : reader.GetDecimal(8);
            var expected = reader.GetDecimal(7) + sales.Cash + reader.GetDecimal(10) - reader.GetDecimal(11);
            items.Add(new PosDayRow(
                reader.GetGuid(0),
                reader.GetString(1).Trim(),
                reader.GetString(2).Trim(),
                reader.GetFieldValue<DateTimeOffset>(3),
                reader.GetString(4).Trim(),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                reader.IsDBNull(6) ? null : reader.GetString(6).Trim(),
                sales.Count,
                sales.Taken,
                expected,
                counted,
                counted - expected));
        }

        await reader.NextResultAsync(cancellationToken);
        var counters = new List<PosDayCounter>();
        while (await reader.ReadAsync(cancellationToken))
        {
            counters.Add(new PosDayCounter(reader.GetGuid(0), reader.GetString(1).Trim()));
        }

        return Results.Ok(new PosDaysResponse(items.Take(MostDays).ToList(), items.Count > MostDays, counters));
    }

    private static async Task<IResult> GetAsync(
        Guid id, [FromServices] ITenantContext tenant, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await PosDays.LoadAsync(conn, null, orgId, id, cancellationToken) is not { } day)
        {
            return EndpointHelpers.NotFound("That day isn't there.");
        }

        // What was sold or given back between the last day's count and this one's start is in no day, so the owner sees it here.
        await using var before = new NpgsqlCommand("""
            with last as (
                select d.closed_at, d.left_in_drawer from public.pos_days d
                where d.counter_id = @counter_id and d.organization_id = @org_id and d.closed_at <= @opened_at
                order by d.opened_at desc
                limit 1
            ), sold as (
                select coalesce(sum(x.sales), 0)::integer, coalesce(sum(x.taken), 0), coalesce(sum(x.cash), 0), coalesce(sum(x.upi), 0),
                       coalesce(sum(x.card), 0), coalesce(sum(x.discount), 0)
                from private.pos_counter_sales(@org_id, @counter_id, (select l.closed_at from last l), @opened_at) x
            )
            select s.*, b.*, (select l.left_in_drawer from last l)
            from sold s
            cross join private.pos_counter_returns(@org_id, @counter_id, (select l.closed_at from last l), @opened_at) b
            """, conn);
        before.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("counter_id", NpgsqlDbType.Uuid, day.CounterId)
            .AddTyped("opened_at", NpgsqlDbType.TimestampTz, day.OpenedAt.ToUniversalTime());
        await using var reader = await before.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return Results.Ok(new PosDayDetailsResponse(
            day.Counter, day.Shop, PosDayResponse.From(day, day.Counted), day.Cash, day.Counts, PosDays.ReadSales(reader, 0),
            reader.IsDBNull(11) ? null : reader.GetDecimal(11), day.Returns, PosDays.ReadGivenBack(reader, 6)));
    }
}

/// <summary>Something a person at the counter did: with internet by their unlock, or earlier without it.</summary>
internal interface IPosStaffAction
{
    Guid? UnlockId { get; }

    PosLate? Late { get; }
}

/// <summary>Set for something done without internet, or whose first try got no answer, or by somebody the device let in on its own.</summary>
/// <param name="StaffId">Who did it. The device checked their PIN.</param>
/// <param name="At">When.</param>
/// <param name="CounterId">Where the device was then. It only matters when the device was moved to another counter since.</param>
/// <param name="IsNow">They entered their PIN without internet, and it's back: this is done now, and they wait for the answer.</param>
public sealed record PosLate(Guid StaffId, DateTimeOffset At, Guid? CounterId = null, bool IsNow = false);

/// <param name="Id">Made by the device. Sending the same one again gives the same day.</param>
public sealed record PosStartDayRequest(Guid Id, decimal? OpeningCash, Guid? UnlockId = null, PosLate? Late = null) : IPosStaffAction;

/// <param name="Kind">in or out.</param>
/// <param name="Reason">What it's for.</param>
public sealed record PosCashRequest(Guid Id, string? Kind, decimal? Amount, string? Reason, Guid? UnlockId = null, PosLate? Late = null)
    : IPosStaffAction;

public sealed record PosRemoveCashRequest(Guid? UnlockId = null, PosLate? Late = null) : IPosStaffAction;

public sealed record PosCountRequest(Guid Id, decimal? Counted, Guid? UnlockId = null, PosLate? Late = null) : IPosStaffAction;

/// <param name="CountId">The count it closes with.</param>
/// <param name="Left">How much stays in the drawer for the next day.</param>
/// <param name="Note">Such as why it was short. Optional.</param>
public sealed record PosCloseDayRequest(Guid CountId, decimal? Left, string? Note, Guid? UnlockId = null, PosLate? Late = null)
    : IPosStaffAction;

/// <param name="Day">Null when no day is open.</param>
/// <param name="LastClose">Null before the first one is closed.</param>
public sealed record PosOpenDayResponse(PosOpenDay? Day, PosLastClose? LastClose);

/// <summary>A day added up. The device gets it once the cash is counted.</summary>
/// <param name="Expected">
/// What should be in the drawer: what it started with, cash sales, cash put in, less cash taken out and cash given back.
/// </param>
/// <param name="Difference">Counted less expected: below zero is short, above is over. Null before it's counted.</param>
/// <param name="Left">What stays for the next day. Null until it's closed.</param>
public sealed record PosDayResponse(
    Guid Id,
    DateTimeOffset OpenedAt,
    string OpenedBy,
    DateTimeOffset? ClosedAt,
    string? ClosedBy,
    PosDaySales Sales,
    IReadOnlyList<PosDaySeller> Sellers,
    decimal OpeningCash,
    decimal CashIn,
    decimal CashOut,
    decimal Expected,
    decimal? Counted,
    decimal? Difference,
    decimal? Left,
    string? Note,
    PosDayGivenBack GivenBack)
{
    internal static PosDayResponse From(PosDay day, decimal? counted) => new(
        day.Id, day.OpenedAt, day.OpenedBy, day.ClosedAt, day.ClosedBy, day.Sales, day.Sellers, day.OpeningCash, day.CashIn, day.CashOut,
        day.Expected, counted, counted - day.Expected, day.LeftInDrawer, day.Note, day.GivenBack);
}

public sealed record PosDayRow(
    Guid Id,
    string Counter,
    string Shop,
    DateTimeOffset OpenedAt,
    string OpenedBy,
    DateTimeOffset? ClosedAt,
    string? ClosedBy,
    int Sales,
    decimal Taken,
    decimal Expected,
    decimal? Counted,
    decimal? Difference);

public sealed record PosDayCounter(Guid Id, string Name);

/// <param name="HasMore">Ask again with <c>before</c> set to the last one's start.</param>
/// <param name="Counters">The ones that have had a day, for the filter.</param>
public sealed record PosDaysResponse(IReadOnlyList<PosDayRow> Items, bool HasMore, IReadOnlyList<PosDayCounter> Counters);

/// <param name="Cash">Every time cash was put in or taken out, with the ones taken off as a mistake.</param>
/// <param name="Counts">Every count. More than one means somebody counted again.</param>
/// <param name="Before">What was sold after the last day closed and before this one started. It's in no day.</param>
/// <param name="LeftBefore">What the last day left in the drawer. Null on the first day.</param>
/// <param name="Returns">Each return of the day.</param>
/// <param name="GivenBackBefore">As <paramref name="Before"/>, for what was given back.</param>
public sealed record PosDayDetailsResponse(
    string Counter,
    string Shop,
    PosDayResponse Day,
    IReadOnlyList<PosDayCash> Cash,
    IReadOnlyList<PosDayCount> Counts,
    PosDaySales Before,
    decimal? LeftBefore,
    IReadOnlyList<PosDayReturn> Returns,
    PosDayGivenBack GivenBackBefore);
