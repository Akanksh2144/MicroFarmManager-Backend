using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;
using static MicroFarmManager.Api.Integrations.ShopifyConnections;
using ConnectionRow = MicroFarmManager.Api.Integrations.ShopifyConnection;
using TokenSource = MicroFarmManager.Api.Integrations.ShopifyTokenSource;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The store behind a connection: what it lets us do, where it keeps stock, and which size here each of its items is.
/// A new link shares its count at the next look, when sharing is on.
/// </summary>
public static partial class ShopifyEndpoints
{
    private const int MaxLinks = 200;
    private const int MaxWaitingOrders = 200;
    private const int DefaultItemPage = 25;
    private const int MaxItemPage = 100;

    /// <summary>How long one request reads for. The panel asks again for the rest.</summary>
    private static readonly TimeSpan ReadingBudget = TimeSpan.FromSeconds(8);

    private static readonly string[] Shows = ["all", "not_linked", "linked", "skipped", "only_here"];

    public sealed record CheckRequest(string? ShopDomain, string? ClientId, string? ApiSecret);

    /// <param name="Run">The reading this continues. Null starts a new one.</param>
    public sealed record RefreshRequest(Guid? Run, string? Cursor);

    public sealed record LinkInput(string? VariantId, Guid ProductId);

    /// <param name="Move">Take a size from the item it's linked to now. Without it, that's refused and says which item that is.</param>
    public sealed record LinkRequest(IReadOnlyList<LinkInput>? Links, bool Move = false);

    public sealed record ItemsRequest(IReadOnlyList<string>? VariantIds);

    /// <param name="OnlyHere">Sizes on sale here that aren't in the store.</param>
    public sealed record ItemCounts(int Linked, int NotLinked, int Skipped, int OnlyHere);

    /// <param name="Label">Its options, such as "500 g". Null when the product has no sizes.</param>
    public sealed record SizeHere(Guid Id, Guid GroupId, string Product, string? Label, string Sku, string? PhotoUrl);

    /// <param name="LinkedTo">The item it already is in the store, such as "Forest honey, 500 g".</param>
    public sealed record SizeToPick(Guid Id, string Product, string? Label, string Sku, string? Barcode, string? PhotoUrl, string? LinkedTo);

    /// <param name="State">linked, not_linked or skipped.</param>
    /// <param name="Why">Why it isn't linked: removed_here, same_sku, taken, unlinked or none.</param>
    /// <param name="Maybe">What it probably is, for a person to agree to.</param>
    /// <param name="Waiting">How many orders can't come in until it's linked.</param>
    public sealed record ShopItemRow(
        string VariantId,
        string ShopProductId,
        string Title,
        string? Size,
        string? Sku,
        string? Barcode,
        string? PhotoUrl,
        bool IsDraft,
        string State,
        string? LinkedBy,
        string? Why,
        SizeHere? Here,
        SizeHere? Maybe,
        int Waiting);

    /// <summary>Something customers ordered that the store no longer sells, so it can only be picked here.</summary>
    public sealed record OrderedItem(string Key, string Title, string? Sku, int Waiting);

    public sealed record ItemListResponse(
        IReadOnlyList<ShopItemRow> Items,
        IReadOnlyList<SizeHere> OnlyHere,
        int Total,
        int Page,
        int PageSize,
        ItemCounts Counts,
        IReadOnlyList<OrderedItem> Ordered,
        DateTimeOffset? ReadAt);

    /// <param name="Linked">How many were linked by themselves.</param>
    public sealed record RefreshResponse(Guid Run, string? Cursor, bool Done, int Read, int Linked, StorefrontImportEndpoints.RetryResult? Orders);

    /// <param name="Changed">How many items changed.</param>
    /// <param name="Orders">What happened to the orders that were waiting for them.</param>
    public sealed record LinkResponse(int Changed, StorefrontImportEndpoints.RetryResult? Orders);

    private sealed record StoreCheck(
        IReadOnlyList<string> Granted, IReadOnlyList<string> Missing, IReadOnlyList<ShopifyLocation> Locations, string CustomerDetails);

    private sealed record WaitingItem(string? VariantId, string Key, string Title, string? Sku, int Orders);

