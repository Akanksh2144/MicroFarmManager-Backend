using System.Security.Cryptography;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;
using static MicroFarmManager.Api.Integrations.ShopifyConnections;
using ConnectionRow = MicroFarmManager.Api.Integrations.ShopifyConnection;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>One stock count for a brand and its Shopify store: what would change, turning it on and off, and what needs a person.</summary>
public static partial class ShopifyEndpoints
{
    private const int MaxKeepBack = 1000;
    private const int MaxNeeds = 50;

    private static readonly string[] StockPermissions = ["read_inventory", "write_inventory", "read_orders"];

    public sealed record KeepBackRequest(int? Units);

    /// <param name="Here">Left to sell here now. Null when it isn't counted here yet.</param>
    /// <param name="Shopify">What Shopify says.</param>
    /// <param name="WillBe">What will be left here. Orders that are still waiting for a link are in it, because their items come off once they're in.</param>
    public sealed record StockToShare(Guid ProductId, string Product, string? Label, string? PhotoUrl, int? Here, int Shopify, int WillBe);

    /// <param name="Why">not_counted (Shopify doesn't count it) or not_here (it isn't kept at the picked location).</param>
    public sealed record StockLeftOut(string VariantId, string ShopProductId, string Product, string? Label, string Why);

    /// <param name="Ready">False while older orders are still coming in. Ask again.</param>
    /// <param name="NotLinked">How many items in the store can't share a count, because nobody said what they are here.</param>
    public sealed record StockReview(bool Ready, IReadOnlyList<StockToShare> Sizes, IReadOnlyList<StockLeftOut> LeftOut, int NotLinked);

    /// <param name="Kind">short (orders wait for more than there is), sells_at_zero, not_counted or not_here.</param>
    /// <param name="Units">For short: how many are missing.</param>
    /// <param name="OrderId">For short: the newest order that waits.</param>
    public sealed record StockNeed(
        string Kind, string VariantId, string ShopProductId, Guid ProductId, string Product, string? Label, int Units, Guid? OrderId, string? OrderNumber);

    /// <param name="Error">One of <see cref="ShopifyErrors"/> while it isn't working.</param>
    /// <param name="Sizes">How many sizes share their count.</param>
    /// <param name="MoreNeeds">How many need a look beyond those in <paramref name="Needs"/>.</param>
    public sealed record SharedStock(
        bool IsShared,
        DateTimeOffset? SharedAt,
        DateTimeOffset? PausedAt,
        int KeepBack,
        DateTimeOffset? CheckedAt,
        DateTimeOffset? FailingSince,
        string? Error,
        int Sizes,
        IReadOnlyList<StockNeed> Needs,
        int MoreNeeds);

