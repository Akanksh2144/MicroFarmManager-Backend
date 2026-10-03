using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;
using LineRequest = MicroFarmManager.Api.Endpoints.BuyerOrderEndpoints.LineRequest;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Standing orders: one outlet orders the same products from a farm on chosen weekdays. About
/// <see cref="PlaceAhead"/> before each delivery's cutoff, <see cref="PlaceDueAsync"/> places it as a
/// normal Tatsoi order, which the buyer can cancel until the farm confirms. Admins and outlet managers
/// set them up and change their items and days (orders go out without approval, and as them); anyone
/// who orders for the outlet can skip a date or pause it.
/// </summary>
public static class BuyerStandingOrderEndpoints
{
    public static readonly TimeSpan PlaceAhead = TimeSpan.FromHours(48);
    private const int MaxLines = 100;
    private const int MaxQuantity = 10_000;
    private const int UpcomingShown = 8;

    public sealed record CreateRequest(Guid FarmId, Guid LocationId, string? Name, List<int>? Weekdays, List<LineRequest>? Lines);

    /// <param name="Lines">Replaces every line when sent.</param>
    public sealed record UpdateRequest(string? Name, List<int>? Weekdays, bool? Paused, List<LineRequest>? Lines);

    public sealed record SkipRequest(List<DateOnly>? Dates, bool? Skip);