    private static void MapStoreRoutes(RouteGroupBuilder group)
    {
        // Tries the codes and looks at the store. Nothing is saved until a location is picked.
        group.MapPost("/check", async (
            [FromBody] CheckRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IShopifyClient shopify,
            CancellationToken cancellationToken) =>
        {
            if (!secrets.IsConfigured)
            {
                return NotConfigured();
            }

            if (NormalizeShopDomain(request.ShopDomain) is not { } domain)
            {
                return EndpointHelpers.Invalid("shopDomain", "Enter your store's .myshopify.com address, for example green-leaf.myshopify.com.");
            }

            if (EndpointHelpers.TrimOrNull(request.ClientId) is not { Length: <= 100 } clientId)
            {
                return EndpointHelpers.Invalid("clientId", "Paste the Client ID from your Shopify app.");
            }

            if (EndpointHelpers.TrimOrNull(request.ApiSecret) is not { Length: <= 255 } secret)
            {
                return EndpointHelpers.Invalid("apiSecret", "Paste the Client secret from your Shopify app.");
            }

            if (await IsConnectedElsewhereAsync(dataSource, tenant.FarmId.Value, domain, cancellationToken))
            {
                return ConnectedElsewhere();
            }

            try
            {
                var token = (await shopify.RequestAccessTokenAsync(domain, clientId, secret, cancellationToken)).Token;
                var shop = await shopify.GetShopAsync(domain, token, cancellationToken);
                var store = await CheckStoreAsync(shopify, domain, token, cancellationToken);
                return Results.Ok(new
                {
                    shopDomain = domain,
                    shopName = shop.Name,
                    missingPermissions = store.Missing,
                    store.CustomerDetails,
                    store.Locations,
                });
            }
            catch (ShopifyApiException exception)
            {
                return Rejected(exception);
            }
        }).RequirePermission("apps:manage");

        group.MapGet("/locations", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IShopifyClient shopify,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] ShopifyOAuth oauth,
            CancellationToken cancellationToken) =>
        {
            if (!secrets.IsConfigured)
            {
                return NotConfigured();
            }

            if (await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken) is not { } connection)
            {
                return NotConnected();
            }

