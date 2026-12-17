using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Shiso vacations: a dated break across the person's prepaid plans. Boxes in the
/// range whose change deadline is still ahead are skipped, and removing the vacation
/// restores only the days it skipped. Shop orders are not touched.
/// </summary>
public static partial class AppCheckoutEndpoints
{
    private const int MaxVacationDays = 90;
    private const int MaxVacations = 10;

    private static void MapVacationEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/vacations", ListVacationsAsync).WithName("AppListVacations");
        group.MapPost("/vacations", CreateVacationAsync).WithName("AppCreateVacation");
        group.MapDelete("/vacations/{id:guid}", DeleteVacationAsync).WithName("AppDeleteVacation");
    }

    private static async Task<IResult> ListVacationsAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (!await HasAppAccountAsync(conn, userId, "shiso", cancellationToken))
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        var vacations = await LoadVacationsAsync(conn, null, userId, cancellationToken);
        return Results.Ok(new AppVacationsList(vacations.Select(v => new AppVacationDto(v.Id, v.StartsOn, v.EndsOn)).ToList()));
    }

    private static async Task<IResult> CreateVacationAsync(
        AppVacationRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (request.StartsOn is not { } startsOn || request.EndsOn is not { } endsOn)
        {
            return EndpointHelpers.Invalid("startsOn", "A start and an end date are required.");
        }

        var today = FarmClock.TodayInZone("Asia/Kolkata", DateTimeOffset.UtcNow);
        if (startsOn < today)
        {
            return EndpointHelpers.Invalid("startsOn", "A vacation cannot start in the past.");
        }

        if (endsOn < startsOn || endsOn.DayNumber - startsOn.DayNumber >= MaxVacationDays)
        {
            return EndpointHelpers.Invalid("endsOn", $"The end must be on or after the start, within {MaxVacationDays} days.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (!await HasAppAccountAsync(conn, userId, "shiso", cancellationToken))
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        if (await LoadPersonPhoneAsync(conn, userId, cancellationToken) is not { } phone)
        {
            return Conflict("Add your name and mobile before ordering.");
        }

        // Claiming writes farm customers, so it happens before the transaction.
        var plans = await LoadVacationPlansAsync(conn, userId, phone, cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if ((await LoadVacationsAsync(conn, tx, userId, cancellationToken)).Count >= MaxVacations)
        {
            return Conflict($"Remove a vacation first. You can have {MaxVacations}.");
        }

        var id = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand("""
            insert into public.shiso_vacations (id, user_id, starts_on, ends_on)
            values (@id, @user_id, @starts_on, @ends_on)
            """, conn, tx))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("starts_on", startsOn);
            insert.Parameters.AddWithValue("ends_on", endsOn);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await ApplyVacationsAsync(conn, tx, userId, plans, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Results.Ok(new AppVacationDto(id, startsOn, endsOn));
    }

    private static async Task<IResult> DeleteVacationAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (!await HasAppAccountAsync(conn, userId, "shiso", cancellationToken))
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        if (await LoadPersonPhoneAsync(conn, userId, cancellationToken) is not { } phone)
        {
            return Conflict("Add your name and mobile before ordering.");
        }

        var plans = await LoadVacationPlansAsync(conn, userId, phone, cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        var vacation = (await LoadVacationsAsync(conn, tx, userId, cancellationToken)).FirstOrDefault(v => v.Id == id);
        if (vacation is null)
        {
            return EndpointHelpers.NotFound("No vacation with that id.");
        }

        var nowUtc = DateTimeOffset.UtcNow;
        foreach (var plan in plans)
        {
            var purchase = await LoadPurchaseForUpdateAsync(
                conn, tx, plan.PurchaseId, plan.OrganizationId, plan.CustomerId, cancellationToken);
            if (purchase?.NextDeliveryDate is not { } next)
            {
                continue;
            }

            var settings = await LoadSkipCutoffAsync(conn, plan.OrganizationId, cancellationToken);
            var timezone = await LoadFarmTimezoneAsync(conn, plan.OrganizationId, cancellationToken);
            var restored = vacation.Skipped
                .Where(s => s.PurchaseId == purchase.Id && purchase.SkippedDates.Contains(s.Date)
                    && SkipCutoffAt(s.Date, settings, timezone) is { } cutoff && nowUtc < cutoff)
                .Select(s => s.Date)
                .ToHashSet();
            if (restored.Count == 0)
            {
                continue;
            }

            var earliest = restored.Min();
            await SkipPurchaseAsync(
                conn, tx, purchase, earliest < next ? earliest : next,
                purchase.SkippedDates.Where(d => !restored.Contains(d)).ToArray(), cancellationToken);
        }

        await using (var delete = new NpgsqlCommand(
            "delete from public.shiso_vacations where id = @id and user_id = @user_id", conn, tx))
        {
            delete.Parameters.AddWithValue("id", id);
            delete.Parameters.AddWithValue("user_id", userId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        // Another vacation may cover some of the days just restored.
        await ApplyVacationsAsync(conn, tx, userId, plans, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Skips every open box that falls in one of the person's vacations, on active plans.</summary>
    private static async Task ApplyVacationsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid userId,
        IReadOnlyList<VacationPlan> plans,
        CancellationToken cancellationToken)
    {
        var vacations = await LoadVacationsAsync(conn, tx, userId, cancellationToken);
        if (vacations.Count == 0)
        {
            return;
        }

        var lastDay = vacations.Max(v => v.EndsOn);
        var nowUtc = DateTimeOffset.UtcNow;
        var added = vacations.ToDictionary(v => v.Id, _ => new List<VacationSkip>());
        foreach (var plan in plans)
        {
            var purchase = await LoadPurchaseForUpdateAsync(
                conn, tx, plan.PurchaseId, plan.OrganizationId, plan.CustomerId, cancellationToken);
            if (purchase is not { Status: "active", NextDeliveryDate: { } next })
            {
                continue;
            }

            var settings = await LoadSkipCutoffAsync(conn, plan.OrganizationId, cancellationToken);
            var timezone = await LoadFarmTimezoneAsync(conn, plan.OrganizationId, cancellationToken);
            var skipped = purchase.SkippedDates.ToHashSet();
            var changed = false;
            var remaining = purchase.BoxesTotal - purchase.BoxesDone;
            // A skipped box moves to the end of the plan, so only kept boxes count down.
            for (var day = next; remaining > 0 && day <= lastDay; day = day.AddDays(7))
            {
                if (skipped.Contains(day) || purchase.RecordedDeliveries.Contains(day))
                {
                    continue;
                }

                var vacation = vacations.FirstOrDefault(v => day >= v.StartsOn && day <= v.EndsOn);
                if (vacation is null || SkipCutoffAt(day, settings, timezone) is not { } cutoff || nowUtc >= cutoff)
                {
                    remaining--;
                    continue;
                }

                skipped.Add(day);
                added[vacation.Id].Add(new VacationSkip(purchase.Id, day));
                changed = true;
            }

            if (!changed)
            {
                continue;
            }

            var moved = next;
            while (skipped.Contains(moved) || purchase.RecordedDeliveries.Contains(moved))
            {
                moved = moved.AddDays(7);
            }

            await SkipPurchaseAsync(conn, tx, purchase, moved, skipped.Order().ToArray(), cancellationToken);
        }

        foreach (var vacation in vacations.Where(v => added[v.Id].Count > 0))
        {
            await using var update = new NpgsqlCommand(
                "update public.shiso_vacations set skipped = @skipped where id = @id", conn, tx);
            update.Parameters.Add(new NpgsqlParameter("skipped", NpgsqlDbType.Jsonb)
            {
                Value = JsonSerializer.Serialize(vacation.Skipped.Concat(added[vacation.Id]).Distinct(), JsonSerializerOptions.Web),
            });
            update.Parameters.AddWithValue("id", vacation.Id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>The person's current plans across farms, in a stable order so row locks cannot deadlock.</summary>
    private static async Task<List<VacationPlan>> LoadVacationPlansAsync(
        NpgsqlConnection conn, Guid userId, string phone, CancellationToken cancellationToken)
    {
        var plans = new List<VacationPlan>();
        foreach (var organizationId in await ClaimableOrganizationIdsAsync(conn, userId, phone, cancellationToken))
        {
            if (await ClaimFarmCustomerAsync(conn, userId, phone, organizationId, cancellationToken) is not { } customerId)
            {
                continue;
            }

            var purchases = await LoadCurrentPurchasesAsync(conn, organizationId, customerId, "shiso", cancellationToken);
            plans.AddRange(purchases.Select(p => new VacationPlan(p.Id, organizationId, customerId)));
        }

        return plans.OrderBy(p => p.PurchaseId).ToList();
    }

    /// <summary>Vacations not yet over, soonest first. Locked when read inside a transaction.</summary>
    private static async Task<List<VacationRow>> LoadVacationsAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select id, starts_on, ends_on, skipped::text
            from public.shiso_vacations
            where user_id = @user_id and ends_on >= @today
            order by starts_on, id
            {(tx is null ? "" : "for update")}
            """, conn, tx);
        cmd.Parameters.AddWithValue("user_id", userId);
        cmd.Parameters.AddWithValue("today", FarmClock.TodayInZone("Asia/Kolkata", DateTimeOffset.UtcNow));
        var rows = new List<VacationRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new VacationRow(
                reader.GetGuid(0),
                reader.GetFieldValue<DateOnly>(1),
                reader.GetFieldValue<DateOnly>(2),
                JsonSerializer.Deserialize<List<VacationSkip>>(reader.GetString(3), JsonSerializerOptions.Web) ?? []));
        }

        return rows;
    }

    private sealed record VacationPlan(Guid PurchaseId, Guid OrganizationId, Guid CustomerId);

    private sealed record VacationSkip(Guid PurchaseId, DateOnly Date);

    private sealed record VacationRow(Guid Id, DateOnly StartsOn, DateOnly EndsOn, IReadOnlyList<VacationSkip> Skipped);
}

public sealed record AppVacationRequest(DateOnly? StartsOn, DateOnly? EndsOn);

public sealed record AppVacationDto(Guid Id, DateOnly StartsOn, DateOnly EndsOn);

public sealed record AppVacationsList(IReadOnlyList<AppVacationDto> Vacations);
