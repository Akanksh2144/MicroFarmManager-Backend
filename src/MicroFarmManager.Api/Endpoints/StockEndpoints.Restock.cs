using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Ordering more: what runs out, how many to order and from whom, and what's on its way. The order itself
/// is sent by a person on WhatsApp. It's saved here only once they say they sent it.
/// </summary>
public static partial class StockEndpoints
{
    private static void MapRestock(RouteGroupBuilder group)
    {
        group.MapGet("/restock", RestockAsync).WithName("ListRestock").RequirePermission("inventory:receive");
        group.MapGet("/restock-orders", RestockOrdersAsync).WithName("ListRestockOrders").RequirePermission("inventory:receive");
        group.MapPost("/restock-orders", PlaceRestockAsync).WithName("PlaceRestockOrder").RequirePermission("inventory:receive").WithIdempotency();
        group.MapPost("/restock-orders/{id:guid}/stop", StopRestockAsync).WithName("StopRestockOrder").RequirePermission("inventory:receive");
        group.MapPut("/sources", SetSourceAsync).WithName("SetStockSource").RequirePermission("inventory:receive");
        group.MapPut("/suppliers/{id:guid}/phone", SetSupplierPhoneAsync).WithName("SetStockSupplierPhone").RequirePermission("inventory:receive");
    }

