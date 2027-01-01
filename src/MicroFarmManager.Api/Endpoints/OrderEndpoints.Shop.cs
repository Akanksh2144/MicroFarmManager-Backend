using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>An order from the brand's Shopify store: what changed there and waits for a person, and whether Shopify knows it was sent.</summary>
public static partial class OrderEndpoints
{
    private static void MapShopRoutes(RouteGroupBuilder group)
    {
        group.MapPost("/{id:guid}/shop/update", (
                Guid id, ShopChoiceRequest request, ClaimsPrincipal user, HttpContext http,
                [FromServices] MicroFarmDbContext db, [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant,
                [FromServices] ShopifyOrders orders, CancellationToken cancellationToken) =>
                ChooseAsync(ShopOrderChoice.Update, id, request, user, http, db, dataSource, tenant, orders, cancellationToken))
            .WithName("UpdateOrderFromShop").RequirePermission("orders:edit", "orders:fulfill").WithIdempotency();
        group.MapPost("/{id:guid}/shop/leave", (
                Guid id, ShopChoiceRequest request, ClaimsPrincipal user, HttpContext http,
                [FromServices] MicroFarmDbContext db, [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant,
                [FromServices] ShopifyOrders orders, CancellationToken cancellationToken) =>
                ChooseAsync(ShopOrderChoice.Leave, id, request, user, http, db, dataSource, tenant, orders, cancellationToken))
            .WithName("LeaveOrderAsItIs").RequirePermission("orders:edit", "orders:fulfill").WithIdempotency();
        group.MapPost("/{id:guid}/shop/tell", TellShopAgainAsync).WithName("TellShopAgain").RequirePermission("orders:edit", "orders:fulfill");
    }

    private static async Task<IResult> ChooseAsync(
        ShopOrderChoice choice, Guid id, ShopChoiceRequest request, ClaimsPrincipal user, HttpContext http, MicroFarmDbContext db,
        NpgsqlDataSource dataSource, ITenantContext tenant, ShopifyOrders orders, CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (await FindShopOrderAsync(id, http, db, dataSource, tenant, cancellationToken) is not var (connection, shopOrderId))
        {
            return Results.NotFound();
        }

        return await orders.ChooseAsync(connection, shopOrderId, choice, request.Seen, userId, cancellationToken) switch
        {
            null => await OrderSummaryAsync(db, id, cancellationToken),
            ShopOrderProblem.NotFound => Results.NotFound(),
            ShopOrderProblem.Nothing => CantChoose("nothing_to_do", "Already done", "Nothing is waiting for an answer any more."),
            ShopOrderProblem.ChangedAgain => CantChoose("changed_again", "It changed again", "This order changed again in Shopify. Look at it once more."),
            ShopOrderProblem.AlreadySent => CantChoose("already_sent", "Already sent", "This order was sent, so what's in it can't change."),
            _ => CantChoose("not_linked", "Link it first", "Something new on this order isn't linked to a product yet."),
        };
    }

    private static IResult CantChoose(string code, string title, string detail) => Results.Problem(
        detail, statusCode: StatusCodes.Status409Conflict, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    private static async Task<IResult> TellShopAgainAsync(
        Guid id,
        HttpContext http,
        [FromServices] MicroFarmDbContext db,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ShopifyOrders orders,
        CancellationToken cancellationToken)
    {
        if (await FindShopOrderAsync(id, http, db, dataSource, tenant, cancellationToken) is not var (connection, _))
        {
            return Results.NotFound();
        }

        return await orders.TellNowAsync(connection, id, cancellationToken) is { } told
            ? Results.Ok(told)
            : CantChoose("telling", "Already trying", "Shopify is being told right now. Look again in a moment.");
    }

    /// <summary>The store an order came from and its number there. Null when there's no such order, or the store isn't connected now.</summary>
    private static async Task<(ShopifyConnection Connection, string ShopOrderId)?> FindShopOrderAsync(
        Guid id, HttpContext http, MicroFarmDbContext db, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken)
    {
        var facilityId = await db.SalesOrders.Where(o => o.Id == id).Select(o => (Guid?)o.FacilityId).FirstOrDefaultAsync(cancellationToken);
        if (facilityId is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken)).Allows(facilityId.Value))
        {
            return null;
        }

        var (connectionId, shopOrderId) = (Guid.Empty, "");
        await using (var find = dataSource.CreateCommand("""
            select m.connection_id, m.external_order_id from public.integration_order_imports m
            where m.sales_order_id = @id and m.organization_id = @org_id and m.status = 'imported'
            """))
        {
            find.Parameters.AddWithValue("id", id);
            find.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            (connectionId, shopOrderId) = (reader.GetGuid(0), reader.GetString(1));
        }

        return await ShopifyConnections.LoadByIdAsync(dataSource, connectionId, cancellationToken) is { Follows: true } connection ? (connection, shopOrderId) : null;
    }

    /// <summary>Staff said Shopify shouldn't write to the customer. It's told a moment after the order moved, so this is in time.</summary>
    private static async Task DontTellCustomerAsync(NpgsqlDataSource dataSource, Guid orgId, Guid orderId)
    {
        await using var quiet = dataSource.CreateCommand("""
            update public.integration_order_sends set notify_customer = false
            where sales_order_id = @id and organization_id = @org_id and tell_at is not null
            """);
        quiet.Parameters.AddWithValue("id", orderId);
        quiet.Parameters.AddWithValue("org_id", orgId);
        await quiet.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private static async Task<OrderShop?> LoadShopAsync(NpgsqlDataSource dataSource, Guid orgId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var load = dataSource.CreateCommand($"""
            select c.shop_domain, m.external_order_id, c.location_id is not null and c.disconnected_at is null, c.tell_when_sent,
                   case when {ShopLook.FitsSql("m", "so")} then m.look::text end, m.shop_updated_at, case when m.look ->> 'address' = 'true' then m.payload::text end,
                   so.status::text, case when {ShopifySendErrors.NeedsLookSql} then s.error end, (m.followed ->> 'kept')::numeric,
                   (select jsonb_object_agg(p.id, photo.public_url)
                    from jsonb_array_elements(m.look -> 'items') item
                    join public.products p on p.id = (item ->> 'product_id')::uuid and p.organization_id = so.organization_id
                    join lateral (
                        select i.public_url from public.product_group_images i
                        where i.group_id = p.group_id and i.organization_id = p.organization_id
                        order by private.size_photo_rank(i.option_position, i.option_values, p.option1, p.option2, p.option3), i.sort_order
                        limit 1
                    ) photo on true)::text,
                   (select coalesce(sum(l.quantity_ordered - l.refunded_quantity), 0)::integer from public.sales_order_lines l
                    where l.sales_order_id = so.id and l.organization_id = so.organization_id and l.line_kind <> 'delivery_fee')
            from public.sales_orders so
            join public.integration_order_imports m on m.sales_order_id = so.id and m.organization_id = so.organization_id and m.status = 'imported'
            join public.integration_connections c on c.id = m.connection_id and c.organization_id = m.organization_id and c.provider = 'shopify'
            left join public.integration_order_sends s on s.sales_order_id = so.id and s.organization_id = so.organization_id
            where so.id = @id and so.organization_id = @org_id
            """);
        load.Parameters.AddTyped("id", NpgsqlDbType.Uuid, orderId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var (domain, shopOrderId, follows) = (reader.GetString(0), reader.GetString(1), reader.GetBoolean(2));
        decimal? kept = reader.IsDBNull(9) ? null : reader.GetDecimal(9);
        if (!follows)
        {
            return new(domain, shopOrderId, kept, false, null, null);
        }

        OrderShopLook? shown = null;
        if (ShopLook.Read(Text(reader, 4)) is { } look)
        {
            var photos = Text(reader, 10) is { } found ? JsonSerializer.Deserialize<Dictionary<Guid, string>>(found)! : [];
            var canUpdate = look.Kind == ShopLook.Changed && reader.GetString(7) == PgEnum.Label(SalesOrderStatus.Packed) && look.Items.All(item => item.Unlinked is not true);
            shown = new(
                look.Kind,
                [.. look.Items.Select(item => new OrderShopLookItem(
                    item.Name, item.From, item.To, item.ProductId is { } product ? photos.GetValueOrDefault(product) : null, item.Unlinked is true))],
                look.Delivery,
                look.Total,
                Text(reader, 6) is { } payload ? NewAddress(payload) : null,
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                canUpdate,
                canUpdate && reader.GetInt32(11) + look.Items.Sum(item => item.To - item.From) <= 0);
        }

        return new(domain, shopOrderId, kept, reader.GetBoolean(3), shown, Text(reader, 8));
    }

    /// <summary>Where it goes now, in one line.</summary>
    private static string? NewAddress(string payload)
    {
        using var order = JsonDocument.Parse(payload);
        return ShopifyOrder.Parse(order.RootElement).Address is { } to
            ? string.Join(", ", new[] { to.Name, to.Line1, to.Line2, to.City, to.Province, to.PostalCode }.Where(part => !string.IsNullOrWhiteSpace(part)))
            : null;
    }
}

/// <param name="Seen">The <see cref="OrderShopLook.Seen"/> they looked at, so nobody says yes to something newer.</param>
public sealed record ShopChoiceRequest(DateTimeOffset? Seen);

/// <summary>An order's other half, in the brand's Shopify store.</summary>
/// <param name="ShopDomain">With <paramref name="ShopOrderId"/>, where to open it in Shopify.</param>
/// <param name="Kept">What Shopify has of the customer's money, when something came off the order. Otherwise it has the total, or nothing.</param>
/// <param name="TellsWhenSent">Shopify hears it when this order is sent from here.</param>
/// <param name="Look">What changed there and waits for a person. Null when nothing does.</param>
/// <param name="TellError">Why Shopify doesn't know that it was sent, when a person should hear about it.</param>
public sealed record OrderShop(string ShopDomain, string ShopOrderId, decimal? Kept, bool TellsWhenSent, OrderShopLook? Look, string? TellError);

/// <param name="Error">Why Shopify still doesn't know that it was sent: one of <see cref="ShopifyErrors"/> or <see cref="ShopifySendErrors"/>. Null when it does.</param>
public sealed record ShopTold(string? Error);

/// <param name="Kind">changed (after it was packed, or something on it isn't linked), added (after it was sent or cancelled here) or cancelled (after it was sent).</param>
/// <param name="Address">Where it goes now, when that changed.</param>
/// <param name="Seen">When it had changed last in Shopify.</param>
/// <param name="CanUpdate">The order here can be made the same. Otherwise it can only be left as it is.</param>
/// <param name="Empties">Nothing is left on it in Shopify, so making it the same cancels it.</param>
public sealed record OrderShopLook(
    string Kind, IReadOnlyList<OrderShopLookItem> Items, ShopLookAmount? Delivery, ShopLookAmount? Total, string? Address, DateTimeOffset? Seen, bool CanUpdate, bool Empties);

/// <param name="From">How many are on the order here. <paramref name="To"/> is how many are on it in Shopify.</param>
/// <param name="Unlinked">It isn't linked to a product here yet.</param>
public sealed record OrderShopLookItem(string Name, int From, int To, string? ImageUrl, bool Unlinked);
