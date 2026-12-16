using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

public static partial class OrderEndpoints
{
    private const int DefaultHistoryLimit = 25;
    private const int MaxHistoryLimit = 100;

    private static readonly string[] HistoryStatuses = ["delivered", "cancelled"];

    private static void MapHistoryRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/history", ListHistoryAsync)
            .WithName("ListOrderHistory")
            .RequirePermission("orders:view");
    }

    /// <summary>
    /// Delivered and cancelled orders, newest delivery first, a page at a time with the
    /// total that match. <c>q</c> matches the order number (with or without <c>#</c> and
    /// hyphens), the customer's name or company, and a storefront's own order name.
    /// </summary>
    private static async Task<IResult> ListHistoryAsync(
        HttpContext http,
        [FromServices] MicroFarmDbContext db,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        string? q,
        string? status,
        Guid? customerId,
        string? channel,
        Guid? facilityId,
        [FromQuery(Name = "from")] DateOnly? fromDate,
        [FromQuery(Name = "to")] DateOnly? toDate,
        int? offset,
        int? limit,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(status) && !HistoryStatuses.Contains(status.Trim()))
        {
            return EndpointHelpers.Invalid(nameof(status), $"Unknown status. Expected one of: {string.Join(", ", HistoryStatuses)}.");
        }

        if (!string.IsNullOrWhiteSpace(channel) && !OrderChannels.All.Contains(channel.Trim()))
        {
            return EndpointHelpers.Invalid(nameof(channel), $"Unknown channel. Expected one of: {string.Join(", ", OrderChannels.All)}.");
        }

        if (limit is <= 0 or > MaxHistoryLimit)
        {
            return EndpointHelpers.Invalid(nameof(limit), $"Limit must be between 1 and {MaxHistoryLimit}.");
        }

        if (offset is < 0)
        {
            return EndpointHelpers.Invalid(nameof(offset), "Offset can't be negative.");
        }

        if (fromDate > toDate)
        {
            return EndpointHelpers.Invalid("from", "'from' must be on or before 'to'.");
        }

        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
        Guid[]? facilities = null;
        if (facilityId is { } requestedFacility)
        {
            if (!scope.Allows(requestedFacility))
            {
                return FacilityAccess.Denied();
            }
            facilities = [requestedFacility];
        }
        else if (!scope.AllFacilities)
        {
            facilities = scope.FacilityIds;
        }

        var term = EndpointHelpers.TrimOrNull(q)?.TrimStart('#').Trim();
        var compact = term is null ? null : string.Concat(term.Where(c => c is not ('-' or ' ')));

        await using var command = dataSource.CreateCommand($"""
            with filtered as (
                select so.id, coalesce(so.actual_delivery_date, so.target_delivery_date) as day, so.created_at
                from public.sales_orders so
                join public.customers c on c.id = so.customer_id and c.organization_id = so.organization_id
                {OrderChannels.ImportJoin}
                where so.organization_id = @org_id
                  and so.status::text = any(@statuses)
                  and so.subscription_delivery_purchase_id is null
                  and (so.internal_notes is null or so.internal_notes not like 'spreadsheet:%')
                  and (@facility_ids::uuid[] is null or so.facility_id = any(@facility_ids))
                  and (@customer_id::uuid is null or so.customer_id = @customer_id)
                  and (@from::date is null or coalesce(so.actual_delivery_date, so.target_delivery_date) >= @from)
                  and (@to::date is null or coalesce(so.actual_delivery_date, so.target_delivery_date) <= @to)
                  and (@channel::text is null or {OrderChannels.ChannelSql} = @channel)
                  and (@pattern::text is null
                       or so.order_number ilike @pattern
                       or (@compact_pattern::text is not null and replace(so.order_number, '-', '') ilike @compact_pattern)
                       or c.name ilike @pattern
                       or c.company_name ilike @pattern
                       or imp.external_order_name ilike @pattern)
            ),
            page as (
                select id, day, created_at from filtered
                order by day desc, created_at desc, id desc
                offset @offset limit @limit
            )
            select (select count(*) from filtered)::int,
                   coalesce((select array_agg(id order by day desc, created_at desc, id desc) from page), array[]::uuid[])
            """);
        command.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
        command.Parameters.AddWithValue("statuses", string.IsNullOrWhiteSpace(status) ? HistoryStatuses : new[] { status.Trim() });
        command.Parameters.AddTyped("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, facilities);
        command.Parameters.AddTyped("customer_id", NpgsqlDbType.Uuid, customerId);
        command.Parameters.AddTyped("from", NpgsqlDbType.Date, fromDate);
        command.Parameters.AddTyped("to", NpgsqlDbType.Date, toDate);
        command.Parameters.AddTyped("channel", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(channel));
        command.Parameters.AddTyped("pattern", NpgsqlDbType.Text, EndpointHelpers.ContainsPattern(term));
        command.Parameters.AddTyped(
            "compact_pattern", NpgsqlDbType.Text, compact is { Length: >= 2 } ? EndpointHelpers.ContainsPattern(compact) : null);
        command.Parameters.AddWithValue("offset", offset ?? 0);
        command.Parameters.AddWithValue("limit", limit ?? DefaultHistoryLimit);

        int total;
        Guid[] ids;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            total = reader.GetInt32(0);
            ids = reader.GetFieldValue<Guid[]>(1);
        }

        var orders = await db.SalesOrders
            .AsNoTracking()
            .Where(o => ids.Contains(o.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var position = ids.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
        orders.Sort((a, b) => position[a.Id].CompareTo(position[b.Id]));

        var items = await SummariesAsync(db, orders, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new OrderHistoryResponse(items, total));
    }

    /// <summary>List rows for <paramref name="orders"/>, in the same order, with customer names, line counts and channels.</summary>
    private static async Task<List<OrderSummaryResponse>> SummariesAsync(
        MicroFarmDbContext db, List<SalesOrderRecord> orders, CancellationToken cancellationToken)
    {
        var customerIds = orders.Select(o => o.CustomerId).Distinct().ToList();
        var customerNames = await db.Customers
            .AsNoTracking()
            .Where(c => customerIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken)
            .ConfigureAwait(false);

        var orderIds = orders.Select(o => o.Id).ToList();
        var lineTotals = await db.SalesOrderLines
            .AsNoTracking()
            .Where(l => orderIds.Contains(l.SalesOrderId))
            .GroupBy(l => l.SalesOrderId)
            .Select(g => new
            {
                OrderId = g.Key,
                Count = g.Count(l => l.LineKind == SalesOrderLineKinds.Product),
                SetAside = g.Count(l => l.LineKind == SalesOrderLineKinds.Product && l.QuantityAllocated >= l.QuantityOrdered),
                DeliveryFee = g.Where(l => l.LineKind == SalesOrderLineKinds.DeliveryFee).Sum(l => l.LineTotal ?? 0m),
            })
            .ToDictionaryAsync(x => x.OrderId, cancellationToken)
            .ConfigureAwait(false);

        var channels = await OrderChannels.LoadAsync(db, orderIds, cancellationToken).ConfigureAwait(false);

        return orders.Select(order => OrderSummaryResponse.From(
                order,
                customerNames.GetValueOrDefault(order.CustomerId, "Unknown Customer"),
                lineTotals.GetValueOrDefault(order.Id)?.Count ?? 0,
                lineTotals.GetValueOrDefault(order.Id)?.DeliveryFee ?? 0m,
                lineTotals.GetValueOrDefault(order.Id)?.SetAside ?? 0) with
            {
                Channel = channels.GetValueOrDefault(order.Id)?.Channel ?? OrderChannels.Farm,
                ExternalOrderName = channels.GetValueOrDefault(order.Id)?.ExternalOrderName,
            }).ToList();
    }
}

