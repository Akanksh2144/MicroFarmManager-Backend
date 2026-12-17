using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Prepaid plan cards for the signed-in household: status, box counts, next
/// date, skip cutoff, each delivery with contents, and pause / resume / skip / unskip.
/// </summary>
public static partial class AppCheckoutEndpoints
{
    private static void MapSubscriptionEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/subscriptions", ListSubscriptionsAsync).WithName("AppListSubscriptions");
        group.MapPost("/subscriptions/{id:guid}", ChangeSubscriptionAsync).WithName("AppChangeSubscription");
    }

    private static async Task<IResult> ListSubscriptionsAsync(
        [FromQuery] string? scope,
        [FromQuery] Guid? organizationId,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (NormalizeScope(scope) is not { } appScope)
        {
            return EndpointHelpers.Invalid("scope", "Scope must be shiso or branded.");
        }

        if (appScope == "branded" && organizationId is null)
        {
            return EndpointHelpers.Invalid("organizationId", "organizationId is required for branded.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (appScope == "branded")
        {
            if (await LoadPersonAsync(conn, userId, appScope, organizationId!.Value, cancellationToken) is null)
            {
                return await PersonErrorAsync(conn, userId, cancellationToken);
            }
        }
        else if (!await HasAppAccountAsync(conn, userId, "shiso", cancellationToken))
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        var phone = await LoadPersonPhoneAsync(conn, userId, cancellationToken);
        if (phone is null)
        {
            return Conflict("Add your name and mobile before ordering.");
        }

        var orgIds = appScope == "branded"
            ? [organizationId!.Value]
            : await ClaimableOrganizationIdsAsync(conn, userId, phone, cancellationToken);

        var farms = new List<AppFarmSubscriptions>();
        foreach (var orgId in orgIds)
        {
            if (appScope == "shiso" && !await HasAppAccountAsync(conn, userId, "shiso", cancellationToken))
            {
                continue;
            }

            if (appScope == "branded"
                && await LoadPersonAsync(conn, userId, appScope, orgId, cancellationToken) is null)
            {
                continue;
            }

            var customerId = await ClaimFarmCustomerAsync(conn, userId, phone, orgId, cancellationToken);
            farms.Add(await BuildFarmSubscriptionsAsync(conn, userId, orgId, customerId, appScope, cancellationToken));
        }

        if (appScope == "branded")
        {
            return Results.Ok(farms.Count > 0
                ? farms[0]
                : await BuildFarmSubscriptionsAsync(conn, userId, organizationId!.Value, null, appScope, cancellationToken));
        }

        return Results.Ok(new AppSubscriptionsList(farms));
    }

    private static async Task<IResult> ChangeSubscriptionAsync(
        Guid id,
        AppSubscriptionActionRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (NormalizeScope(request.Scope) is not { } appScope)
        {
            return EndpointHelpers.Invalid("scope", "Scope must be shiso or branded.");
        }

        if (appScope == "branded" && request.OrganizationId is null)
        {
            return EndpointHelpers.Invalid("organizationId", "organizationId is required for branded.");
        }

        var action = request.Action?.Trim().ToLowerInvariant();
        if (action is not ("pause" or "resume" or "skip" or "unskip"))
        {
            return EndpointHelpers.Invalid("action", "Action must be pause, resume, skip, or unskip.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var phone = await LoadPersonPhoneAsync(conn, userId, cancellationToken);
        if (phone is null)
        {
            return Conflict("Add your name and mobile before ordering.");
        }

        Guid organizationId;
        if (appScope == "branded")
        {
            organizationId = request.OrganizationId!.Value;
            if (await LoadPersonAsync(conn, userId, appScope, organizationId, cancellationToken) is null)
            {
                return await PersonErrorAsync(conn, userId, cancellationToken);
            }
        }
        else
        {
            if (!await HasAppAccountAsync(conn, userId, "shiso", cancellationToken))
            {
                return await PersonErrorAsync(conn, userId, cancellationToken);
            }

            var ownedOrg = await FindPurchaseOrganizationAsync(conn, id, userId, cancellationToken);
            if (ownedOrg is null)
            {
                return EndpointHelpers.NotFound("No subscription with that id.");
            }

            organizationId = ownedOrg.Value;
        }

        var customerId = await ClaimFarmCustomerAsync(conn, userId, phone, organizationId, cancellationToken);
        if (customerId is null)
        {
            return EndpointHelpers.NotFound("No subscription with that id.");
        }

        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        var purchase = await LoadPurchaseForUpdateAsync(conn, tx, id, organizationId, customerId.Value, cancellationToken);
        if (purchase is null)
        {
            return EndpointHelpers.NotFound("No subscription with that id.");
        }

        var settings = await LoadSkipCutoffAsync(conn, organizationId, cancellationToken);
        var timezone = await LoadFarmTimezoneAsync(conn, organizationId, cancellationToken);
        var today = FarmClock.TodayInZone(timezone, DateTimeOffset.UtcNow);
        var nowUtc = DateTimeOffset.UtcNow;
        var cutoffAt = SkipCutoffAt(purchase.NextDeliveryDate, settings, timezone);
        var unskipDate = UnskipDate(purchase, settings, timezone, nowUtc);

        switch (action)
        {
            case "pause":
                if (purchase.Status != "active")
                {
                    return Results.Problem(
                        "Only an active plan can be paused.",
                        statusCode: StatusCodes.Status409Conflict,
                        title: "Cannot pause");
                }

                // Past the deadline the next box is already committed, so the pause starts after it.
                var pausedAfter = cutoffAt is { } pauseCutoff && nowUtc >= pauseCutoff
                    ? purchase.NextDeliveryDate
                    : null;
                await SetPurchaseStatusAsync(conn, tx, purchase, "paused", pausedAfter, cancellationToken);
                purchase = purchase with { PausedAfter = pausedAfter };
                break;

            case "resume":
                if (purchase.Status != "paused")
                {
                    return Results.Problem(
                        "Only a paused plan can be resumed.",
                        statusCode: StatusCodes.Status409Conflict,
                        title: "Cannot resume");
                }

                var next = purchase.NextDeliveryDate;
                if (next is { } nextDay && nextDay < today)
                {
                    next = NextWeekdayOnOrAfter(today, purchase.DeliveryWeekday ?? (int)nextDay.DayOfWeek);
                    while (purchase.RecordedDeliveries.Contains(next.Value) || purchase.SkippedDates.Contains(next.Value))
                    {
                        next = next.Value.AddDays(7);
                    }

                    await SetPurchaseNextDateAsync(conn, tx, purchase, next.Value, cancellationToken);
                    purchase = purchase with { NextDeliveryDate = next };
                }

                await SetPurchaseStatusAsync(conn, tx, purchase, "active", null, cancellationToken);
                if (appScope == "shiso")
                {
                    // A vacation booked while the plan was paused still applies.
                    await ApplyVacationsAsync(
                        conn, tx, userId, [new VacationPlan(purchase.Id, organizationId, customerId.Value)], cancellationToken);
                    purchase = await LoadPurchaseForUpdateAsync(conn, tx, id, organizationId, customerId.Value, cancellationToken)
                        ?? purchase;
                }

                purchase = purchase with { PausedAfter = null };
                break;

            case "skip":
                if (purchase.Status != "active")
                {
                    return Results.Problem(
                        "Only an active plan can skip a delivery.",
                        statusCode: StatusCodes.Status409Conflict,
                        title: "Cannot skip");
                }

                if (purchase.NextDeliveryDate is not { } skipDay)
                {
                    return Results.Problem(
                        "This plan has no next delivery to skip.",
                        statusCode: StatusCodes.Status409Conflict,
                        title: "Cannot skip");
                }

                if (unskipDate is not null)
                {
                    return Results.Problem(
                        "Unskip the skipped delivery first.",
                        statusCode: StatusCodes.Status409Conflict,
                        title: "Cannot skip");
                }

                if (cutoffAt is { } skipCutoff && nowUtc >= skipCutoff)
                {
                    return Results.Problem(
                        "The skip cutoff for the next delivery has passed.",
                        statusCode: StatusCodes.Status409Conflict,
                        title: "Cannot skip");
                }

                var moved = skipDay.AddDays(7);
                while (purchase.RecordedDeliveries.Contains(moved) || purchase.SkippedDates.Contains(moved))
                {
                    moved = moved.AddDays(7);
                }
                var skipped = purchase.SkippedDates.Append(skipDay).Distinct().Order().ToArray();
                await SkipPurchaseAsync(conn, tx, purchase, moved, skipped, cancellationToken);
                purchase = purchase with
                {
                    NextDeliveryDate = moved,
                    SkippedDates = skipped,
                };
                break;

            case "unskip":
                if (purchase.Status != "active" || unskipDate is not { } restored)
                {
                    return Results.Problem(
                        "There is no skipped delivery that can still be restored.",
                        statusCode: StatusCodes.Status409Conflict,
                        title: "Cannot unskip");
                }

                var remainingSkips = purchase.SkippedDates.Where(d => d != restored).ToArray();
                await SkipPurchaseAsync(conn, tx, purchase, restored, remainingSkips, cancellationToken);
                purchase = purchase with
                {
                    NextDeliveryDate = restored,
                    SkippedDates = remainingSkips,
                };
                break;
        }

        await tx.CommitAsync(cancellationToken);
        return Results.Ok(ToSubscriptionDto(purchase with
        {
            Status = action switch
            {
                "pause" => "paused",
                "resume" => "active",
                _ => purchase.Status,
            },
        }, settings, timezone));
    }

    private static async Task<AppFarmSubscriptions> BuildFarmSubscriptionsAsync(
        NpgsqlConnection conn,
        Guid userId,
        Guid organizationId,
        Guid? customerId,
        string appScope,
        CancellationToken cancellationToken)
    {
        var farmName = await LoadFarmNameAsync(conn, organizationId, cancellationToken);
        var settings = await LoadSkipCutoffAsync(conn, organizationId, cancellationToken);
        var timezone = await LoadFarmTimezoneAsync(conn, organizationId, cancellationToken);
        if (customerId is null)
        {
            return new AppFarmSubscriptions(organizationId, farmName, null, []);
        }

        var address = await LoadDefaultAddressAsync(conn, userId, organizationId, cancellationToken);
        var purchases = await LoadCurrentPurchasesAsync(
            conn, organizationId, customerId.Value, appScope, cancellationToken);
        var subscriptions = purchases
            .Select(p => ToSubscriptionDto(p, settings, timezone))
            .ToList();
        return new AppFarmSubscriptions(organizationId, farmName, address, subscriptions);
    }

    private static AppSubscriptionDto ToSubscriptionDto(
        PurchaseRow purchase,
        AppSkipCutoff settings,
        string timezone)
    {
        var remaining = Math.Max(0, purchase.BoxesTotal - purchase.BoxesDone);
        var upcoming = BuildUpcomingDates(purchase.NextDeliveryDate, remaining,
            purchase.SkippedDates.Concat(purchase.RecordedDeliveries).ToArray());
        DateOnly? nextDeliveryDate = upcoming.Count > 0 ? upcoming[0] : null;
        var deliveries = BuildDeliveries(purchase, upcoming);
        var cutoffAt = SkipCutoffAt(nextDeliveryDate, settings, timezone);
        // Only while the locked box is still to come.
        var pausedAfter = purchase.Status == "paused" && purchase.PausedAfter is { } locked
            && nextDeliveryDate is { } due && due <= locked
                ? purchase.PausedAfter
                : null;
        return new AppSubscriptionDto(
            purchase.Id,
            purchase.PlanName,
            purchase.Status,
            purchase.BoxSizeGrams,
            purchase.BoxesDone,
            remaining,
            nextDeliveryDate,
            cutoffAt,
            deliveries,
            purchase.DeliveryAddress,
            UnskipDate(purchase, settings, timezone, DateTimeOffset.UtcNow),
            pausedAfter);
    }

    /// <summary>The skipped box before the next one, while its own deadline is still ahead.</summary>
    private static DateOnly? UnskipDate(
        PurchaseRow purchase, AppSkipCutoff settings, string timezone, DateTimeOffset nowUtc)
    {
        if (purchase.Status != "active" || purchase.NextDeliveryDate is not { } next)
        {
            return null;
        }

        return purchase.SkippedDates
            .Where(d => d < next && SkipCutoffAt(d, settings, timezone) is { } cutoff && nowUtc < cutoff)
            .Select(d => (DateOnly?)d)
            .Max();
    }

    private static IReadOnlyList<DateOnly> BuildUpcomingDates(
        DateOnly? next,
        int remaining,
        IReadOnlyList<DateOnly> skipped)
    {
        if (next is null || remaining <= 0)
        {
            return [];
        }

        var skippedSet = skipped.ToHashSet();
        var dates = new List<DateOnly>(remaining);
        var cursor = next.Value;
        while (dates.Count < remaining)
        {
            if (!skippedSet.Contains(cursor))
            {
                dates.Add(cursor);
            }

            cursor = cursor.AddDays(7);
        }

        return dates;
    }

    private static IReadOnlyList<AppSubscriptionDelivery> BuildDeliveries(
        PurchaseRow purchase,
        IReadOnlyList<DateOnly> upcomingDates)
    {
        var skippedSet = purchase.SkippedDates.ToHashSet();
        var contents = purchase.Varieties
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => new AppSubscriptionContent(v.Trim()))
            .ToList();

        var deliveredDates = BuildDeliveredDates(purchase, skippedSet);
        var rows = new List<AppSubscriptionDelivery>(
            deliveredDates.Count + purchase.SkippedDates.Count + upcomingDates.Count);
        foreach (var day in deliveredDates
                     .Select(d => (Date: d, State: "delivered"))
                     .Concat(purchase.SkippedDates.Select(d => (Date: d, State: "skipped")))
                     .Concat(upcomingDates.Select(d => (Date: d, State: "upcoming")))
                     .OrderBy(x => x.Date)
                     .ThenBy(x => x.State))
        {
            rows.Add(new AppSubscriptionDelivery(day.Date, day.State, contents));
        }

        return rows;
    }

    /// <summary>
    /// The first <see cref="PurchaseRow.BoxesDone"/> weekday slots from the first
    /// delivery that are not in the skip list.
    /// </summary>
    private static IReadOnlyList<DateOnly> BuildDeliveredDates(
        PurchaseRow purchase,
        HashSet<DateOnly> skipped)
    {
        if (purchase.BoxesDone <= 0)
        {
            return [];
        }

        if (purchase.RecordedDeliveries.Count >= purchase.BoxesDone)
        {
            return purchase.RecordedDeliveries;
        }

        var start = purchase.FirstDeliveryDate
            ?? purchase.NextDeliveryDate
            ?? DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var weekday = purchase.DeliveryWeekday ?? (int)start.DayOfWeek;
        if (purchase.FirstDeliveryDate is null && purchase.NextDeliveryDate is { } nextOnly)
        {
            start = NextWeekdayOnOrBefore(
                nextOnly,
                weekday,
                purchase.BoxesDone + purchase.SkippedDates.Count);
        }

        var delivered = purchase.RecordedDeliveries.ToList();
        var cursor = AlignToWeekday(start, weekday);
        // Cap the walk so a corrupt skip list cannot loop forever.
        for (var guard = 0; delivered.Count < purchase.BoxesDone && guard < purchase.BoxesDone + skipped.Count + 52; guard++)
        {
            if (!skipped.Contains(cursor) && !delivered.Contains(cursor))
            {
                delivered.Add(cursor);
            }

            cursor = cursor.AddDays(7);
        }

        return delivered;
    }

    private static DateOnly AlignToWeekday(DateOnly day, int weekday)
    {
        var current = (int)day.DayOfWeek;
        if (current == weekday)
        {
            return day;
        }

        var delta = (weekday - current + 7) % 7;
        return day.AddDays(delta == 0 ? 0 : delta);
    }

    private static DateOnly NextWeekdayOnOrAfter(DateOnly from, int weekday)
    {
        var current = (int)from.DayOfWeek;
        var delta = (weekday - current + 7) % 7;
        return from.AddDays(delta);
    }

    private static DateOnly NextWeekdayOnOrBefore(DateOnly end, int weekday, int stepsBack)
    {
        var aligned = AlignToWeekday(end, weekday);
        if (aligned > end)
        {
            aligned = aligned.AddDays(-7);
        }

        return aligned.AddDays(-7 * Math.Max(0, stepsBack));
    }

    private static DateTimeOffset? SkipCutoffAt(DateOnly? nextDelivery, AppSkipCutoff settings, string timezone)
    {
        if (nextDelivery is null)
        {
            return null;
        }

        // End of the delivery day in the farm zone, then step back by the cutoff.
        var endOfDeliveryDay = FarmClock.ToUtc(nextDelivery.Value, new TimeOnly(23, 59, 59), timezone);
        return settings.Unit == "hours"
            ? endOfDeliveryDay.AddHours(-settings.Value)
            : endOfDeliveryDay.AddDays(-settings.Value);
    }

    private static async Task<string?> LoadPersonPhoneAsync(
        NpgsqlConnection conn, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "select phone from public.shiso_customers where user_id = @id", conn);
        cmd.Parameters.AddWithValue("id", userId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<List<Guid>> ClaimableOrganizationIdsAsync(
        NpgsqlConnection conn, Guid userId, string phone, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        await using var cmd = new NpgsqlCommand($"""
            select distinct organization_id from (
                select l.organization_id
                  from public.app_customer_farm_links l
                 where l.user_id = @user_id
                union
                select c.organization_id
                  from public.customers c
                 where c.is_active
                   and c.phone is not null
                   and length(regexp_replace(c.phone, '\D', '', 'g')) >= 10
                   and right(regexp_replace(c.phone, '\D', '', 'g'), 10) = right(@phone, 10)
                   and not exists (
                       select 1 from public.app_customer_farm_links x
                        where x.organization_id = c.organization_id and x.customer_id = c.id
                          and x.user_id <> @user_id)
                   and {PhoneNotVerifiedElsewhere}
            ) farms
            order by organization_id
            """, conn);
        cmd.Parameters.AddWithValue("user_id", userId);
        cmd.Parameters.AddWithValue("phone", phone);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private static async Task<Guid?> ClaimFarmCustomerAsync(
        NpgsqlConnection conn,
        Guid userId,
        string phone,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        await using (var existing = new NpgsqlCommand("""
            select customer_id from public.app_customer_farm_links
            where user_id = @user_id and organization_id = @org_id
            """, conn))
        {
            existing.Parameters.AddWithValue("user_id", userId);
            existing.Parameters.AddWithValue("org_id", organizationId);
            if (await existing.ExecuteScalarAsync(cancellationToken) is Guid linked)
            {
                await CopyCustomerAddressIfEmptyAsync(conn, userId, organizationId, linked, cancellationToken);
                return linked;
            }
        }

        Guid? matched = null;
        string? line1 = null;
        string? line2 = null;
        string? city = null;
        string? postal = null;
        string? instructions = null;
        await using (var byPhone = new NpgsqlCommand($"""
            select c.id, c.delivery_address_line1, c.delivery_address_line2, c.delivery_city,
                   c.delivery_postal_code, c.delivery_instructions
            from public.customers c
            where c.organization_id = @org_id
              and c.is_active
              and c.phone is not null
              and length(regexp_replace(c.phone, '\D', '', 'g')) >= 10
              and right(regexp_replace(c.phone, '\D', '', 'g'), 10) = right(@phone, 10)
              and not exists (
                  select 1 from public.app_customer_farm_links l
                  where l.organization_id = c.organization_id and l.customer_id = c.id)
              and {PhoneNotVerifiedElsewhere}
            order by c.created_at, c.id
            limit 1
            for update of c
            """, conn))
        {
            byPhone.Parameters.AddWithValue("org_id", organizationId);
            byPhone.Parameters.AddWithValue("phone", phone);
            byPhone.Parameters.AddWithValue("user_id", userId);
            await using var reader = await byPhone.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                matched = reader.GetGuid(0);
                line1 = reader.IsDBNull(1) ? null : reader.GetString(1);
                line2 = reader.IsDBNull(2) ? null : reader.GetString(2);
                city = reader.IsDBNull(3) ? null : reader.GetString(3);
                postal = reader.IsDBNull(4) ? null : reader.GetString(4);
                instructions = reader.IsDBNull(5) ? null : reader.GetString(5);
            }
        }

        if (matched is null)
        {
            return null;
        }

        await using var link = new NpgsqlCommand("""
            insert into public.app_customer_farm_links (user_id, organization_id, customer_id)
            values (@user_id, @org_id, @customer_id)
            on conflict (user_id, organization_id) do nothing
            """, conn);
        link.Parameters.AddWithValue("user_id", userId);
        link.Parameters.AddWithValue("org_id", organizationId);
        link.Parameters.AddWithValue("customer_id", matched.Value);
        await link.ExecuteNonQueryAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(line1))
        {
            await InsertAddressIfEmptyAsync(
                conn, userId, organizationId, line1!, line2, city, postal, instructions, cancellationToken);
        }

        return matched;
    }

    private static async Task CopyCustomerAddressIfEmptyAsync(
        NpgsqlConnection conn,
        Guid userId,
        Guid organizationId,
        Guid customerId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select delivery_address_line1, delivery_address_line2, delivery_city,
                   delivery_postal_code, delivery_instructions
            from public.customers
            where id = @id and organization_id = @org_id
            """, conn);
        cmd.Parameters.AddWithValue("id", customerId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return;
        }

        var line1 = reader.IsDBNull(0) ? null : reader.GetString(0);
        if (string.IsNullOrWhiteSpace(line1))
        {
            return;
        }

        var line2 = reader.IsDBNull(1) ? null : reader.GetString(1);
        var city = reader.IsDBNull(2) ? null : reader.GetString(2);
        var postal = reader.IsDBNull(3) ? null : reader.GetString(3);
        var instructions = reader.IsDBNull(4) ? null : reader.GetString(4);
        await reader.DisposeAsync();
        await InsertAddressIfEmptyAsync(
            conn, userId, organizationId, line1!, line2, city, postal, instructions, cancellationToken);
    }

    private static async Task InsertAddressIfEmptyAsync(
        NpgsqlConnection conn,
        Guid userId,
        Guid organizationId,
        string line1,
        string? line2,
        string? city,
        string? postal,
        string? instructions,
        CancellationToken cancellationToken)
    {
        await using (var count = new NpgsqlCommand(
            "select 1 from public.app_customer_addresses where user_id = @user_id limit 1", conn))
        {
            count.Parameters.AddWithValue("user_id", userId);
            if (await count.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return;
            }
        }

        Guid addressId;
        await using (var insert = new NpgsqlCommand("""
            insert into public.app_customer_addresses (
                user_id, label, line1, line2, city, pincode, instructions, dropoff)
            values (
                @user_id, 'Home', @line1, @line2, @city, @postal, @instructions, 'door')
            returning id
            """, conn))
        {
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("line1", Clip(line1.Trim(), 255));
            insert.Parameters.AddTyped("line2", NpgsqlDbType.Varchar, string.IsNullOrWhiteSpace(line2) ? null : Clip(line2.Trim(), 255));
            insert.Parameters.AddWithValue("city", Clip(string.IsNullOrWhiteSpace(city) ? "City" : city.Trim(), 100));
            insert.Parameters.AddWithValue("postal", Clip(string.IsNullOrWhiteSpace(postal) ? "000000" : postal.Trim(), 20));
            insert.Parameters.AddTyped("instructions", NpgsqlDbType.Text, string.IsNullOrWhiteSpace(instructions) ? null : instructions);
            addressId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }

        await using var def = new NpgsqlCommand("""
            insert into public.app_customer_address_defaults (user_id, scope, organization_id, address_id)
            select @user_id, 'branded', @org_id, @address_id
            -- A Shiso-only person has no branded account for this farm to hold a default.
            where exists (
                select 1 from public.app_accounts
                where user_id = @user_id and app_id = 'branded:' || @org_id::text)
            on conflict (user_id, scope, organization_id)
            do update set address_id = excluded.address_id
            """, conn);
        def.Parameters.AddWithValue("user_id", userId);
        def.Parameters.AddWithValue("org_id", organizationId);
        def.Parameters.AddWithValue("address_id", addressId);
        await def.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<AppSubscriptionAddress?> LoadDefaultAddressAsync(
        NpgsqlConnection conn, Guid userId, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select a.line1, a.line2, a.city, a.pincode
            from public.app_customer_address_defaults d
            join public.app_customer_addresses a on a.id = d.address_id and a.user_id = d.user_id
            where d.user_id = @user_id
              and d.scope = 'branded'
              and d.organization_id = @org_id
            """, conn);
        cmd.Parameters.AddWithValue("user_id", userId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new AppSubscriptionAddress(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3));
    }

    private static async Task<List<PurchaseRow>> LoadCurrentPurchasesAsync(
        NpgsqlConnection conn,
        Guid organizationId,
        Guid customerId,
        string appScope,
        CancellationToken cancellationToken)
    {
        var rows = new List<PurchaseRow>();
        var includeCards = await PurchaseTableExistsAsync(conn, null, cancellationToken);
        var cardSql = includeCards
            ? $$"""
              union all
              select
                  p.id,
                  coalesce(v.name, 'Prepaid plan'),
                  p.status,
                  p.boxes_done,
                  p.boxes_total,
                  p.box_size_grams,
                  p.first_delivery_date,
                  p.next_delivery_date,
                  p.delivery_weekday,
                  p.varieties,
                  coalesce(p.skipped_dates, '{}'::date[]),
                  array(select o.target_delivery_date from public.sales_orders o
                    where o.organization_id = p.organization_id and o.subscription_delivery_source = 'card'
                      and o.subscription_delivery_purchase_id = p.id and o.status = 'delivered'
                    order by o.target_delivery_date),
                  addr.delivery_line1, addr.delivery_line2, addr.delivery_city, addr.delivery_postal,
                  p.paused_after
              from public.customer_subscription_purchases p
              left join public.customer_subscription_variants v
                  on v.id = p.variant_id and v.organization_id = p.organization_id
              {{DeliveryAddressJoin}}
              where p.organization_id = @org_id
                and p.customer_id = @customer_id
                and p.status in ('active', 'paused')
                and p.app_scope = @scope
              """
            : "";

        var emptyDates = "'{}'::date[]";
        await using var cmd = new NpgsqlCommand($"""
            select
                id, plan_name, status, boxes_done, boxes_total, box_size_grams,
                first_delivery_date, next_delivery_date, delivery_weekday, varieties, skipped_dates, recorded_deliveries,
                delivery_line1, delivery_line2, delivery_city, delivery_postal, paused_after
            from (
                select
                    p.id,
                    pl.name as plan_name,
                    p.status,
                    p.boxes_done,
                    p.boxes_total,
                    p.box_size_grams,
                    p.first_delivery_date,
                    p.next_delivery_date,
                    p.delivery_weekday,
                    p.varieties,
                    coalesce(p.skipped_dates, {emptyDates}) as skipped_dates,
                    array(select o.target_delivery_date from public.sales_orders o
                    where o.organization_id = p.organization_id and o.subscription_delivery_source = 'branded'
                      and o.subscription_delivery_purchase_id = p.id and o.status = 'delivered'
                    order by o.target_delivery_date) as recorded_deliveries,
                    addr.delivery_line1, addr.delivery_line2, addr.delivery_city, addr.delivery_postal,
                    p.paused_after
                from public.branded_subscription_purchases p
                join public.branded_subscription_plans pl on pl.id = p.plan_id
                {DeliveryAddressJoin}
                where p.organization_id = @org_id
                  and p.customer_id = @customer_id
                  and p.status in ('active', 'paused')
                {cardSql}
            ) purchases
            order by
                case status when 'active' then 0 when 'paused' then 1 else 2 end,
                next_delivery_date nulls last,
                id
            """, conn);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("customer_id", customerId);
        cmd.Parameters.AddWithValue("scope", appScope);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadPurchase(reader));
        }

        return rows;
    }

    private static PurchaseRow ReadPurchase(NpgsqlDataReader reader)
    {
        var varieties = reader.IsDBNull(9) ? Array.Empty<string>() : reader.GetFieldValue<string[]>(9);
        var skipped = reader.IsDBNull(10) ? Array.Empty<DateOnly>() : reader.GetFieldValue<DateOnly[]>(10);
        return new PurchaseRow(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateOnly>(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<DateOnly>(7),
            reader.IsDBNull(8) ? null : reader.GetInt16(8),
            varieties,
            skipped,
            "branded",
            reader.GetFieldValue<DateOnly[]>(11),
            ReadDeliveryAddress(reader, 12),
            reader.IsDBNull(16) ? null : reader.GetFieldValue<DateOnly>(16));
    }

    private static async Task<Guid?> FindPurchaseOrganizationAsync(
        NpgsqlConnection conn, Guid purchaseId, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select p.organization_id
            from public.branded_subscription_purchases p
            join public.app_customer_farm_links l
              on l.customer_id = p.customer_id and l.organization_id = p.organization_id
            where p.id = @id and l.user_id = @user_id
            union all
            select p.organization_id
            from public.customer_subscription_purchases p
            join public.app_customer_farm_links l
              on l.customer_id = p.customer_id and l.organization_id = p.organization_id
            where p.id = @id and l.user_id = @user_id
            limit 1
            """, conn);
        cmd.Parameters.AddWithValue("id", purchaseId);
        cmd.Parameters.AddWithValue("user_id", userId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private static async Task<PurchaseRow?> LoadPurchaseForUpdateAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid id,
        Guid organizationId,
        Guid customerId,
        CancellationToken cancellationToken)
    {
        await using (var branded = new NpgsqlCommand($$"""
            select
                p.id, pl.name, p.status, p.boxes_done, p.boxes_total, p.box_size_grams,
                p.first_delivery_date, p.next_delivery_date, p.delivery_weekday, p.varieties,
                coalesce(p.skipped_dates, '{}'::date[]), 'branded',
                array(select o.target_delivery_date from public.sales_orders o
                    where o.organization_id = p.organization_id and o.subscription_delivery_source = 'branded'
                      and o.subscription_delivery_purchase_id = p.id and o.status = 'delivered'
                    order by o.target_delivery_date),
                addr.delivery_line1, addr.delivery_line2, addr.delivery_city, addr.delivery_postal, p.paused_after
            from public.branded_subscription_purchases p
            join public.branded_subscription_plans pl on pl.id = p.plan_id
            {{DeliveryAddressJoin}}
            where p.id = @id
              and p.organization_id = @org_id
              and p.customer_id = @customer_id
            for update of p
            """, conn, tx))
        {
            branded.Parameters.AddWithValue("id", id);
            branded.Parameters.AddWithValue("org_id", organizationId);
            branded.Parameters.AddWithValue("customer_id", customerId);
            await using var reader = await branded.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                return ReadPurchaseForUpdate(reader);
            }
        }

        if (!await PurchaseTableExistsAsync(conn, tx, cancellationToken))
        {
            return null;
        }

        await using var card = new NpgsqlCommand($$"""
            select
                p.id, coalesce(v.name, 'Prepaid plan'), p.status, p.boxes_done, p.boxes_total, p.box_size_grams,
                p.first_delivery_date, p.next_delivery_date, p.delivery_weekday, p.varieties,
                coalesce(p.skipped_dates, '{}'::date[]), 'card',
                array(select o.target_delivery_date from public.sales_orders o
                    where o.organization_id = p.organization_id and o.subscription_delivery_source = 'card'
                      and o.subscription_delivery_purchase_id = p.id and o.status = 'delivered'
                    order by o.target_delivery_date),
                addr.delivery_line1, addr.delivery_line2, addr.delivery_city, addr.delivery_postal, p.paused_after
            from public.customer_subscription_purchases p
            left join public.customer_subscription_variants v
                on v.id = p.variant_id and v.organization_id = p.organization_id
            {{DeliveryAddressJoin}}
            where p.id = @id
              and p.organization_id = @org_id
              and p.customer_id = @customer_id
            for update of p
            """, conn, tx);
        card.Parameters.AddWithValue("id", id);
        card.Parameters.AddWithValue("org_id", organizationId);
        card.Parameters.AddWithValue("customer_id", customerId);
        await using var cardReader = await card.ExecuteReaderAsync(cancellationToken);
        if (!await cardReader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadPurchaseForUpdate(cardReader);
    }

    private static PurchaseRow ReadPurchaseForUpdate(NpgsqlDataReader reader)
    {
        var varieties = reader.IsDBNull(9) ? Array.Empty<string>() : reader.GetFieldValue<string[]>(9);
        var skipped = reader.IsDBNull(10) ? Array.Empty<DateOnly>() : reader.GetFieldValue<DateOnly[]>(10);
        return new PurchaseRow(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateOnly>(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<DateOnly>(7),
            reader.IsDBNull(8) ? null : reader.GetInt16(8),
            varieties,
            skipped,
            reader.GetString(11),
            reader.GetFieldValue<DateOnly[]>(12),
            ReadDeliveryAddress(reader, 13),
            reader.IsDBNull(17) ? null : reader.GetFieldValue<DateOnly>(17));
    }

    private static async Task SetPurchaseStatusAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        PurchaseRow purchase,
        string status,
        DateOnly? pausedAfter,
        CancellationToken cancellationToken)
    {
        var table = purchase.Source == "card"
            ? "public.customer_subscription_purchases"
            : "public.branded_subscription_purchases";
        await using var cmd = new NpgsqlCommand($"""
            update {table}
               set status = @status, paused_after = @paused_after, updated_at = now()
             where id = @id
            """, conn, tx);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddTyped("paused_after", NpgsqlDbType.Date, pausedAfter);
        cmd.Parameters.AddWithValue("id", purchase.Id);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SetPurchaseNextDateAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        PurchaseRow purchase,
        DateOnly next,
        CancellationToken cancellationToken)
    {
        var table = purchase.Source == "card"
            ? "public.customer_subscription_purchases"
            : "public.branded_subscription_purchases";
        await using var cmd = new NpgsqlCommand($"""
            update {table}
               set next_delivery_date = @next, updated_at = now()
             where id = @id
            """, conn, tx);
        cmd.Parameters.AddWithValue("next", next);
        cmd.Parameters.AddWithValue("id", purchase.Id);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SkipPurchaseAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        PurchaseRow purchase,
        DateOnly next,
        DateOnly[] skipped,
        CancellationToken cancellationToken)
    {
        var table = purchase.Source == "card"
            ? "public.customer_subscription_purchases"
            : "public.branded_subscription_purchases";
        await using var cmd = new NpgsqlCommand($"""
            update {table}
               set next_delivery_date = @next,
                   skipped_dates = @skipped,
                   updated_at = now()
             where id = @id
            """, conn, tx);
        cmd.Parameters.AddWithValue("next", next);
        cmd.Parameters.Add(new NpgsqlParameter("skipped", NpgsqlDbType.Array | NpgsqlDbType.Date) { Value = skipped });
        cmd.Parameters.AddWithValue("id", purchase.Id);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<AppSkipCutoff> LoadSkipCutoffAsync(
        NpgsqlConnection conn, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select change_cutoff_value, change_cutoff_unit
            from public.customer_subscription_settings
            where organization_id = @org_id
            """, conn);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new AppSkipCutoff(1, "days");
        }

        return new AppSkipCutoff(reader.GetInt32(0), reader.GetString(1));
    }

    private static async Task<string> LoadFarmTimezoneAsync(
        NpgsqlConnection conn, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "select coalesce(nullif(btrim(timezone), ''), 'UTC') from public.organizations where id = @id",
            conn);
        cmd.Parameters.AddWithValue("id", organizationId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string ?? "UTC";
    }

    private static async Task<string> LoadFarmNameAsync(
        NpgsqlConnection conn, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("select name from public.organizations where id = @id", conn);
        cmd.Parameters.AddWithValue("id", organizationId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string ?? "Farm";
    }

    private sealed record PurchaseRow(
        Guid Id,
        string PlanName,
        string Status,
        int BoxesDone,
        int BoxesTotal,
        int BoxSizeGrams,
        DateOnly? FirstDeliveryDate,
        DateOnly? NextDeliveryDate,
        short? DeliveryWeekday,
        IReadOnlyList<string> Varieties,
        IReadOnlyList<DateOnly> SkippedDates,
        string Source,
        IReadOnlyList<DateOnly> RecordedDeliveries,
        AppSubscriptionAddress? DeliveryAddress,
        DateOnly? PausedAfter);

    /// <summary>
    /// True unless a different login holds <c>@phone</c> as its SMS-verified
    /// number. Such a login owns the farm customer matched by that phone, so an
    /// unverified profile with the same number must not claim it.
    /// </summary>
    private const string PhoneNotVerifiedElsewhere = """
        not exists (
            select 1 from public.shiso_customers v
             where v.phone = @phone
               and v.phone_verified
               and v.user_id <> @user_id)
        """;

    /// <summary>
    /// The address this plan was ordered to: the street copied onto its checkout
    /// order, else the farm customer's street for plans the farm added without one.
    /// Saved app addresses are not read, so deleting them does not clear it.
    /// Exposes <c>delivery_line1</c>, <c>delivery_line2</c>, <c>delivery_city</c>, <c>delivery_postal</c>.
    /// </summary>
    private const string DeliveryAddressJoin = """
        left join lateral (
            select a.line1 as delivery_line1, a.line2 as delivery_line2,
                   a.city as delivery_city, a.postal as delivery_postal
            from (
                select so.delivery_address_line1 as line1, so.delivery_address_line2 as line2,
                       so.delivery_city as city, so.delivery_postal_code as postal, 0 as rank
                from public.sales_orders so
                where so.id = p.sales_order_id
                  and so.organization_id = p.organization_id
                  and nullif(btrim(so.delivery_address_line1), '') is not null
                union all
                select c.delivery_address_line1, c.delivery_address_line2,
                       c.delivery_city, c.delivery_postal_code, 1
                from public.customers c
                where c.id = p.customer_id
                  and c.organization_id = p.organization_id
                  and nullif(btrim(c.delivery_address_line1), '') is not null
            ) a
            order by a.rank
            limit 1
        ) addr on true
        """;

    private static AppSubscriptionAddress? ReadDeliveryAddress(NpgsqlDataReader reader, int first)
    {
        if (reader.IsDBNull(first))
        {
            return null;
        }

        static string? Text(NpgsqlDataReader r, int i) =>
            r.IsDBNull(i) ? null : r.GetString(i).Trim() is { Length: > 0 } s ? s : null;

        return new AppSubscriptionAddress(
            reader.GetString(first).Trim(),
            Text(reader, first + 1),
            Text(reader, first + 2) ?? string.Empty,
            Text(reader, first + 3) ?? string.Empty);
    }
}