    private static void MapStockRoutes(RouteGroupBuilder group)
    {
        group.MapPost("/stock/review", ReviewStockAsync).RequirePermission("apps:manage");
        group.MapPost("/stock/on", ShareStockAsync).RequirePermission("apps:manage");

        // Shopify hears its last changes first. Anyway is for when it doesn't answer.
        group.MapPost("/stock/off", (StockCall call, CancellationToken cancellationToken, bool anyway = false) =>
            call.TryAsync(async connection =>
                await call.Stock.StopSharingAsync(connection, anyway, cancellationToken) ? null : ShopifyNotTold(), cancellationToken))
            .RequirePermission("apps:manage");

        group.MapPost("/stock/pause", (StockCall call, CancellationToken cancellationToken) =>
            call.RunAsync(connection => call.SetAsync(connection, "stock_paused_at = coalesce(stock_paused_at, now())", null, cancellationToken), cancellationToken))
            .RequirePermission("apps:manage");

        // Both sides may have moved meanwhile, so they're compared at once.
        group.MapPost("/stock/resume", (StockCall call, CancellationToken cancellationToken) =>
            call.RunAsync(connection => call.SetAsync(connection, "stock_paused_at = null", null, cancellationToken), cancellationToken))
            .RequirePermission("apps:manage");

        group.MapPut("/stock/keep-back", async (
            [FromBody] KeepBackRequest request,
            StockCall call,
            CancellationToken cancellationToken) =>
            request.Units is not (>= 0 and <= MaxKeepBack)
                ? EndpointHelpers.Invalid("units", $"Type a number from 0 to {MaxKeepBack:N0}.")
                : await call.RunAsync(
                    connection => call.SetAsync(connection, "stock_keep_back = @units", request.Units, cancellationToken), cancellationToken))
            .RequirePermission("apps:manage");

        group.MapPost("/stock/check", (StockCall call, CancellationToken cancellationToken) =>
            call.RunAsync(connection => call.CheckAsync(connection, cancellationToken), cancellationToken)).RequirePermission("crops:manage");

        group.MapPost("/stock/items/{variantId}/sell-at-zero", async (
            string variantId,
            StockCall call,
            CancellationToken cancellationToken) =>
            await call.RunAsync(async connection =>
            {
                await using var cmd = call.DataSource.CreateCommand("""
                    update public.integration_shop_items set sells_at_zero_ok = true
                    where connection_id = @id and variant_id = @variant_id and sells_at_zero
                    """);
                cmd.Parameters.AddWithValue("id", connection.Id);
                cmd.Parameters.AddWithValue("variant_id", variantId);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }, cancellationToken)).RequirePermission("crops:manage");
    }