/// <summary>One page of order history and how many orders match in all.</summary>
public sealed record OrderHistoryResponse(IReadOnlyList<OrderSummaryResponse> Items, int Total);

/// <summary>Where an order came from: taken by the farm, placed in the buyer app, or imported from a storefront.</summary>
internal static class OrderChannels
{
    public const string Farm = "farm";
    public const string Tatsoi = "tatsoi";
    public const string Shiso = "shiso";
    public const string App = "app";
    public const string Shopify = "shopify";
    public const string WooCommerce = "woocommerce";

    public static readonly string[] All = [Farm, Tatsoi, Shiso, App, Shopify, WooCommerce];

    /// <summary>Joins the storefront import, if any, as <c>imp</c> for an order aliased <c>so</c>.</summary>
    public const string ImportJoin = """
        left join lateral (
            select i.external_order_name, ic.provider
            from public.integration_order_imports i
            join public.integration_connections ic on ic.id = i.connection_id and ic.organization_id = i.organization_id
            where i.sales_order_id = so.id and i.organization_id = so.organization_id
            order by i.received_at
            limit 1
        ) imp on true
        """;

    /// <summary>
    /// The channel of an order aliased <c>so</c> with <see cref="ImportJoin"/> joined. App scope wins
    /// before the number guess: Shiso stays Shiso, and a branded checkout is the Farm app. Orders
    /// without a scope, a buyer-app row, or a storefront link fall back to what their number says.
    /// No braces: EF reads them as format placeholders in raw SQL.
    /// </summary>
    public const string ChannelSql = """
        (case when so.app_scope = 'shiso' then 'shiso'
              when so.app_scope = 'branded' then 'app'
              when so.subscription_delivery_source = 'branded' then 'app'
              when exists (select 1 from public.buyer_orders bo
                            where bo.sales_order_id = so.id and bo.organization_id = so.organization_id) then 'tatsoi'
              when imp.provider in ('shopify', 'woocommerce') then imp.provider
              when so.order_number ~ '^(ts-|t[0-9][0-9][0-9][0-9]-[a-z0-9][a-z0-9][a-z0-9]$)' then 'tatsoi'
              when so.order_number ~ '^(h[0-9][0-9][0-9][0-9][0-9][0-9]-[a-z0-9][a-z0-9][a-z0-9]$)' then 'shiso'
              when so.order_number ~ '^(shopify-|shpf-|s[0-9][0-9][0-9][0-9]-[a-z0-9][a-z0-9][a-z0-9]$)' then 'shopify'
              when so.order_number ~ '^(woo-|w[0-9][0-9][0-9][0-9]-[a-z0-9][a-z0-9][a-z0-9]$)' then 'woocommerce'
              else 'farm' end)
        """;

    public static async Task<Dictionary<Guid, OrderChannelRow>> LoadAsync(
        MicroFarmDbContext db, IReadOnlyCollection<Guid> orderIds, CancellationToken cancellationToken)
    {
        if (orderIds.Count == 0)
        {
            return [];
        }

        var rows = await db.Database
            .SqlQueryRaw<OrderChannelRow>(
                $"""
                {CallerClaimInterceptor.ReadOnlyTag}
                select so.id as "OrderId", {ChannelSql} as "Channel", imp.external_order_name as "ExternalOrderName"
                from public.sales_orders so
                {ImportJoin}
                where so.id = any(@order_ids)
                """,
                new NpgsqlParameter("order_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = orderIds.ToArray() })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.ToDictionary(r => r.OrderId);
    }
}

internal sealed class OrderChannelRow
{
    public Guid OrderId { get; set; }
    public string Channel { get; set; } = OrderChannels.Farm;
    public string? ExternalOrderName { get; set; }
}