    /// <summary>
    /// What's low or sold out and not already on its way, the most urgent first. <paramref name="also"/> adds
    /// sizes someone chose themselves, whatever they have left.
    /// </summary>
    private static async Task<IResult> RestockAsync(
        [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, Guid[]? also, CancellationToken cancellationToken)
    {
        if (also?.Length > MaxLines)
        {
            return EndpointHelpers.Invalid(nameof(also), $"Choose up to {MaxLines} sizes at a time.");
        }

        await using var command = dataSource.CreateCommand($"""
            with {SizesSql},
            needed as (
                select s.*, n.units
                from sizes s
                cross join lateral (
                    select nullif(private.restock_units(
                        coalesce(s.to_sell, 0), s.short, s.coming + s.being_made, s.units_sold, s.sold_over, s.loose_unit is not null), 0) as units
                ) n
                where s.id = any (@also)
                   or (s.is_low or s.is_sold_out) and (s.coming + s.being_made = 0 or n.units is not null)
            )
            select s.id, s.group_id, s.group_name, s.label, img.public_url, s.counts_stock, coalesce(s.to_sell, 0), coalesce(s.short, 0),
                   case when s.goes_soon then s.lasts end, s.coming, s.being_made, s.units, coalesce(src.made_here, false), src.supplier_id, u.name, u.phone, s.loose_unit
            from needed s
            left join private.size_sources(@org_id, array(select id from needed)) src on src.product_id = s.id
            left join public.suppliers u on u.id = src.supplier_id and u.organization_id = @org_id
            left join lateral (
                select i.public_url from public.product_group_images i
                where i.group_id = s.group_id and i.organization_id = @org_id
                order by i.option_position is not null, i.sort_order
                limit 1
            ) img on true
            order by (s.is_low or s.is_sold_out) desc, s.is_sold_out desc, s.lasts nulls last, s.units_sold desc, lower(s.group_name), s.size_order, s.id
            limit {MaxLines}
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("also", NpgsqlDbType.Array | NpgsqlDbType.Uuid, also ?? []);
        var items = new List<RestockItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new RestockItem(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetBoolean(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.IsDBNull(8) ? null : reader.GetInt32(8),
                reader.GetInt32(9),
                reader.GetInt32(10),
                reader.IsDBNull(11) ? null : reader.GetInt32(11),
                reader.GetBoolean(12),
                reader.IsDBNull(13) ? null : new RestockSupplier(reader.GetGuid(13), reader.GetString(14), reader.IsDBNull(15) ? null : reader.GetString(15)),
                reader.IsDBNull(16) ? null : reader.GetString(16)));
        }

        return Results.Ok(items);
    }

    /// <summary>What's on its way, the oldest order first because that's the one to ask about.</summary>
    private static async Task<IResult> RestockOrdersAsync(
        [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select o.id, o.kind, u.id, u.name, u.phone, o.created_at,
                   coalesce(nullif(btrim(m.display_name), ''), split_part(who.email, '@', 1)),
                   l.product_id, coalesce(g.name, p.name), nullif(concat_ws(', ', p.option1, p.option2, p.option3), ''), img.public_url, l.units, l.received, p.loose_unit
            from public.restock_orders o
            join private.restock_lines(@org_id) l on l.restock_order_id = o.id
            join public.products p on p.id = l.product_id and p.organization_id = o.organization_id
            left join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id
            left join public.suppliers u on u.id = o.supplier_id and u.organization_id = o.organization_id
            left join auth.users who on who.id = o.created_by
            left join public.organization_memberships m on m.organization_id = o.organization_id and m.user_id = o.created_by
            left join lateral (
                select i.public_url from public.product_group_images i
                where i.group_id = p.group_id and i.organization_id = p.organization_id
                order by i.option_position is not null, i.sort_order
                limit 1
            ) img on true
            where o.organization_id = @org_id and o.ended is null
            order by o.created_at, o.id, l.line_number
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        var orders = new List<RestockOrder>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetGuid(0);
            if (orders.Count == 0 || orders[^1].Id != id)
            {
                orders.Add(new RestockOrder(
                    id,
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : new RestockSupplier(reader.GetGuid(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)),
                    reader.GetFieldValue<DateTimeOffset>(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    []));
            }

            orders[^1].Lines.Add(new RestockOrderLine(
                reader.GetGuid(7),
                reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetInt32(11),
                reader.GetInt32(12),
                reader.IsDBNull(13) ? null : reader.GetString(13)));
        }

        return Results.Ok(orders);
    }

    private static async Task<IResult> PlaceRestockAsync(
        [FromBody] PlaceRestockRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (CheckLines(request.Lines?.Count) is { } wrongLines)
        {
            return wrongLines;
        }

        const string HowMany = "Type how many to order, from 1 to 1,000,000.";
        var errors = new Dictionary<string, string[]>();
        var kind = EndpointHelpers.TrimOrNull(request.Kind)?.ToLowerInvariant();
        if (kind is not ("buy" or "make"))
        {
            errors["kind"] = ["Choose buy or make."];
        }

        if (kind == "buy" && request.SupplierId is null)
        {
            errors["supplierId"] = ["Pick a supplier."];
        }

        for (var i = 0; i < request.Lines!.Count; i++)
        {
            if (request.Lines[i].Units is < 1 or > MaxLooseUnits)
            {
                errors[$"lines[{i}].units"] = [HowMany];
            }
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var orgId = tenant.FarmId.Value;
        var payload = JsonSerializer.Serialize(request.Lines.Select(l => new { product_id = l.ProductId, units = l.Units, coming = l.Coming }));
        var result = await SaveAsync(dataSource, user, async (connection, transaction) =>
        {
            if (await TooManyPacksAsync(
                connection, transaction, orgId, request.Lines.Select(l => (l.ProductId, l.Units)), "lines[{0}].units", HowMany, cancellationToken) is { } tooMany)
            {
                return tooMany;
            }

            await using var place = EndpointHelpers.Sql(connection, transaction,
                "select private.place_restock_order(@org_id, @kind, @supplier_id, @lines)::text");
            place.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("kind", NpgsqlDbType.Text, kind)
                .AddTyped("supplier_id", NpgsqlDbType.Uuid, kind == "buy" ? request.SupplierId : null)
                .AddTyped("lines", NpgsqlDbType.Jsonb, payload);
            using var answer = JsonDocument.Parse((string)(await place.ExecuteScalarAsync(cancellationToken))!);
            return answer.RootElement.TryGetProperty("moved", out var moved)
                ? Results.Problem(
                    title: "Already ordered",
                    detail: moved.GetArrayLength() == 1
                        ? "What's on its way changed for one size while you were here. Check the number again. Nothing was saved."
                        : $"What's on its way changed for {moved.GetArrayLength()} sizes while you were here. Check the numbers again. Nothing was saved.",
                    statusCode: StatusCodes.Status409Conflict,
                    extensions: new Dictionary<string, object?> { ["code"] = "restock_moved" })
                : Results.Ok(new PlaceRestockResponse(answer.RootElement.GetProperty("order_id").GetGuid()));
        }, cancellationToken);
        return Published(result, realtime, orgId, request.Lines.Select(l => l.ProductId));
    }

    /// <summary>Nobody waits for the rest any more, or it was ordered by mistake. What already came stays.</summary>
    private static async Task<IResult> StopRestockAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        var result = await SaveAsync(dataSource, user, async (connection, transaction) =>
        {
            await using var stop = EndpointHelpers.Sql(connection, transaction, "select private.stop_restock_order(@org_id, @id)");
            stop.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("id", NpgsqlDbType.Uuid, id);
            return await stop.ExecuteScalarAsync(cancellationToken) is true
                ? Results.NoContent()
                : EndpointHelpers.NotFound("That order was not found.");
        }, cancellationToken);
        return Published(result, realtime, orgId, []);
    }

    /// <summary>Where some sizes come from, asked once and remembered: a supplier, a new supplier's name, or made here.</summary>
    private static async Task<IResult> SetSourceAsync(
        [FromBody] StockSourceRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var productIds = request.ProductIds?.Distinct().ToArray() ?? [];
        if (productIds.Length is 0 or > MaxLines)
        {
            return EndpointHelpers.Invalid("productIds", $"Send 1 to {MaxLines} sizes at a time.");
        }

        var name = EndpointHelpers.TrimOrNull(request.SupplierName);
        if (name is { Length: > 150 })
        {
            return EndpointHelpers.Invalid("supplierName", "Keep the supplier's name to 150 characters.");
        }

        if (request.MadeHere == (request.SupplierId is not null || name is not null))
        {
            return EndpointHelpers.Invalid("supplierId", "Pick a supplier, or say that you make it.");
        }

        var orgId = tenant.FarmId.Value;
        return await SaveAsync(dataSource, user, async (connection, transaction) =>
        {
            var (supplierId, supplierError) = await SupplierAsync(connection, transaction, orgId, request.SupplierId, name, cancellationToken);
            if (supplierError is not null)
            {
                return supplierError;
            }

            await using var save = EndpointHelpers.Sql(connection, transaction, """
                update public.products set made_here = @made_here, usual_supplier_id = @supplier_id, source_chosen_at = now()
                where id = any (@ids) and organization_id = @org_id
                """);
            save.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, productIds)
                .AddTyped("made_here", NpgsqlDbType.Boolean, request.MadeHere)
                .AddTyped("supplier_id", NpgsqlDbType.Uuid, supplierId);
            return await save.ExecuteNonQueryAsync(cancellationToken) == 0 ? NoSuchSize() : Results.NoContent();
        }, cancellationToken);
    }

    private static async Task<IResult> SetSupplierPhoneAsync(
        Guid id,
        [FromBody] SupplierPhoneRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var phone = EndpointHelpers.TrimOrNull(request.Phone);
        if (phone is null || phone.Length > 50 || phone.Count(char.IsAsciiDigit) is < 8 or > 15)
        {
            return EndpointHelpers.Invalid("phone", "Type a WhatsApp number, like 98765 43210.");
        }

        await using var command = dataSource.CreateCommand(
            "update public.suppliers set phone = @phone where id = @id and organization_id = @org_id");
        command.Parameters
            .AddTyped("phone", NpgsqlDbType.Varchar, phone)
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 0
            ? EndpointHelpers.NotFound("That supplier was not found.")
            : Results.NoContent();
    }
}

public sealed record RestockSupplier(Guid Id, string Name, string? Phone);

/// <param name="ToSell">Means nothing when CountsStock is false.</param>
/// <param name="Short">What orders still wait for.</param>
/// <param name="DaysLeft">Only when that's within the brand's days.</param>
/// <param name="Coming">Already ordered from a supplier.</param>
/// <param name="BeingMade">Already being made here.</param>
/// <param name="Suggested">Enough for 30 days. Null when it hasn't sold, so there's nothing to go on.</param>
/// <param name="Supplier">Null when it's made here, or when nobody has said where it comes from.</param>
/// <param name="LooseUnit">g or ml when it's sold loose: every number here is then in that unit.</param>
public sealed record RestockItem(
    Guid ProductId,
    Guid GroupId,
    string Name,
    string? Label,
    string? ImageUrl,
    bool CountsStock,
    int ToSell,
    int Short,
    int? DaysLeft,
    int Coming,
    int BeingMade,
    int? Suggested,
    bool MadeHere,
    RestockSupplier? Supplier,
    string? LooseUnit);

public sealed record RestockOrderLine(Guid ProductId, string Name, string? Label, string? ImageUrl, int Units, int Received, string? LooseUnit);

/// <param name="Kind">buy or make.</param>
/// <param name="Supplier">Null for what's made here, and when the supplier was deleted.</param>
public sealed record RestockOrder(Guid Id, string Kind, RestockSupplier? Supplier, DateTimeOffset OrderedAt, string? OrderedBy, List<RestockOrderLine> Lines);

/// <param name="Coming">What the person saw as on its way, bought and made together. Refused when that changed.</param>
public sealed record PlaceRestockLine(Guid ProductId, int Units, int Coming = 0);

public sealed record PlaceRestockRequest(string? Kind, Guid? SupplierId, List<PlaceRestockLine>? Lines);

public sealed record PlaceRestockResponse(Guid OrderId);

/// <param name="SupplierName">A new supplier only needs a name. Ignored when SupplierId is sent.</param>
public sealed record StockSourceRequest(List<Guid>? ProductIds, Guid? SupplierId = null, string? SupplierName = null, bool MadeHere = false);

public sealed record SupplierPhoneRequest(string? Phone);