    /// <summary>What the calls about a store that already shares its stock have in common. They all answer with the store's page.</summary>
    private sealed class StockCall(
        ITenantContext tenant, NpgsqlDataSource dataSource, SecretBox secrets, ShopifyOAuth oauth, ShopifyStock stock)
    {
        public NpgsqlDataSource DataSource => dataSource;

        public ShopifyStock Stock => stock;

        public static ValueTask<StockCall> BindAsync(HttpContext http)
        {
            var services = http.RequestServices;
            return ValueTask.FromResult(new StockCall(
                services.GetRequiredService<ITenantContext>(),
                services.GetRequiredService<NpgsqlDataSource>(),
                services.GetRequiredService<SecretBox>(),
                services.GetRequiredService<ShopifyOAuth>(),
                services.GetRequiredService<ShopifyStock>()));
        }

        public Task<IResult> RunAsync(Func<ConnectionRow, Task> change, CancellationToken cancellationToken) =>
            TryAsync(async connection =>
            {
                await change(connection);
                return null;
            }, cancellationToken);

        /// <param name="change">Returns why it couldn't, or null.</param>
        public async Task<IResult> TryAsync(Func<ConnectionRow, Task<IResult?>> change, CancellationToken cancellationToken)
        {
            if (!secrets.IsConfigured)
            {
                return NotConfigured();
            }

            if (await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken) is not { } connection)
            {
                return NotConnected();
            }

            if (connection.StockSharedAt is null)
            {
                return NotShared();
            }

            if (await change(connection) is { } problem)
            {
                return problem;
            }

            var saved = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, secrets, oauth, saved, cancellationToken));
        }

        public async Task SetAsync(ConnectionRow connection, string what, int? units, CancellationToken cancellationToken)
        {
            await using (var cmd = dataSource.CreateCommand(
                $"update public.integration_connections set {what}, stock_look_at = now() where id = @id and stock_shared_at is not null"))
            {
                cmd.Parameters.AddWithValue("id", connection.Id);
                cmd.Parameters.AddTyped("units", NpgsqlDbType.Integer, units);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await stock.LookSoonAsync(connection.Id, cancellationToken);
        }

        /// <summary>The same look the job does every few minutes, now.</summary>
        public async Task CheckAsync(ConnectionRow connection, CancellationToken cancellationToken)
        {
            await using var claim = dataSource.CreateCommand("""
                update public.integration_connections set stock_look_at = now() + interval '2 minutes'
                where id = @id and stock_shared_at is not null and stock_paused_at is null
                returning stock_look_at
                """);
            claim.Parameters.AddWithValue("id", connection.Id);
            if (await claim.ExecuteScalarAsync(cancellationToken) is DateTime until)
            {
                await stock.KeepInStepAsync(connection.Id, new DateTimeOffset(until), [], cancellationToken);
            }
        }
    }

    // Turning it on -------------------------------------------------------------------------

    /// <summary>What every linked size has on both sides, and what it will have here. Nothing changes.</summary>
    private static async Task<IResult> ReviewStockAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        [FromServices] IShopifyClient shopify,
        [FromServices] ShopifyStock stock,
        [FromServices] IConfiguration configuration,
        CancellationToken cancellationToken) =>
        await BeforeSharingAsync(tenant, permissions, dataSource, secrets, shopify, stock, configuration, async (connection, token) =>
        {
            var reading = await stock.ReadAsync(connection, token, cancellationToken);
            return Results.Ok(await ReviewAsync(dataSource, connection, reading, cancellationToken));
        }, Results.Ok(new StockReview(false, [], [], 0)), cancellationToken);

    private static async Task<IResult> ShareStockAsync(
        HttpContext http,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        [FromServices] ShopifyOAuth oauth,
        [FromServices] IShopifyClient shopify,
        [FromServices] ShopifyStock stock,
        [FromServices] ShopifyAlerts alerts,
        [FromServices] IConfiguration configuration,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken) =>
        await BeforeSharingAsync(tenant, permissions, dataSource, secrets, shopify, stock, configuration, async (connection, token) =>
        {
            // Its counts first and then the orders behind them, or one that comes in between would be taken off twice.
            var reading = await stock.ReadAsync(connection, token, cancellationToken);
            if (!reading.Counts.Values.Any(count => count.Count is not null))
            {
                return NothingToShare();
            }

            if (!(await stock.BringInOrdersAsync(connection, token, StorefrontProviders.SyncBudget(configuration), cancellationToken)).IsComplete)
            {
                return OrdersComingIn();
            }

            await stock.ShareAsync(connection, reading, cancellationToken);
            try
            {
                await alerts.ListenToStockAsync(connection, token, StorefrontImportEndpoints.PublicBaseUrl(http, configuration), cancellationToken);
            }
            catch (ShopifyApiException exception)
            {
                // Both counts are compared every few minutes anyway, and that asks for the alerts again.
                loggerFactory.CreateLogger(typeof(ShopifyEndpoints)).LogWarning(
                    exception, "Couldn't ask Shopify for stock alerts for connection {ConnectionId}.", connection.Id);
            }

            var saved = await LoadByOrganizationAsync(dataSource, connection.OrganizationId, cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, secrets, oauth, saved, cancellationToken));
        }, OrdersComingIn(), cancellationToken);

    /// <summary>Checks that this brand and this store can share a count, and brings in the store's orders.</summary>
    /// <param name="notYet">The answer while there are more orders than one request can bring in.</param>
    private static async Task<IResult> BeforeSharingAsync(
        ITenantContext tenant,
        IPermissionChecker permissions,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        IShopifyClient shopify,
        ShopifyStock stock,
        IConfiguration configuration,
        Func<ConnectionRow, string, Task<IResult>> then,
        IResult notYet,
        CancellationToken cancellationToken)
    {
        if (!secrets.IsConfigured)
        {
            return NotConfigured();
        }

        if (await permissions.IsModuleEnabledAsync(Modules.Farm, cancellationToken))
        {
            return Results.Problem(
                "This brand grows what it sells, so its stock is in Inventory.",
                statusCode: StatusCodes.Status403Forbidden,
                title: "Use Inventory",
                extensions: new Dictionary<string, object?> { ["code"] = "farm_stock" });
        }

        if (await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken) is not { } connection)
        {
            return NotConnected();
        }

        if (connection.StockSharedAt is not null)
        {
            return Results.Problem(
                "This store already shares its count.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Already on",
                extensions: new Dictionary<string, object?> { ["code"] = "already_shared" });
        }

        if (connection.LocationId is null)
        {
            return Results.Problem(
                "Connect your store again and pick the location you sell from.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Pick a location first",
                extensions: new Dictionary<string, object?> { ["code"] = "no_location" });
        }

        try
        {
            var token = await stock.TokenAsync(connection, cancellationToken);
            var missing = ShopifyPermissions.Missing(await shopify.ListPermissionsAsync(connection.ShopDomain, token, cancellationToken))
                .Intersect(StockPermissions).ToList();
            if (missing.Count > 0)
            {
                return MissingPermissions(missing);
            }

            return (await stock.BringInOrdersAsync(connection, token, StorefrontProviders.SyncBudget(configuration), cancellationToken)).IsComplete
                ? await then((await LoadByOrganizationAsync(dataSource, connection.OrganizationId, cancellationToken)) ?? connection, token)
                : notYet;
        }
        catch (Exception exception) when (exception is ShopifyApiException or CryptographicException)
        {
            return Results.Problem(
                exception is ShopifyApiException ? exception.Message : "Connect your store again.",
                statusCode: StatusCodes.Status502BadGateway,
                title: "Couldn't read Shopify's stock",
                extensions: new Dictionary<string, object?> { ["code"] = ShopifyErrors.Of(exception) });
        }
    }

    private static async Task<StockReview> ReviewAsync(
        NpgsqlDataSource dataSource, ConnectionRow connection, ShopStockReading reading, CancellationToken cancellationToken)
    {
        var sizes = new List<StockToShare>();
        var leftOut = new List<StockLeftOut>();
        var rows = reading.Rows.ToDictionary(row => row.VariantId);
        await using (var cmd = dataSource.CreateCommand("""
            select i.variant_id, i.shop_product_id, p.id, g.name, nullif(concat_ws(', ', p.option1, p.option2, p.option3), ''), img.public_url
            from public.integration_shop_items i
            join public.products p on p.id = i.product_id
            join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id
            left join lateral (
                select m.public_url from public.product_group_images m
                where m.group_id = g.id and m.organization_id = g.organization_id
                order by private.size_photo_rank(m.option_position, m.option_values, p.option1, p.option2, p.option3), m.sort_order
                limit 1
            ) img on true
            where i.connection_id = @id and i.gone_at is null
            order by lower(g.name), g.id, p.size_order, p.id
            """))
        {
            cmd.Parameters.AddWithValue("id", connection.Id);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var variantId = reader.GetString(0);
                if (!rows.TryGetValue(variantId, out var row) || !reading.Counts.TryGetValue(variantId, out var shopify) || shopify.IsGone)
                {
                    continue;
                }

                if (shopify.Count is { } count)
                {
                    sizes.Add(new(
                        reader.GetGuid(2), reader.GetString(3), TextOrNull(reader, 4), TextOrNull(reader, 5), row.Here, count, count + row.Waiting));
                }
                else
                {
                    leftOut.Add(new(variantId, reader.GetString(1), reader.GetString(3), TextOrNull(reader, 4), shopify.Problem!));
                }
            }
        }

        return new(true, sizes, leftOut, (await CountItemsAsync(dataSource, connection, cancellationToken)).NotLinked);
    }

    // What the page shows -------------------------------------------------------------------

    private static async Task<SharedStock> SharedStockAsync(NpgsqlDataSource dataSource, ConnectionRow connection, CancellationToken cancellationToken)
    {
        var needs = new List<StockNeed>();
        var (sizes, total) = (0, 0);
        if (connection.StockSharedAt is not null)
        {
            await using var cmd = dataSource.CreateCommand("""
                with items as materialized (
                    select i.variant_id, i.shop_product_id, i.product_id, i.stock_told is not null and i.stock_problem is null as is_shared, i.stock_problem, i.sells_at_zero and not i.sells_at_zero_ok as at_zero,
                           g.name as product, nullif(concat_ws(', ', p.option1, p.option2, p.option3), '') as label
                    from public.integration_shop_items i
                    join public.products p on p.id = i.product_id and p.is_active
                    join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id and g.removed_at is null
                    where i.connection_id = @id and i.gone_at is null
                ),
                needs as (
                    select 1 as place, 'short' as kind, i.*, n.short as units, o.id as order_id, o.order_number
                    from items i
                    join private.stock_numbers(@org_id, array(select product_id from items)) n on n.product_id = i.product_id
                    left join lateral (
                        select so.id, so.order_number
                        from public.sales_order_lines l
                        join public.sales_orders so on so.id = l.sales_order_id and so.organization_id = l.organization_id
                        where l.organization_id = @org_id and l.product_id = i.product_id and l.quantity_allocated < l.quantity_ordered
                          and so.status in ('draft', 'confirmed', 'in_preparation', 'packed') and private.order_keeps_stock(so.id, so.status, so.pay_by)
                        order by so.created_at desc, so.id desc
                        limit 1
                    ) o on true
                    where i.is_shared and n.short > 0
                    union all
                    select 2, i.stock_problem, i.*, 0, null, null from items i where i.stock_problem is not null
                    union all
                    select 3, 'sells_at_zero', i.*, 0, null, null from items i where i.is_shared and i.at_zero
                )
                select (select count(*) from items where is_shared)::int, (select count(*) from needs)::int,
                       r.kind, r.variant_id, r.shop_product_id, r.product_id, r.product, r.label, r.units, r.order_id, r.order_number
                from (select 1) one
                left join (select * from needs order by place, lower(product), product_id limit @most) r on true
                order by r.place, lower(r.product), r.product_id
                """);
            cmd.Parameters.AddWithValue("id", connection.Id);
            cmd.Parameters.AddWithValue("org_id", connection.OrganizationId);
            cmd.Parameters.AddWithValue("most", MaxNeeds);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                (sizes, total) = (reader.GetInt32(0), reader.GetInt32(1));
                if (!reader.IsDBNull(2))
                {
                    needs.Add(new(
                        reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetGuid(5), reader.GetString(6), TextOrNull(reader, 7),
                        reader.GetInt32(8), reader.IsDBNull(9) ? null : reader.GetGuid(9), TextOrNull(reader, 10)));
                }
            }
        }

        return new(
            connection.StockSharedAt is not null, connection.StockSharedAt, connection.StockPausedAt, connection.StockKeepBack,
            connection.StockLookedAt, connection.StockFailingSince, connection.StockError, sizes, needs, total - needs.Count);
    }

    /// <summary>What was kept back for the counter would be gone from Shopify for good, so a person decides.</summary>
    private static IResult ShopifyNotTold() => Results.Problem(
        "Shopify isn't answering, so it can't get your last stock changes. Try again in a minute.",
        statusCode: StatusCodes.Status409Conflict,
        title: "Couldn't tell Shopify",
        extensions: new Dictionary<string, object?> { ["code"] = "not_told" });

    private static IResult NotShared() => Results.Problem(
        "This store doesn't share its count.",
        statusCode: StatusCodes.Status409Conflict,
        title: "One count is off",
        extensions: new Dictionary<string, object?> { ["code"] = "not_shared" });

    private static IResult NothingToShare() => Results.Problem(
        "Link a product that Shopify counts first.",
        statusCode: StatusCodes.Status409Conflict,
        title: "Nothing to share yet",
        extensions: new Dictionary<string, object?> { ["code"] = "nothing_to_share" });

    private static IResult OrdersComingIn() => Results.Problem(
        "Older orders are still coming in from Shopify. Try again.",
        statusCode: StatusCodes.Status409Conflict,
        title: "Not ready yet",
        extensions: new Dictionary<string, object?> { ["code"] = "orders_coming_in" });
}