    public static IEndpointRouteBuilder MapBuyerStandingOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/buyer/standing-orders").RequireAuthorization();
        group.MapGet("/", ListAsync).WithName("ListBuyerStandingOrders");
        group.MapPost("/", CreateAsync).WithName("CreateBuyerStandingOrder");
        group.MapGet("/{id:guid}", GetAsync).WithName("GetBuyerStandingOrder");
        group.MapPatch("/{id:guid}", UpdateAsync).WithName("UpdateBuyerStandingOrder");
        group.MapPost("/{id:guid}/skips", SkipAsync).WithName("SkipBuyerStandingOrderDates");
        group.MapDelete("/{id:guid}", DeleteAsync).WithName("DeleteBuyerStandingOrder");
        return app;
    }

    private static bool CanEdit(BuyerMembership member, Guid locationId) =>
        member.IsAdmin || (member.Role == BuyerAccess.Roles.OutletManager && BuyerAccess.Covers(member.LocationIds, locationId));

    private static bool CanSkip(BuyerMembership member, Guid locationId) =>
        member.Role != BuyerAccess.Roles.Accounts && BuyerAccess.Covers(member.LocationIds, locationId);

    private static int IsoDay(DateOnly date) => date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;

    private static bool ZoneDelivers(FarmOutlet outlet, DateOnly date) =>
        outlet.Zone is not { DeliveryDays.Length: > 0 } zone || zone.DeliveryDays.Contains((short)date.DayOfWeek);

    // ------------------------------------------------------------------------------ reads

    private static async Task<IResult> ListAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : Results.Ok(Array.Empty<BuyerStandingOrderResponse>());
        }

        var rows = await LoadAsync(conn, null, member.BusinessId, member.LocationIds, null, false, cancellationToken);
        var list = new List<BuyerStandingOrderResponse>(rows.Count);
        foreach (var row in rows)
        {
            list.Add(await RespondAsync(conn, member, row, cancellationToken));
        }

        return Results.Ok(list);
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : NotFound();
        }

        return await LoadOneAsync(conn, null, member, id, cancellationToken) is { } row
            ? Results.Ok(await RespondAsync(conn, member, row, cancellationToken))
            : NotFound();
    }

    // ------------------------------------------------------------------------------ writes

    private static async Task<IResult> CreateAsync(
        ClaimsPrincipal user,
        [FromBody] CreateRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (request.FarmId == Guid.Empty)
        {
            return EndpointHelpers.Invalid("farmId", "Pick the farm to order from.");
        }

        if (request.LocationId == Guid.Empty)
        {
            return EndpointHelpers.Invalid("locationId", "Pick the outlet it delivers to.");
        }

        var name = EndpointHelpers.TrimOrNull(request.Name) ?? "Weekly order";
        if ((ValidateName(name) ?? ValidateWeekdays(request.Weekdays) ?? ValidateLines(request.Lines)) is { } invalid)
        {
            return invalid;
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        if (!CanEdit(member, request.LocationId))
        {
            return BuyerAccess.NotAllowed("Admins and the outlet’s manager set up standing orders, since their orders go out without approval.");
        }

        if (await CheckOfferAsync(conn, tx, member, request.FarmId, request.LocationId, request.Weekdays!, request.Lines!, cancellationToken) is { } refused)
        {
            return refused;
        }

        var id = Guid.NewGuid();
        await using (var insert = EndpointHelpers.Sql(conn, tx, """
            insert into public.buyer_standing_orders (
                id, organization_id, buyer_business_id, buyer_location_id, name, weekdays, owner_id, owner_name)
            values (@id, @org_id, @business_id, @location_id, @name, @weekdays, @owner_id, @owner_name)
            """))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("org_id", request.FarmId);
            insert.Parameters.AddWithValue("business_id", member.BusinessId);
            insert.Parameters.AddWithValue("location_id", request.LocationId);
            insert.Parameters.AddWithValue("name", name);
            insert.Parameters.AddWithValue("weekdays", Weekdays(request.Weekdays!));
            insert.Parameters.AddWithValue("owner_id", userId);
            insert.Parameters.AddTyped("owner_name", NpgsqlDbType.Text, await BuyerOrderEndpoints.MemberNameAsync(conn, tx, member.MemberId, cancellationToken));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await WriteLinesAsync(conn, tx, id, request.FarmId, request.Lines!, cancellationToken);
        var row = (await LoadOneAsync(conn, tx, member, id, cancellationToken))!;
        await tx.CommitAsync(cancellationToken);
        return Results.Created($"/api/v1/buyer/standing-orders/{id}", await RespondAsync(conn, member, row, cancellationToken));
    }

    private static async Task<IResult> UpdateAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromBody] UpdateRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        var name = EndpointHelpers.TrimOrNull(request.Name);
        if (((name is null ? null : ValidateName(name))
            ?? (request.Weekdays is null ? null : ValidateWeekdays(request.Weekdays))
            ?? (request.Lines is null ? null : ValidateLines(request.Lines))) is { } invalid)
        {
            return invalid;
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        if (await LoadOneAsync(conn, tx, member, id, cancellationToken, forUpdate: true) is not { } row)
        {
            return NotFound();
        }

        var changesOrder = name is not null || request.Weekdays is not null || request.Lines is not null;
        if (changesOrder && !CanEdit(member, row.LocationId))
        {
            return BuyerAccess.NotAllowed("Only an admin or the outlet’s manager can change its products, days or name.");
        }

        if (!CanSkip(member, row.LocationId))
        {
            return BuyerAccess.NotAllowed("Accounts can’t change standing orders.");
        }

        if (changesOrder
            && await CheckOfferAsync(
                conn, tx, member, row.FarmId, row.LocationId,
                request.Weekdays ?? [.. row.Weekdays], request.Lines ?? [.. row.Lines], cancellationToken) is { } refused)
        {
            return refused;
        }

        await using (var update = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_standing_orders
            set name = coalesce(@name, name),
                weekdays = coalesce(@weekdays, weekdays),
                paused = coalesce(@paused, paused),
                owner_id = case when @takes_over then @user_id else owner_id end,
                owner_name = case when @takes_over then @owner_name else owner_name end
            where id = @id;
            -- Refused dates get another try once something the refusal may have been about changes.
            delete from public.buyer_standing_order_runs
            where standing_order_id = @id and status = 'failed' and (@takes_over or @paused is false);
            """))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddTyped("name", NpgsqlDbType.Text, name);
            update.Parameters.AddTyped("weekdays", NpgsqlDbType.Array | NpgsqlDbType.Smallint, request.Weekdays is null ? null : Weekdays(request.Weekdays));
            update.Parameters.AddTyped("paused", NpgsqlDbType.Boolean, request.Paused);
            update.Parameters.AddWithValue("takes_over", changesOrder);
            update.Parameters.AddWithValue("user_id", userId);
            update.Parameters.AddTyped(
                "owner_name", NpgsqlDbType.Text, changesOrder ? await BuyerOrderEndpoints.MemberNameAsync(conn, tx, member.MemberId, cancellationToken) : null);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        if (request.Lines is not null)
        {
            await using (var clear = EndpointHelpers.Sql(conn, tx, "delete from public.buyer_standing_order_lines where standing_order_id = @id"))
            {
                clear.Parameters.AddWithValue("id", id);
                await clear.ExecuteNonQueryAsync(cancellationToken);
            }

            await WriteLinesAsync(conn, tx, id, row.FarmId, request.Lines, cancellationToken);
        }

        var saved = (await LoadOneAsync(conn, tx, member, id, cancellationToken))!;
        await tx.CommitAsync(cancellationToken);
        return Results.Ok(await RespondAsync(conn, member, saved, cancellationToken));
    }

    private static async Task<IResult> SkipAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromBody] SkipRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (request.Dates is not { Count: > 0 and <= 60 } dates)
        {
            return EndpointHelpers.Invalid("dates", "Send from 1 to 60 dates.");
        }

        var skip = request.Skip ?? true;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        if (await LoadOneAsync(conn, tx, member, id, cancellationToken, forUpdate: true) is not { } row)
        {
            return NotFound();
        }

        if (!CanSkip(member, row.LocationId))
        {
            return BuyerAccess.NotAllowed("Accounts can’t change standing orders.");
        }

        if (skip && dates.Select(d => row.Runs.GetValueOrDefault(d)).FirstOrDefault(r => r is { Status: "placed" }) is { } placed)
        {
            return Results.Problem(
                $"{placed.OrderNumber ?? "That delivery"} is already placed. Cancel the order instead if you don’t need it.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Already placed");
        }

        await using (var cmd = EndpointHelpers.Sql(conn, tx, skip
            ? """
              insert into public.buyer_standing_order_skips (standing_order_id, delivery_date, created_by)
              select @id, d, @user_id from unnest(@dates) d
              on conflict do nothing
              """
            : "delete from public.buyer_standing_order_skips where standing_order_id = @id and delivery_date = any(@dates)"))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("user_id", userId);
            cmd.Parameters.AddWithValue("dates", dates.Distinct().ToArray());
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var saved = (await LoadOneAsync(conn, tx, member, id, cancellationToken))!;
        await tx.CommitAsync(cancellationToken);
        return Results.Ok(await RespondAsync(conn, member, saved, cancellationToken));
    }

    private static async Task<IResult> DeleteAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : NotFound();
        }

        if (await LoadOneAsync(conn, null, member, id, cancellationToken) is not { } row)
        {
            return NotFound();
        }

        if (!CanEdit(member, row.LocationId))
        {
            return BuyerAccess.NotAllowed("Only an admin or the outlet’s manager can stop a standing order. You can pause it or skip dates.");
        }

        await using var delete = new NpgsqlCommand("delete from public.buyer_standing_orders where id = @id", conn);
        delete.Parameters.AddWithValue("id", id);
        await delete.ExecuteNonQueryAsync(cancellationToken);
        return Results.NoContent();
    }

    // ------------------------------------------------------------------------------ placing

    /// <summary>
    /// Places every active standing order's deliveries whose cutoff is within <see cref="PlaceAhead"/>, unless
    /// skipped or already tried. Safe to run on every replica at once. Returns how many were tried.
    /// </summary>
    public static async Task<int> PlaceDueAsync(NpgsqlDataSource dataSource, IRealtimeEventService realtime, CancellationToken cancellationToken)
    {
        List<StandingRow> rows;
        var due = new List<BuyerOrderEndpoints.StandingDelivery>();
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            rows = await LoadAsync(conn, null, null, null, null, activeOnly: true, cancellationToken);
            foreach (var row in rows.Where(r => r.Lines.Count > 0))
            {
                if (await BuyerCatalogEndpoints.LoadOutletAsync(conn, null, row.FarmId, row.BusinessId, row.LocationId, cancellationToken) is not { } outlet)
                {
                    continue;
                }

                for (var i = 1; i <= 7; i++)
                {
                    var date = outlet.Today.AddDays(i);
                    var cutoff = outlet.CutoffFor(date);
                    if (row.Weekdays.Contains(IsoDay(date)) && outlet.Delivers(date) && cutoff - outlet.LocalNow <= PlaceAhead
                        && !row.Skips.Contains(date) && !row.Runs.ContainsKey(date))
                    {
                        due.Add(new BuyerOrderEndpoints.StandingDelivery(
                            row.Id, row.Name, row.FarmId, row.BusinessId, row.LocationId, row.OwnerId,
                            [.. row.Lines], date, cutoff));
                    }
                }
            }
        }

        var tried = 0;
        foreach (var delivery in due)
        {
            if ((await BuyerOrderEndpoints.PlaceStandingAsync(dataSource, realtime, delivery, cancellationToken)).Tried)
            {
                tried++;
            }
        }

        return tried;
    }

    // ------------------------------------------------------------------------------ helpers

    private static IResult? ValidateName(string name) =>
        name.Length > 60 ? EndpointHelpers.Invalid("name", "Keep the name to 60 characters.") : null;

    private static IResult? ValidateWeekdays(List<int>? weekdays) =>
        weekdays is not { Count: > 0 } || weekdays.Any(d => d is < 1 or > 7) || weekdays.Distinct().Count() != weekdays.Count
            ? EndpointHelpers.Invalid("weekdays", "Pick at least one weekday, 1 (Monday) to 7 (Sunday), each once.")
            : null;

    private static IResult? ValidateLines(List<LineRequest>? lines)
    {
        if (lines is not { Count: > 0 })
        {
            return EndpointHelpers.Invalid("lines", "Add at least one product.");
        }

        if (lines.Count > MaxLines)
        {
            return EndpointHelpers.Invalid("lines", $"A standing order can have at most {MaxLines} products.");
        }

        if (lines.Any(l => l.ProductId == Guid.Empty || l.Quantity is < 1 or > MaxQuantity))
        {
            return EndpointHelpers.Invalid("lines", $"Each product needs a quantity from 1 to {MaxQuantity}.");
        }

        return lines.Select(l => l.ProductId).Distinct().Count() != lines.Count ? EndpointHelpers.Invalid("lines", "List each product once.") : null;
    }

    private static short[] Weekdays(IEnumerable<int> weekdays) => [.. weekdays.Order().Select(d => (short)d)];

    /// <summary>The farm still serves the outlet, delivers there on those days, and sells those products.</summary>
    private static async Task<IResult?> CheckOfferAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        BuyerMembership member,
        Guid farmId,
        Guid locationId,
        IReadOnlyCollection<int> weekdays,
        IReadOnlyCollection<LineRequest> lines,
        CancellationToken cancellationToken)
    {
        if (await BuyerCatalogEndpoints.LoadOutletAsync(conn, tx, farmId, member.BusinessId, locationId, cancellationToken) is not { } outlet)
        {
            return BuyerCatalogEndpoints.NotServed();
        }

        if (outlet.Zone is { DeliveryDays.Length: > 0 } zone && weekdays.FirstOrDefault(d => !zone.DeliveryDays.Contains((short)(d % 7))) is > 0)
        {
            var days = string.Join(", ", zone.DeliveryDays.Order().Select(d => ((DayOfWeek)d).ToString()[..3]));
            return Results.Problem(
                $"{outlet.FarmName} delivers to {outlet.OutletName} on {days}. Pick from those days.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Not a delivery day");
        }

        var products = await BuyerCatalogEndpoints.LoadProductsAsync(conn, tx, outlet, [.. lines.Select(l => l.ProductId)], cancellationToken);
        return lines.Any(l => !products.ContainsKey(l.ProductId))
            ? EndpointHelpers.Invalid("lines", $"{outlet.FarmName} no longer sells one of these products. Refresh the catalog and try again.")
            : null;
    }

    private static async Task WriteLinesAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, Guid farmId, IReadOnlyList<LineRequest> lines, CancellationToken cancellationToken)
    {
        await using var insert = EndpointHelpers.Sql(conn, tx, """
            insert into public.buyer_standing_order_lines (standing_order_id, organization_id, product_id, quantity, position)
            select @id, @org_id, l.product_id, l.quantity, l.position
            from unnest(@products, @quantities, @positions) as l (product_id, quantity, position)
            """);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("org_id", farmId);
        insert.Parameters.AddWithValue("products", lines.Select(l => l.ProductId).ToArray());
        insert.Parameters.AddWithValue("quantities", lines.Select(l => l.Quantity).ToArray());
        insert.Parameters.AddWithValue("positions", lines.Select((_, i) => (short)(i + 1)).ToArray());
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record RunRow(string Status, Guid? OrderId, string? OrderNumber, string? Detail);

    private sealed record StandingRow(
        Guid Id,
        Guid FarmId,
        string FarmName,
        Guid BusinessId,
        Guid LocationId,
        string LocationName,
        string Name,
        int[] Weekdays,
        bool Paused,
        Guid? OwnerId,
        string? OwnerName,
        DateTimeOffset CreatedAt,
        List<LineRequest> Lines,
        HashSet<DateOnly> Skips,
        Dictionary<DateOnly, RunRow> Runs);

    private static async Task<StandingRow?> LoadOneAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, BuyerMembership member, Guid id, CancellationToken cancellationToken, bool forUpdate = false) =>
        (await LoadAsync(conn, tx, member.BusinessId, member.LocationIds, id, false, cancellationToken, forUpdate)).FirstOrDefault();

    /// <summary>Standing orders with their lines, and their skips and runs from yesterday on.</summary>
    private static async Task<List<StandingRow>> LoadAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid? businessId,
        Guid[]? locations,
        Guid? id,
        bool activeOnly,
        CancellationToken cancellationToken,
        bool forUpdate = false)
    {
        var rows = new List<StandingRow>();
        await using (var cmd = new NpgsqlCommand($"""
            select s.id, s.organization_id, o.name, s.buyer_business_id, s.buyer_location_id, bl.name, s.name, s.weekdays,
                   s.paused, s.owner_id, s.owner_name, s.created_at
            from public.buyer_standing_orders s
            join public.organizations o on o.id = s.organization_id
            join public.buyer_locations bl on bl.id = s.buyer_location_id
            where (@business_id::uuid is null or s.buyer_business_id = @business_id)
              and (@locations::uuid[] is null or cardinality(@locations) = 0 or s.buyer_location_id = any(@locations))
              and (@id::uuid is null or s.id = @id)
              and (not @active_only or not s.paused)
            order by s.created_at
            {(forUpdate ? "for update of s" : string.Empty)}
            """, conn, tx))
        {
            cmd.Parameters.AddTyped("business_id", NpgsqlDbType.Uuid, businessId);
            cmd.Parameters.AddTyped("locations", NpgsqlDbType.Array | NpgsqlDbType.Uuid, locations);
            cmd.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id);
            cmd.Parameters.AddWithValue("active_only", activeOnly);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new StandingRow(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetGuid(3),
                    reader.GetGuid(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    [.. reader.GetFieldValue<short[]>(7).Select(d => (int)d)],
                    reader.GetBoolean(8),
                    reader.IsDBNull(9) ? null : reader.GetGuid(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.GetFieldValue<DateTimeOffset>(11),
                    [],
                    [],
                    []));
            }
        }

        if (rows.Count == 0)
        {
            return rows;
        }

        var byId = rows.ToDictionary(r => r.Id);
        await using (var cmd = new NpgsqlCommand("""
            select standing_order_id, product_id, quantity from public.buyer_standing_order_lines
            where standing_order_id = any(@ids) order by standing_order_id, position;
            select standing_order_id, delivery_date from public.buyer_standing_order_skips
            where standing_order_id = any(@ids) and delivery_date >= current_date - 1;
            select r.standing_order_id, r.delivery_date, r.status, r.sales_order_id, upper(so.order_number), r.detail
            from public.buyer_standing_order_runs r
            left join public.sales_orders so on so.id = r.sales_order_id and so.organization_id = r.organization_id
            where r.standing_order_id = any(@ids) and r.delivery_date >= current_date - 1;
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("ids", byId.Keys.ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                byId[reader.GetGuid(0)].Lines.Add(new LineRequest(reader.GetGuid(1), reader.GetInt32(2)));
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                byId[reader.GetGuid(0)].Skips.Add(reader.GetFieldValue<DateOnly>(1));
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                byId[reader.GetGuid(0)].Runs[reader.GetFieldValue<DateOnly>(1)] = new RunRow(
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5));
            }
        }

        return rows;
    }

    /// <summary>The next delivery dates on its days, each open, skipped, placed or failed; dates past their cutoff only once tried.</summary>
    private static async Task<BuyerStandingOrderResponse> RespondAsync(
        NpgsqlConnection conn, BuyerMembership member, StandingRow row, CancellationToken cancellationToken)
    {
        var upcoming = new List<BuyerStandingDateResponse>();
        if (await BuyerCatalogEndpoints.LoadOutletAsync(conn, null, row.FarmId, row.BusinessId, row.LocationId, cancellationToken) is { } outlet)
        {
            for (var i = 1; i <= 42 && upcoming.Count < UpcomingShown; i++)
            {
                var date = outlet.Today.AddDays(i);
                if (!row.Weekdays.Contains(IsoDay(date)) || !ZoneDelivers(outlet, date))
                {
                    continue;
                }

                var cutoff = outlet.CutoffFor(date);
                var run = row.Runs.GetValueOrDefault(date);
                if (run is null && cutoff <= outlet.LocalNow)
                {
                    continue;
                }

                var status = run?.Status ?? (row.Skips.Contains(date) ? "skipped" : "open");
                upcoming.Add(new BuyerStandingDateResponse(
                    date, cutoff, status, run?.OrderId, run?.OrderNumber, run?.Detail, status == "open" ? cutoff - PlaceAhead : null));
            }
        }

        return new BuyerStandingOrderResponse(
            row.Id,
            row.FarmId,
            row.FarmName,
            row.LocationId,
            row.LocationName,
            row.Name,
            row.Weekdays,
            row.Paused,
            [.. row.Lines.Select(l => new BuyerStandingLineResponse(l.ProductId, l.Quantity))],
            upcoming,
            row.OwnerName,
            row.CreatedAt,
            CanEdit(member, row.LocationId),
            CanSkip(member, row.LocationId));
    }

    private static IResult NotFound() => EndpointHelpers.NotFound("No standing order with that id.");
}