            try
            {
                var token = await AccessTokenAsync(new TokenSource(shopify, secrets, tokens, oauth, dataSource), connection, cancellationToken);
                return Results.Ok(await shopify.ListLocationsAsync(connection.ShopDomain, token, cancellationToken));
            }
            catch (ShopifyApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Couldn't read your Shopify locations");
            }
        }).RequirePermission("apps:manage");

        group.MapPost("/items/refresh", RefreshItemsAsync).RequirePermission("crops:manage");
        group.MapGet("/items", ListItemsAsync).RequirePermission("crops:manage");
        group.MapGet("/items/sizes", ListSizesAsync).RequirePermission("crops:manage");
        group.MapPost("/items/link", LinkItemsAsync).RequirePermission("crops:manage");
        group.MapPost("/items/unlink", (
            ClaimsPrincipal user, [FromBody] ItemsRequest request, [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
            DecideAsync(dataSource, tenant, user, request, """
                set product_id = null, linked_by = null, linked_by_user_id = null, linked_at = null, decided = true
                where product_id is not null
                """, cancellationToken)).RequirePermission("crops:manage");
        group.MapPost("/items/skip", (
            ClaimsPrincipal user, [FromBody] ItemsRequest request, [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
            DecideAsync(dataSource, tenant, user, request, """
                set product_id = null, linked_by = null, linked_by_user_id = null, linked_at = null, decided = true, skipped_at = now()
                where skipped_at is null
                """, cancellationToken)).RequirePermission("crops:manage");
        group.MapPost("/items/unskip", (
            ClaimsPrincipal user, [FromBody] ItemsRequest request, [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
            DecideAsync(dataSource, tenant, user, request, """
                set skipped_at = null, decided = false
                where skipped_at is not null
                """, cancellationToken)).RequirePermission("crops:manage");
    }

    // The store itself ----------------------------------------------------------------------

    private static async Task<StoreCheck> CheckStoreAsync(IShopifyClient shopify, string domain, string token, CancellationToken cancellationToken)
    {
        var granted = await shopify.ListPermissionsAsync(domain, token, cancellationToken);
        var missing = ShopifyPermissions.Missing(granted);
        var locations = missing.Contains("read_locations") ? [] : await shopify.ListLocationsAsync(domain, token, cancellationToken);
        var customers = missing.Contains("read_orders")
            ? ShopifyCustomerDetails.NotSure
            : await shopify.CheckCustomerDetailsAsync(domain, token, cancellationToken);
        return new(granted, missing, locations, customers);
    }

    private static IResult Rejected(ShopifyApiException exception) => Results.Problem(
        exception.Message,
        statusCode: StatusCodes.Status400BadRequest,
        title: "Shopify rejected the connection",
        extensions: exception.Reason is null ? null : new Dictionary<string, object?> { ["code"] = exception.Reason });

    private static IResult MissingPermissions(IReadOnlyList<string> missing) => Results.Problem(
        "Your Shopify app is missing some permissions. Add them in Shopify, then approve them in your store.",
        statusCode: StatusCodes.Status400BadRequest,
        title: "Permissions missing",
        extensions: new Dictionary<string, object?> { ["code"] = "permissions", ["missing"] = missing });

    private static IResult NoSuchLocation() =>
        EndpointHelpers.Invalid("locationId", "That location isn't in your Shopify store any more. Pick another one.");

    private static IResult ConnectedElsewhere() => Results.Problem(
        "This Shopify store is already connected to another brand.",
        statusCode: StatusCodes.Status409Conflict,
        title: "Store already connected");

    private static async Task<bool> IsConnectedElsewhereAsync(NpgsqlDataSource dataSource, Guid orgId, string domain, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand("""
            select exists (select 1 from public.integration_connections
                           where provider = 'shopify' and shop_domain = @domain and disconnected_at is null and organization_id <> @org_id)
            """);
        cmd.Parameters.AddTyped("domain", NpgsqlDbType.Text, domain).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    // Reading what it sells -----------------------------------------------------------------

    /// <summary>
    /// Reads the store's items a few pages at a time. A big store takes several requests, each continuing the last.
    /// When it gets to the end, what can't be anything else is linked, and orders waiting for it come in.
    /// </summary>
    private static async Task<IResult> RefreshItemsAsync(
        [FromBody] RefreshRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        [FromServices] IShopifyClient shopify,
        [FromServices] ShopifyAccessTokens tokens,
        [FromServices] ShopifyOAuth oauth,
        [FromServices] StorefrontOrderImporter importer,
        [FromServices] ShopifyOrders shopOrders,
        [FromServices] ShopifyStock stock,
        [FromServices] TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!secrets.IsConfigured)
        {
            return NotConfigured();
        }

        if (request.Cursor?.Length > MaxCursorLength || (request.Run is null) != (EndpointHelpers.TrimOrNull(request.Cursor) is null))
        {
            return EndpointHelpers.Invalid("cursor", "Start checking again.");
        }

        if (await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken) is not { } connection)
        {
            return NotConnected();
        }

        var started = time.GetTimestamp();
        var run = request.Run ?? Guid.NewGuid();
        var cursor = EndpointHelpers.TrimOrNull(request.Cursor);
        var read = 0;
        try
        {
            var token = await AccessTokenAsync(new TokenSource(shopify, secrets, tokens, oauth, dataSource), connection, cancellationToken);
            if (request.Run is null)
            {
                await StartReadingAsync(dataSource, connection, run, await CheckStoreAsync(shopify, connection.ShopDomain, token, cancellationToken), cancellationToken);
            }

            do
            {
                var page = await shopify.ListShopItemsAsync(connection.ShopDomain, token, cursor, cancellationToken);
                if (!await ShopItemLinks.SavePageAsync(dataSource, connection.Id, run, page.Items, cancellationToken))
                {
                    return AnotherReading();
                }

                read += page.Items.Count;
                cursor = page.NextCursor;
            }
            while (cursor is not null && time.GetElapsedTime(started) < ReadingBudget);
        }
        catch (ShopifyApiException exception)
        {
            await SetSyncStateAsync(dataSource, connection.Id, null, exception.Message, cancellationToken);
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Couldn't check Shopify");
        }

        if (cursor is not null)
        {
            return Results.Ok(new RefreshResponse(run, cursor, false, read, 0, null));
        }

        if (await ShopItemLinks.FinishAsync(dataSource, connection.Id, connection.OrganizationId, run, cancellationToken) is not { } sure)
        {
            return AnotherReading();
        }

        var orders = sure.Count == 0
            ? null
            : await StorefrontImportEndpoints.RetryImportsAsync(
                dataSource, importer, connection.Target, [ImportStatuses.NeedsMapping], null, cancellationToken, [.. sure.Select(s => s.VariantId)]);
        await shopOrders.LinkedAsync(connection.Id, [.. sure.Select(s => s.VariantId)], cancellationToken);
        await shopOrders.LookSoonAsync(connection.Id, cancellationToken);
        await stock.LookSoonAsync(connection.Id, cancellationToken);
        return Results.Ok(new RefreshResponse(run, null, true, read, sure.Count, orders));
    }

    private static IResult AnotherReading() => Results.Problem(
        "Somebody else just started checking Shopify.",
        statusCode: StatusCodes.Status409Conflict,
        title: "Already checking",
        extensions: new Dictionary<string, object?> { ["code"] = "another_reading" });

    /// <summary>Keeps what the store answered about itself, and takes over from any reading that was going on.</summary>
    private static async Task StartReadingAsync(
        NpgsqlDataSource dataSource, ConnectionRow connection, Guid run, StoreCheck store, CancellationToken cancellationToken)
    {
        // A location that was closed or removed in Shopify has to be picked again.
        var knowsLocations = !store.Missing.Contains("read_locations");
        var location = store.Locations.FirstOrDefault(l => l.Id == connection.LocationId);
        await using var cmd = dataSource.CreateCommand("""
            update public.integration_connections
            set items_reading = @run, items_reading_since = now(), granted_scopes = @granted,
                customer_details = case when @customers = 'not_sure' then coalesce(customer_details, 'not_sure') else @customers end,
                location_id = case when @knows then @location_id else location_id end,
                location_name = case when @knows then @location_name else location_name end,
                last_error = case when cardinality(webhook_ids) = 0 or last_error like 'More orders are waiting%' then last_error end
            where id = @id and disconnected_at is null
            """);
        cmd.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, connection.Id)
            .AddTyped("run", NpgsqlDbType.Uuid, run)
            .AddTyped("granted", NpgsqlDbType.Varchar, Clip(string.Join(',', store.Granted), 500))
            .AddTyped("customers", NpgsqlDbType.Text, store.CustomerDetails)
            .AddTyped("knows", NpgsqlDbType.Boolean, knowsLocations)
            .AddTyped("location_id", NpgsqlDbType.Varchar, location?.Id)
            .AddTyped("location_name", NpgsqlDbType.Varchar, location?.Name);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    // Listing -------------------------------------------------------------------------------

    /// <summary>Every item that's in the store now, and how it stands. Needs @org_id and @connection_id.</summary>
    private const string ItemsSql = $"""
        {ShopItemLinks.HereSql},
        items as materialized (
            select i.*, h.id as here_id,
                   case when i.skipped_at is not null then 'skipped' when h.id is not null then 'linked' else 'not_linked' end as state
            from public.integration_shop_items i
            left join here h on h.id = i.product_id
            where i.connection_id = @connection_id and i.gone_at is null
        ),
        only_here as materialized (
            select h.* from here h where not exists (select 1 from items i where i.here_id = h.id)
        ),
        counts as (
            select (count(*) filter (where state = 'linked'))::int as linked, (count(*) filter (where state = 'not_linked'))::int as not_linked,
                   (count(*) filter (where state = 'skipped'))::int as skipped, (select count(*) from only_here)::int as only_here
            from items
        )
        """;

    private static async Task<ItemCounts> CountItemsAsync(NpgsqlDataSource dataSource, ConnectionRow connection, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand($"with {ItemsSql} select linked, not_linked, skipped, only_here from counts");
        cmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, connection.OrganizationId).AddTyped("connection_id", NpgsqlDbType.Uuid, connection.Id);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
    }

    private static async Task<IResult> ListItemsAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        string? show,
        string? search,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        var showKey = EndpointHelpers.TrimOrNull(show)?.ToLowerInvariant() ?? "all";
        if (!Shows.Contains(showKey))
        {
            return EndpointHelpers.Invalid(nameof(show), $"Choose one of: {string.Join(", ", Shows)}.");
        }

        if (await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken) is not { } connection)
        {
            return NotConnected();
        }

        var take = Math.Clamp(pageSize ?? DefaultItemPage, 1, MaxItemPage);
        var number = Math.Clamp(page ?? 1, 1, 100_000);
        var counts = await CountItemsAsync(dataSource, connection, cancellationToken);
        if (showKey == "only_here")
        {
            var (sizes, sizeTotal) = await OnlyHereAsync(dataSource, connection, search, (number - 1) * take, take, cancellationToken);
            return Results.Ok(new ItemListResponse([], sizes, sizeTotal, number, take, counts, [], connection.ItemsReadAt));
        }

        var (waiting, ordered) = await WaitingAsync(dataSource, connection, cancellationToken);
        var rows = new List<(ShopItemRow Row, Guid? Here, bool SameSku, bool Taken, bool Decided)>();
        var total = 0;
        await using (var cmd = dataSource.CreateCommand($"""
            with {ItemsSql},
            matched as (
                select i.* from items i
                left join here h on h.id = i.here_id
                where (@show = 'all' or i.state = @show)
                  and (@search::text is null or i.title ilike @search or i.size ilike @search or i.sku ilike @search or i.barcode ilike @search
                       or h.product ilike @search or h.sku ilike @search)
            )
            select (select count(*) from matched)::int,
                   m.variant_id, m.shop_product_id, m.title, m.size, m.sku, m.barcode, m.photo_url, m.is_draft, m.state, m.linked_by, m.here_id,
                   m.product_id is not null and m.here_id is null as removed_here,
                   m.sku is not null and exists (select 1 from items o where o.external_key = m.external_key and o.variant_id <> m.variant_id) as same_sku,
                   exists (select 1 from here h join items o on o.here_id = h.id
                           where h.sku = m.external_key and o.variant_id <> m.variant_id) as taken,
                   m.decided
            from matched m
            order by (m.state = 'not_linked' and m.variant_id = any(@waiting)) desc, lower(m.title), m.shop_product_id, length(m.variant_id), m.variant_id
            offset @skip limit @take
            """))
        {
            cmd.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, connection.OrganizationId)
                .AddTyped("connection_id", NpgsqlDbType.Uuid, connection.Id)
                .AddTyped("show", NpgsqlDbType.Text, showKey)
                .AddTyped("search", NpgsqlDbType.Text, EndpointHelpers.ContainsPattern(search))
                .AddTyped("waiting", NpgsqlDbType.Array | NpgsqlDbType.Text, waiting.Keys.ToArray())
                .AddTyped("skip", NpgsqlDbType.Integer, (number - 1) * take)
                .AddTyped("take", NpgsqlDbType.Integer, take);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                total = reader.GetInt32(0);
                var id = reader.GetString(1);
                var state = reader.GetString(9);
                var why = state != "not_linked" ? null
                    : reader.GetBoolean(12) ? "removed_here"
                    : reader.GetBoolean(15) ? "unlinked"
                    : reader.GetBoolean(13) ? "same_sku"
                    : reader.GetBoolean(14) ? "taken"
                    : "none";
                rows.Add((new(
                    id,
                    reader.GetString(2),
                    reader.GetString(3),
                    TextOrNull(reader, 4),
                    TextOrNull(reader, 5),
                    TextOrNull(reader, 6),
                    TextOrNull(reader, 7),
                    reader.GetBoolean(8),
                    state,
                    TextOrNull(reader, 10),
                    why,
                    null,
                    null,
                    waiting.GetValueOrDefault(id)), reader.IsDBNull(11) ? null : reader.GetGuid(11), false, false, reader.GetBoolean(15)));
            }
        }

        var maybe = rows.Any(r => r.Row.State == "not_linked")
            ? await SuggestAsync(dataSource, connection, [.. rows.Select(r => r.Row).Where(r => r.State == "not_linked")], cancellationToken)
            : [];
        var here = await HereAsync(
            dataSource, connection.OrganizationId, [.. rows.Select(r => r.Here).OfType<Guid>().Concat(maybe.Values).Distinct()], cancellationToken);
        return Results.Ok(new ItemListResponse(
            [.. rows.Select(r => r.Row with
            {
                Here = r.Here is { } linked ? here.GetValueOrDefault(linked) : null,
                Maybe = maybe.TryGetValue(r.Row.VariantId, out var size) ? here.GetValueOrDefault(size) : null,
            })],
            [],
            total,
            number,
            take,
            counts,
            ordered,
            connection.ItemsReadAt));
    }

    /// <summary>What an unlinked item probably is. Only sizes that aren't another item of this store already.</summary>
    private static async Task<Dictionary<string, Guid>> SuggestAsync(
        NpgsqlDataSource dataSource, ConnectionRow connection, IReadOnlyList<ShopItemRow> rows, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var sizes = await ShopItemLinks.SizesAsync(conn, null, connection.OrganizationId, cancellationToken);
        var taken = new HashSet<Guid>();
        await using (var cmd = new NpgsqlCommand("""
            select product_id from public.integration_shop_items
            where connection_id = @connection_id and gone_at is null and product_id is not null
            """, conn))
        {
            cmd.Parameters.AddTyped("connection_id", NpgsqlDbType.Uuid, connection.Id);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                taken.Add(reader.GetGuid(0));
            }
        }

        var free = sizes.Where(size => !taken.Contains(size.Id)).ToList();
        var bySku = free.ToDictionary(size => size.Sku, size => size, StringComparer.Ordinal);
        var found = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var item = new ShopItemToMatch(row.VariantId, string.Empty, row.Title, row.Size, row.Sku, row.Barcode);
            var size = ShopItemMatcher.Code(row.Sku) is { } code && bySku.TryGetValue(code, out var same) ? same : ShopItemMatcher.Alike(item, free);
            if (size is not null)
            {
                found[row.VariantId] = size.Id;
            }
        }

        return found;
    }

    private static async Task<Dictionary<Guid, SizeHere>> HereAsync(
        NpgsqlDataSource dataSource, Guid organizationId, Guid[] ids, CancellationToken cancellationToken)
    {
        var found = new Dictionary<Guid, SizeHere>();
        if (ids.Length == 0)
        {
            return found;
        }

        await using var cmd = dataSource.CreateCommand($"""
            with {ShopItemLinks.HereSql}
            select {SizeHereColumns} from here h {SizePhotoSql} where h.id = any(@ids)
            """);
        cmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId).AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var size = ReadSizeHere(reader, 0);
            found[size.Id] = size;
        }

        return found;
    }

    private static async Task<(IReadOnlyList<SizeHere> Sizes, int Total)> OnlyHereAsync(
        NpgsqlDataSource dataSource, ConnectionRow connection, string? search, int skip, int take, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand($"""
            with {ItemsSql},
            matched as (
                select h.* from only_here h
                where @search::text is null or h.product ilike @search or h.label ilike @search or h.sku ilike @search or h.barcode ilike @search
            )
            select (select count(*) from matched)::int, {SizeHereColumns}
            from (select * from matched order by lower(product), group_id, label, id offset @skip limit @take) h
            {SizePhotoSql}
            order by lower(h.product), h.group_id, h.label, h.id
            """);
        cmd.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, connection.OrganizationId)
            .AddTyped("connection_id", NpgsqlDbType.Uuid, connection.Id)
            .AddTyped("search", NpgsqlDbType.Text, EndpointHelpers.ContainsPattern(search))
            .AddTyped("skip", NpgsqlDbType.Integer, skip)
            .AddTyped("take", NpgsqlDbType.Integer, take);
        var sizes = new List<SizeHere>();
        var total = 0;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            total = reader.GetInt32(0);
            sizes.Add(ReadSizeHere(reader, 1));
        }

        return (sizes, total);
    }

    /// <summary>Everything on sale here, to pick one from. All of it at once, so a search finds any of them.</summary>
    private static async Task<IResult> ListSizesAsync(
        [FromServices] ITenantContext tenant, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        if (await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken) is not { } connection)
        {
            return NotConnected();
        }

        await using var cmd = dataSource.CreateCommand($"""
            with {ShopItemLinks.HereSql}
            select h.id, h.product, h.label, h.sku, h.barcode, img.public_url, concat_ws(', ', i.title, i.size)
            from here h
            left join public.integration_shop_items i on i.connection_id = @connection_id and i.product_id = h.id and i.gone_at is null
            {SizePhotoSql}
            order by lower(h.product), h.group_id, h.label, h.id
            """);
        cmd.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, connection.OrganizationId)
            .AddTyped("connection_id", NpgsqlDbType.Uuid, connection.Id);
        var sizes = new List<SizeToPick>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sizes.Add(new(
                reader.GetGuid(0),
                reader.GetString(1),
                TextOrNull(reader, 2),
                reader.GetString(3),
                TextOrNull(reader, 4),
                TextOrNull(reader, 5),
                reader.GetString(6) is { Length: > 0 } item ? item : null));
        }

        return Results.Ok(sizes);
    }

    private const string SizeHereColumns = "h.id, h.group_id, h.product, h.label, h.sku, img.public_url";

    private const string SizePhotoSql = """
        left join lateral (
            select i.public_url
            from public.product_group_images i join public.products p on p.id = h.id
            where i.group_id = h.group_id and i.organization_id = @org_id
            order by private.size_photo_rank(i.option_position, i.option_values, p.option1, p.option2, p.option3), i.sort_order
            limit 1
        ) img on true
        """;

    private static SizeHere ReadSizeHere(NpgsqlDataReader reader, int at) => new(
        reader.GetGuid(at), reader.GetGuid(at + 1), reader.GetString(at + 2), TextOrNull(reader, at + 3), reader.GetString(at + 4), TextOrNull(reader, at + 5));

    private static string? TextOrNull(NpgsqlDataReader reader, int at) => reader.IsDBNull(at) ? null : reader.GetString(at);

    /// <summary>
    /// What orders are waiting for: how many for each item in the store, and apart from that, things the store doesn't
    /// sell any more or typed in by hand.
    /// </summary>
    private static async Task<(Dictionary<string, int> ByItem, IReadOnlyList<OrderedItem> Ordered)> WaitingAsync(
        NpgsqlDataSource dataSource, ConnectionRow connection, CancellationToken cancellationToken)
    {
        var waiting = new Dictionary<(string? VariantId, string Key), WaitingItem>();
        await using (var cmd = dataSource.CreateCommand("""
            select payload::text, unmatched_keys from public.integration_order_imports
            where connection_id = @connection_id and organization_id = @org_id
              -- New orders, and ones that are here and got something new in Shopify.
              and (status = 'needs_mapping' or (status = 'imported' and unmatched_keys <> '{}'))
            order by received_at
            limit @limit
            """))
        {
            cmd.Parameters
                .AddTyped("connection_id", NpgsqlDbType.Uuid, connection.Id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, connection.OrganizationId)
                .AddTyped("limit", NpgsqlDbType.Integer, MaxWaitingOrders);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var unmatched = reader.GetFieldValue<string[]>(1).ToHashSet(StringComparer.Ordinal);
                StorefrontOrder order;
                try
                {
                    using var document = JsonDocument.Parse(reader.GetString(0));
                    order = ShopifyOrder.Parse(document.RootElement, connection.Follows);
                }
                catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
                {
                    continue;
                }

                foreach (var line in order.Lines.Where(l => unmatched.Contains(l.Key)).DistinctBy(l => l.Match))
                {
                    var key = (line.ItemId, line.Key);
                    waiting[key] = waiting.TryGetValue(key, out var seen)
                        ? seen with { Orders = seen.Orders + 1 }
                        : new(line.ItemId, line.Key, line.Title, line.Sku, 1);
                }
            }
        }

        if (waiting.Count == 0)
        {
            return ([], []);
        }

        var inStore = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = dataSource.CreateCommand("""
            select variant_id from public.integration_shop_items
            where connection_id = @connection_id and gone_at is null and variant_id = any(@ids)
            """))
        {
            cmd.Parameters
                .AddTyped("connection_id", NpgsqlDbType.Uuid, connection.Id)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Text, waiting.Keys.Select(k => k.VariantId).OfType<string>().Distinct().ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                inStore.Add(reader.GetString(0));
            }
        }

        var byItem = new Dictionary<string, int>(StringComparer.Ordinal);
        var ordered = new List<OrderedItem>();
        foreach (var item in waiting.Values)
        {
            if (item.VariantId is { } id && inStore.Contains(id))
            {
                byItem[id] = byItem.GetValueOrDefault(id) + item.Orders;
            }
            else
            {
                ordered.Add(new(item.Key, item.Title, item.Sku, item.Orders));
            }
        }

        return (byItem, [.. ordered.GroupBy(o => o.Key).Select(same => same.First() with { Waiting = same.Sum(o => o.Waiting) })]);
    }

    // Linking -------------------------------------------------------------------------------

    private static async Task<IResult> LinkItemsAsync(
        ClaimsPrincipal user,
        [FromBody] LinkRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] StorefrontOrderImporter importer,
        [FromServices] ShopifyOrders shopOrders,
        [FromServices] ShopifyStock stock,
        CancellationToken cancellationToken)
    {
        var links = request.Links ?? [];
        if (links.Count is 0 or > MaxLinks || links.Any(l => string.IsNullOrWhiteSpace(l.VariantId) || l.ProductId == Guid.Empty))
        {
            return EndpointHelpers.Invalid("links", $"Send between 1 and {MaxLinks} links, each with an item and a product.");
        }

        var variants = links.Select(l => l.VariantId!.Trim()).ToArray();
        var products = links.Select(l => l.ProductId).ToArray();
        if (variants.Distinct(StringComparer.Ordinal).Count() != links.Count || products.Distinct().Count() != links.Count)
        {
            return EndpointHelpers.Invalid("links", "One product can only be one item in your Shopify store.");
        }

        if (await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken) is not { } connection)
        {
            return NotConnected();
        }

        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var tx = await conn.BeginTransactionAsync(cancellationToken))
        {
            await ShopItemLinks.LockAsync(conn, tx, connection.Id, cancellationToken);
            await using (var check = EndpointHelpers.Sql(conn, tx, $"""
                with {ShopItemLinks.HereSql}
                select (select count(*) from here where id = any(@products)),
                       (select count(*) from public.integration_shop_items
                        where connection_id = @connection_id and gone_at is null and variant_id = any(@variants))
                """))
            {
                AddLinks(check);
                check.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, connection.OrganizationId);
                await using var reader = await check.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                if (reader.GetInt64(0) != links.Count)
                {
                    return EndpointHelpers.Invalid("links", "That product isn't on your list any more. Pick another one.");
                }

                if (reader.GetInt64(1) != links.Count)
                {
                    return EndpointHelpers.Invalid("links", "That item isn't in your Shopify store any more. Check Shopify again.");
                }
            }

            // Another item of the store has the size now. It lets go first, because one size is one item.
            await using (var holders = EndpointHelpers.Sql(conn, tx, request.Move
                ? """
                  update public.integration_shop_items i
                  set product_id = null, linked_by = null, linked_by_user_id = null, linked_at = null, decided = true
                  where i.connection_id = @connection_id and i.gone_at is null and i.product_id = any(@products) and i.variant_id <> all(@variants)
                  returning concat_ws(', ', i.title, i.size)
                  """
                : """
                  select concat_ws(', ', i.title, i.size) from public.integration_shop_items i
                  where i.connection_id = @connection_id and i.gone_at is null and i.product_id = any(@products) and i.variant_id <> all(@variants)
                  order by i.title, i.size
                  """))
            {
                AddLinks(holders);
                if (await holders.ExecuteScalarAsync(cancellationToken) is string holder && !request.Move)
                {
                    return Results.Problem(
                        $"It's linked to {holder} in Shopify. One product can only be one item there.",
                        statusCode: StatusCodes.Status409Conflict,
                        title: "Already linked",
                        extensions: new Dictionary<string, object?> { ["code"] = "already_linked", ["item"] = holder });
                }
            }

            // Two items may be trading places, so they all let go before any takes a new one.
            await using (var release = EndpointHelpers.Sql(conn, tx, """
                update public.integration_shop_items i set product_id = null
                from unnest(@variants, @products) as l(variant_id, product_id)
                where i.connection_id = @connection_id and i.variant_id = l.variant_id and i.product_id <> l.product_id
                """))
            {
                AddLinks(release);
                await release.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var link = EndpointHelpers.Sql(conn, tx, """
                update public.integration_shop_items i
                set product_id = l.product_id, linked_by = 'person', linked_by_user_id = @user_id, linked_at = now(), decided = true, skipped_at = null
                from unnest(@variants, @products) as l(variant_id, product_id)
                where i.connection_id = @connection_id and i.variant_id = l.variant_id
                """))
            {
                AddLinks(link);
                link.Parameters.AddTyped("user_id", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
                await link.ExecuteNonQueryAsync(cancellationToken);
            }

            await ShopItemLinks.RememberAsync(conn, tx, connection.Id, variants, cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }

        var orders = await StorefrontImportEndpoints.RetryImportsAsync(
            dataSource, importer, connection.Target, [ImportStatuses.NeedsMapping], null, cancellationToken, variants);
        await shopOrders.LinkedAsync(connection.Id, variants, cancellationToken);
        await stock.LookSoonAsync(connection.Id, cancellationToken);
        return Results.Ok(new LinkResponse(links.Count, orders));

        void AddLinks(NpgsqlCommand command) => command.Parameters
            .AddTyped("connection_id", NpgsqlDbType.Uuid, connection.Id)
            .AddTyped("variants", NpgsqlDbType.Array | NpgsqlDbType.Text, variants)
            .AddTyped("products", NpgsqlDbType.Array | NpgsqlDbType.Uuid, products);
    }

    /// <param name="change">What to set, and which of the items it's for.</param>
    private static async Task<IResult> DecideAsync(
        NpgsqlDataSource dataSource, ITenantContext tenant, ClaimsPrincipal user, ItemsRequest request, string change, CancellationToken cancellationToken)
    {
        var variants = (request.VariantIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct().ToArray();
        if (variants.Length is 0 or > MaxLinks)
        {
            return EndpointHelpers.Invalid("variantIds", $"Send between 1 and {MaxLinks} items.");
        }

        if (await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken) is not { } connection)
        {
            return NotConnected();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await ShopItemLinks.LockAsync(conn, tx, connection.Id, cancellationToken);
        await using var cmd = EndpointHelpers.Sql(conn, tx, $"""
            update public.integration_shop_items {change}
              and connection_id = @connection_id and gone_at is null and variant_id = any(@variants)
            """);
        cmd.Parameters
            .AddTyped("connection_id", NpgsqlDbType.Uuid, connection.Id)
            .AddTyped("variants", NpgsqlDbType.Array | NpgsqlDbType.Text, variants);
        var changed = await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Results.Ok(new LinkResponse(changed, null));
    }
}