public sealed record AppSubscriptionActionRequest(
    string? Scope,
    Guid? OrganizationId,
    string? Action);

public sealed record AppSubscriptionsList(IReadOnlyList<AppFarmSubscriptions> Farms);

public sealed record AppFarmSubscriptions(
    Guid OrganizationId,
    string FarmName,
    AppSubscriptionAddress? Address,
    IReadOnlyList<AppSubscriptionDto> Subscriptions);

public sealed record AppSubscriptionAddress(
    string Line1,
    string? Line2,
    string City,
    string PostalCode);

public sealed record AppSkipCutoff(int Value, string Unit);

public sealed record AppSubscriptionDto(
    Guid Id,
    string PlanName,
    string Status,
    int BoxSizeGrams,
    int OrdersDelivered,
    int OrdersPending,
    DateOnly? NextDeliveryDate,
    DateTimeOffset? SkipCutoffAt,
    IReadOnlyList<AppSubscriptionDelivery> Deliveries,
    AppSubscriptionAddress? DeliveryAddress,
    DateOnly? UnskipDate,
    DateOnly? PausedAfter);

public sealed record AppSubscriptionDelivery(
    DateOnly Date,
    string State,
    IReadOnlyList<AppSubscriptionContent> Contents);

public sealed record AppSubscriptionContent(string Name);
