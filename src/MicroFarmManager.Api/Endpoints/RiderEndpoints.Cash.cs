using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Cash riders bring back to the shop.</summary>
public static partial class RiderEndpoints
{
    private const int MostNote = 300;
    private const decimal MostMoney = 10_000_000m;

    /// <summary>
    /// Staff counted what the rider brought. They hold nothing afterwards, or what they keep for change. What's missing or
    /// over is written down with a note, and is never taken from their pay.
    /// </summary>
    private static async Task<IResult> TakeCashAsync(
        Guid riderId,
        TakeCashRequest request,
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

        if (request.Held is not { } held || !IsMoney(held))
        {
            return EndpointHelpers.Invalid("held", "Say how much they held.");
        }

        if (request.Counted is not { } counted || !IsMoney(counted))
        {
            return EndpointHelpers.Invalid("counted", "Enter the cash you counted.");
        }

        var keeps = request.Keeps ?? 0m;
        if (!IsMoney(keeps) || keeps > Math.Max(held - counted, 0m))
        {
            return EndpointHelpers.Invalid("keeps", "They can't keep more than what's left.");
        }

        var missing = held - counted - keeps;
        if (counted == 0 && missing == 0)
        {
            return EndpointHelpers.Invalid("counted", "Enter the cash you counted.");
        }

        var note = EndpointHelpers.TrimOrNull(request.Note);
        if (note is { Length: > MostNote })
        {
            return EndpointHelpers.Invalid("note", $"Keep it to {MostNote} characters.");
        }

        // Nobody hands over paise, so less than one rupee needs no word.
        if (Math.Abs(missing) >= 1 && note is null)
        {
            return EndpointHelpers.Invalid("note", "Say what happened.");
        }

        var orgId = tenant.FarmId.Value;
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            await HoldCashAsync(conn, tx, orgId, riderId, cancellationToken);
            var now = await HoldsAsync(conn, tx, orgId, riderId, cancellationToken);
            if (now <= 0)
            {
                return Conflict("They hold no cash now.", "nothing_held", new Dictionary<string, object?> { ["holds"] = 0m });
            }

            // What came in while it was counted stays with them. Less than that means somebody took or moved some of it.
            if (now < held)
            {
                return Conflict("What they hold changed while you were counting.", "cash_changed", new Dictionary<string, object?> { ["holds"] = now });
            }

            await using var save = EndpointHelpers.Sql(conn, tx, """
                insert into public.rider_cash_handovers (organization_id, rider_user_id, held, counted, short, note, received_by_user_id, created_at)
                values (@org_id, @rider_id, @held, @counted, @short, @note, @user_id, clock_timestamp())
                returning id
                """);
            save.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("rider_id", NpgsqlDbType.Uuid, riderId)
                .AddTyped("held", NpgsqlDbType.Numeric, held)
                .AddTyped("counted", NpgsqlDbType.Numeric, counted)
                .AddTyped("short", NpgsqlDbType.Numeric, missing)
                .AddTyped("note", NpgsqlDbType.Text, note)
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId);
            return Results.Ok(new CashTakenResponse((Guid)(await save.ExecuteScalarAsync(cancellationToken))!, now - held + keeps));
        }, cancellationToken);
        if (EndpointHelpers.IsSuccess(saved))
        {
            Publish(realtime, orgId, riderId);
        }

        return saved;
    }

    /// <summary>The cash goes back to the rider. Only the newest one, so the list never changes in the middle.</summary>
    private static async Task<IResult> UndoCashAsync(
        Guid riderId,
        Guid handoverId,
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

        var orgId = tenant.FarmId.Value;
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            await HoldCashAsync(conn, tx, orgId, riderId, cancellationToken);
            await using (var find = EndpointHelpers.Sql(conn, tx, """
                select h.undone_at is not null,
                       exists (select 1 from public.rider_cash_handovers n
                               where n.organization_id = h.organization_id and n.rider_user_id = h.rider_user_id and n.undone_at is null
                                 and n.created_at > h.created_at)
                from public.rider_cash_handovers h
                where h.id = @id and h.organization_id = @org_id and h.rider_user_id = @rider_id
                """))
            {
                find.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, handoverId)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("rider_id", NpgsqlDbType.Uuid, riderId);
                await using var reader = await find.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return EndpointHelpers.NotFound("That handover isn't there.");
                }

                if (reader.GetBoolean(0))
                {
                    return Results.NoContent();
                }

                if (reader.GetBoolean(1))
                {
                    return Conflict("They handed over cash again since then. Undo that one first.", "not_newest");
                }
            }

            await using var undo = EndpointHelpers.Sql(conn, tx, """
                update public.rider_cash_handovers set undone_at = now(), undone_by_user_id = @user_id where id = @id and organization_id = @org_id
                """);
            undo.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, handoverId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId);
            await undo.ExecuteNonQueryAsync(cancellationToken);
            return Results.NoContent();
        }, cancellationToken);
        if (EndpointHelpers.IsSuccess(saved))
        {
            Publish(realtime, orgId, riderId);
        }

        return saved;
    }

    /// <summary>Cash written on the wrong person goes to the shop or to another rider. Not once any of it was handed over.</summary>
    private static async Task<IResult> MoveCashAsync(
        Guid paymentId,
        MoveCashRequest request,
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

        var orgId = tenant.FarmId.Value;
        if (request.From == request.To)
        {
            return EndpointHelpers.Invalid("to", "Pick somebody else.");
        }

        if (request.To is { } rider && !await DeliveryRiders.CanDeliverAsync(dataSource, orgId, [rider], cancellationToken))
        {
            return EndpointHelpers.Invalid("to", "Pick somebody in the team who delivers.");
        }

        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            // Always in the same order, so two people moving cash both ways don't wait for each other.
            foreach (var person in new[] { request.From, request.To }.OfType<Guid>().Order())
            {
                await HoldCashAsync(conn, tx, orgId, person, cancellationToken);
            }

            await using (var find = EndpointHelpers.Sql(conn, tx, """
                select p.collected_by_user_id is not distinct from @from,
                       p.collected_by_user_id is null
                           or exists (select 1 from private.rider_cash(@org_id, p.collected_by_user_id) c where c.payment_id = p.id and c.still_has = p.amount)
                from public.payments p
                where p.id = @id and p.organization_id = @org_id and p.status = 'succeeded' and p.payment_method = 'cash'
                  and p.gateway_provider is null and p.sales_order_id is not null
                for update
                """))
            {
                find.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, paymentId)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("from", NpgsqlDbType.Uuid, request.From);
                await using var reader = await find.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return EndpointHelpers.NotFound("That cash isn't there.");
                }

                if (!reader.GetBoolean(0))
                {
                    return Conflict("Somebody moved it just now. Look again.", "cash_changed");
                }

                if (!reader.GetBoolean(1))
                {
                    return Conflict("They already handed it over.", "handed_over");
                }
            }

            await using var move = EndpointHelpers.Sql(conn, tx, """
                update public.payments
                set collected_by_user_id = @to, collected_at = case when @to is not null then clock_timestamp() end
                where id = @id and organization_id = @org_id
                """);
            move.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, paymentId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("to", NpgsqlDbType.Uuid, request.To);
            await move.ExecuteNonQueryAsync(cancellationToken);
            return Results.NoContent();
        }, cancellationToken);
        if (EndpointHelpers.IsSuccess(saved))
        {
            Publish(realtime, orgId, request.To ?? request.From);
        }

        return saved;
    }

    /// <summary>One person changes a rider's cash at a time.</summary>
    private static async Task HoldCashAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid riderId, CancellationToken cancellationToken)
    {
        await using var hold = EndpointHelpers.Sql(conn, tx, "select pg_advisory_xact_lock(hashtextextended(@person, 0))");
        hold.Parameters.AddWithValue("person", $"rider_cash:{orgId}:{riderId}");
        await hold.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<decimal> HoldsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid riderId, CancellationToken cancellationToken)
    {
        await using var find = EndpointHelpers.Sql(conn, tx, "select coalesce(sum(c.still_has), 0) from private.rider_cash(@org_id, @rider_id) c");
        find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("rider_id", NpgsqlDbType.Uuid, riderId);
        return (decimal)(await find.ExecuteScalarAsync(cancellationToken))!;
    }

    private static bool IsMoney(decimal value) => value is >= 0 and <= MostMoney && decimal.Round(value, 2) == value;
}

/// <param name="Held">What the window said they hold. Refused when they hold less by now. More stays with them.</param>
/// <param name="Counted">What they brought.</param>
/// <param name="Keeps">What stays with them, for change. The rest of the difference is missing, or over.</param>
/// <param name="Note">What happened, when it's missing or over.</param>
public sealed record TakeCashRequest(decimal? Held, decimal? Counted, decimal? Keeps, string? Note);

/// <param name="Holds">What they hold now.</param>
public sealed record CashTakenResponse(Guid Id, decimal Holds);

/// <param name="From">The rider who has it now. Null for the shop.</param>
/// <param name="To">Null for the shop.</param>
public sealed record MoveCashRequest(Guid? From, Guid? To);