public sealed record BuyerStandingLineResponse(Guid ProductId, int Quantity);

/// <param name="Status">open (placed about two days before the cutoff), skipped, placed or failed.</param>
/// <param name="Cutoff">When orders for the date close, in farm time.</param>
/// <param name="Detail">Why it could not be placed, when failed.</param>
/// <param name="PlacesAt">When it will be placed, in farm time, while open.</param>
public sealed record BuyerStandingDateResponse(
    DateOnly Date,
    DateTime Cutoff,
    string Status,
    Guid? OrderId,
    string? OrderNumber,
    string? Detail,
    DateTime? PlacesAt);

/// <param name="Weekdays">ISO weekdays, 1 (Monday) to 7 (Sunday).</param>
/// <param name="Owner">Who its orders are placed as.</param>
/// <param name="CanEdit">The caller can change its products, days and name, or stop it.</param>
/// <param name="CanSkip">The caller can skip dates and pause it.</param>
public sealed record BuyerStandingOrderResponse(
    Guid Id,
    Guid FarmId,
    string FarmName,
    Guid LocationId,
    string LocationName,
    string Name,
    IReadOnlyList<int> Weekdays,
    bool Paused,
    IReadOnlyList<BuyerStandingLineResponse> Lines,
    IReadOnlyList<BuyerStandingDateResponse> Upcoming,
    string? Owner,
    DateTimeOffset CreatedAt,
    bool CanEdit,
    bool CanSkip);
