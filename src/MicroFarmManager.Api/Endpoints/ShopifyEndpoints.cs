using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Shopify connection for one farm: credentials are encrypted server-side and
/// never returned, orders arrive through a signed webhook or "Sync now", and
/// items without a matching SKU wait in an import queue until mapped.
/// </summary>
public static partial class ShopifyEndpoints
{
    public const string WebhookTopic = "orders/create";
    private const int MaxWebhookBytes = 1_048_576;
    private const int MaxSyncPages = 10;
    private const int MaxRetryImports = 200;
    private static readonly TimeSpan InitialSyncWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan SyncOverlap = TimeSpan.FromHours(1);

    /// <param name="ClientId">Dev Dashboard app; <paramref name="ApiSecret"/> is then its client secret.</param>
    /// <param name="AccessToken">Admin-created custom app (legacy) instead of <paramref name="ClientId"/>.</param>
    public sealed record ConnectRequest(
        string? ShopDomain,
        string? ClientId,
        string? AccessToken,
        string? ApiSecret,
        Guid? FacilityId,
        bool? AutoConfirm);

    public sealed record UpdateRequest(bool? AutoConfirm, Guid? FacilityId);

    public sealed record MappingInput(string? ExternalKey, string? ExternalTitle, Guid ProductId);

    public sealed record MappingsRequest(IReadOnlyList<MappingInput>? Mappings);

    private sealed record ConnectionRow(
        Guid Id,
        Guid OrganizationId,
        string ShopDomain,
        string? ShopName,
        Guid FacilityId,
        bool AutoConfirm,
        string? ClientId,
        byte[]? AccessToken,
        byte[] ApiSecret,
        long[] WebhookIds,
        DateTimeOffset? LastSyncedAt,
        string? LastError)
    {
        public ShopifyConnectionTarget Target => new(Id, OrganizationId, FacilityId, AutoConfirm);
    }

    public static IEndpointRouteBuilder MapShopifyEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/integrations/shopify").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, secrets, connection, cancellationToken));
        }).RequirePermission("orders:view", "organization:manage");

        group.MapPut("/", async (
            HttpContext http,
            ClaimsPrincipal user,
            [FromBody] ConnectRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IShopifyClient shopify,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] IConfiguration configuration,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!secrets.IsConfigured)
            {
                return NotConfigured();
            }

            var orgId = tenant.FarmId.Value;
            var domain = NormalizeShopDomain(request.ShopDomain);
            if (domain is null)
            {
                return EndpointHelpers.Invalid("shopDomain", "Enter your store's .myshopify.com address, for example green-leaf.myshopify.com.");
            }

            var clientId = EndpointHelpers.TrimOrNull(request.ClientId);
            var legacyToken = clientId is null ? EndpointHelpers.TrimOrNull(request.AccessToken) : null;
            if (clientId is { Length: > 100 })
            {
                return EndpointHelpers.Invalid("clientId", "That doesn't look like a Shopify Client ID.");
            }

            if (clientId is null && (legacyToken is null || legacyToken.Length > 255))
            {
                return EndpointHelpers.Invalid("clientId", "Paste the Client ID from your Shopify app.");
            }

            var apiSecret = EndpointHelpers.TrimOrNull(request.ApiSecret);
            if (apiSecret is null || apiSecret.Length > 255)
            {
                return EndpointHelpers.Invalid(
                    "apiSecret",
                    clientId is null ? "Paste the API secret key from your Shopify custom app." : "Paste the client secret from your Shopify app.");
            }

            var facilityId = await ResolveFacilityAsync(dataSource, orgId, request.FacilityId, cancellationToken);
            if (facilityId is null)
            {
                return EndpointHelpers.Invalid("facilityId", "Choose an active facility for Shopify orders.");
            }

            string token;
            ShopifyShop shop;
            try
            {
                token = clientId is null
                    ? legacyToken!
                    : (await shopify.RequestAccessTokenAsync(domain, clientId, apiSecret, cancellationToken)).Token;
                shop = await shopify.GetShopAsync(domain, token, cancellationToken);
            }
            catch (ShopifyApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest, title: "Shopify rejected the connection");
            }

            var previous = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            if (previous is not null)
            {
                await RemoveWebhooksAsync(shopify, secrets, tokens, previous, loggerFactory, cancellationToken);
                tokens.Forget(previous.Id);
            }

            Guid connectionId;
            try
            {
                await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    insert into public.integration_connections
                        (organization_id, provider, shop_domain, shop_name, facility_id, client_id,
                         access_token_ciphertext, api_secret_ciphertext, auto_confirm, webhook_ids,
                         last_synced_at, last_error, created_by)
                    values (@org_id, 'shopify', @domain, @shop_name, @facility_id, @client_id, @token, @secret,
                            @auto_confirm, '{}', null, null, @created_by)
                    on conflict (organization_id, provider) do update set
                        shop_domain = excluded.shop_domain,
                        shop_name = excluded.shop_name,
                        facility_id = excluded.facility_id,
                        client_id = excluded.client_id,
                        access_token_ciphertext = excluded.access_token_ciphertext,
                        api_secret_ciphertext = excluded.api_secret_ciphertext,
                        auto_confirm = excluded.auto_confirm,
                        webhook_ids = '{}',
                        last_synced_at = case
                            when public.integration_connections.shop_domain = excluded.shop_domain
                            then public.integration_connections.last_synced_at end,
                        last_error = null
                    returning id
                    """;
                cmd.Parameters.AddWithValue("org_id", orgId);
                cmd.Parameters.AddWithValue("domain", domain);
                cmd.Parameters.AddWithValue("shop_name", (object?)Clip(shop.Name, 200) ?? DBNull.Value);
                cmd.Parameters.AddWithValue("facility_id", facilityId.Value);
                cmd.Parameters.AddTyped("client_id", NpgsqlDbType.Varchar, clientId);
                cmd.Parameters.AddTyped("token", NpgsqlDbType.Bytea, legacyToken is null ? null : secrets.Seal(legacyToken, TokenContext(orgId)));
                cmd.Parameters.AddWithValue("secret", secrets.Seal(apiSecret, SecretContext(orgId)));
                cmd.Parameters.AddWithValue("auto_confirm", request.AutoConfirm ?? true);
                cmd.Parameters.AddTyped("created_by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
                connectionId = (Guid)(await cmd.ExecuteScalarAsync(cancellationToken))!;
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return Results.Problem(
                    "This Shopify store is already connected to another farm.",
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Store already connected");
            }

            var address = $"{PublicBaseUrl(http, configuration)}/api/v1/integrations/shopify/webhooks/{connectionId}";
            string? webhookError = null;
            long[] webhookIds = [];
            if (!address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                webhookError = "Live order updates need a public HTTPS address; use Sync now to pull orders.";
            }
            else
            {
                try
                {
                    webhookIds = [await shopify.CreateWebhookAsync(domain, token, WebhookTopic, address, cancellationToken)];
                }
                catch (ShopifyApiException exception)
                {
                    webhookError = $"Live order updates could not be turned on: {exception.Message} Use Sync now to pull orders.";
                }
            }

            await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "update public.integration_connections set webhook_ids = @ids, last_error = @error where id = @id";
                cmd.Parameters.AddWithValue("id", connectionId);
                cmd.Parameters.AddWithValue("ids", webhookIds);
                cmd.Parameters.AddWithValue("error", (object?)webhookError ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            var saved = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, secrets, saved, cancellationToken));
        }).RequirePermission("organization:manage");

        group.MapPatch("/", async (
            [FromBody] UpdateRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var connection = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            var facilityId = connection.FacilityId;
            if (request.FacilityId is { } requested)
            {
                var resolved = await ResolveFacilityAsync(dataSource, orgId, requested, cancellationToken);
                if (resolved is null)
                {
                    return EndpointHelpers.Invalid("facilityId", "Choose an active facility for Shopify orders.");
                }

                facilityId = resolved.Value;
            }

            await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    update public.integration_connections
                    set auto_confirm = @auto_confirm, facility_id = @facility_id
                    where id = @id
                    """;
                cmd.Parameters.AddWithValue("id", connection.Id);
                cmd.Parameters.AddWithValue("auto_confirm", request.AutoConfirm ?? connection.AutoConfirm);
                cmd.Parameters.AddWithValue("facility_id", facilityId);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            var saved = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, secrets, saved, cancellationToken));
        }).RequirePermission("organization:manage");

        group.MapDelete("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IShopifyClient shopify,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            if (connection is null)
            {
                return Results.NoContent();
            }

            await RemoveWebhooksAsync(shopify, secrets, tokens, connection, loggerFactory, cancellationToken);
            tokens.Forget(connection.Id);

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "delete from public.integration_connections where id = @id";
            cmd.Parameters.AddWithValue("id", connection.Id);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return Results.NoContent();
        }).RequirePermission("organization:manage");

        group.MapPost("/sync", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IShopifyClient shopify,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] ShopifyOrderImporter importer,
            CancellationToken cancellationToken) =>
        {
            if (!secrets.IsConfigured)
            {
                return NotConfigured();
            }

            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            var startedAt = DateTimeOffset.UtcNow;
            var since = (connection.LastSyncedAt ?? startedAt - InitialSyncWindow) - SyncOverlap;
            var counts = new Dictionary<string, int>
            {
                [ImportStatuses.Imported] = 0,
                [ImportStatuses.NeedsMapping] = 0,
                [ImportStatuses.Failed] = 0,
                [ImportStatuses.Skipped] = 0,
            };
            var alreadyImported = 0;
            var complete = false;

            try
            {
                var token = await AccessTokenAsync(shopify, secrets, tokens, connection, cancellationToken);
                string? pageInfo = null;
                for (var page = 0; page < MaxSyncPages; page++)
                {
                    var result = await shopify.ListOrdersAsync(connection.ShopDomain, token, since, pageInfo, cancellationToken);
                    foreach (var order in result.Orders)
                    {
                        var outcome = await importer.ImportAsync(connection.Target, order, cancellationToken);
                        if (outcome.AlreadyRecorded)
                        {
                            alreadyImported++;
                        }
                        else
                        {
                            counts[outcome.Status]++;
                        }
                    }

                    pageInfo = result.NextPageInfo;
                    if (pageInfo is null)
                    {
                        complete = true;
                        break;
                    }
                }
            }
            catch (ShopifyApiException exception)
            {
                await SetSyncStateAsync(dataSource, connection.Id, null, exception.Message, cancellationToken);
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Shopify sync failed");
            }

            await SetSyncStateAsync(
                dataSource,
                connection.Id,
                complete ? startedAt : null,
                complete ? null : "More orders are waiting in Shopify; run Sync now again.",
                cancellationToken);

            return Results.Ok(new
            {
                imported = counts[ImportStatuses.Imported],
                needsMapping = counts[ImportStatuses.NeedsMapping],
                failed = counts[ImportStatuses.Failed],
                skipped = counts[ImportStatuses.Skipped],
                alreadyImported,
                complete,
            });
        }).RequirePermission("orders:create");

        group.MapGet("/imports", async (
            string? status,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            var filter = string.IsNullOrWhiteSpace(status) ? ImportStatuses.NeedsMapping : status.Trim();
            if (filter is not (ImportStatuses.NeedsMapping or ImportStatuses.Failed or ImportStatuses.Imported or ImportStatuses.Skipped or "all"))
            {
                return EndpointHelpers.Invalid(nameof(status), "Expected needs_mapping, failed, imported, skipped or all.");
            }

            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            if (connection is null)
            {
                return Results.Ok(Array.Empty<object>());
            }

            var items = new List<object>();
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                select id, external_order_id, external_order_name, status, sales_order_id, payload,
                       unmatched_keys, error, received_at, imported_at
                from public.integration_order_imports
                where connection_id = @connection_id and (@status = 'all' or status = @status)
                order by received_at desc
                limit 100
                """;
            cmd.Parameters.AddWithValue("connection_id", connection.Id);
            cmd.Parameters.AddWithValue("status", filter);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var unmatched = reader.GetFieldValue<string[]>(6);
                items.Add(new
                {
                    id = reader.GetGuid(0),
                    externalOrderId = reader.GetString(1),
                    externalOrderName = reader.IsDBNull(2) ? null : reader.GetString(2),
                    status = reader.GetString(3),
                    salesOrderId = reader.IsDBNull(4) ? (Guid?)null : reader.GetGuid(4),
                    unmatchedItems = UnmatchedItems(reader.GetString(5), unmatched),
                    error = reader.IsDBNull(7) ? null : reader.GetString(7),
                    receivedAt = reader.GetFieldValue<DateTimeOffset>(8),
                    importedAt = reader.IsDBNull(9) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(9),
                });
            }

            return Results.Ok(items);
        }).RequirePermission("orders:view");

        group.MapPost("/mappings", async (
            [FromBody] MappingsRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ShopifyOrderImporter importer,
            CancellationToken cancellationToken) =>
        {
            var mappings = request.Mappings ?? [];
            if (mappings.Count is 0 or > 200)
            {
                return EndpointHelpers.Invalid("mappings", "Send between 1 and 200 mappings.");
            }

            if (mappings.Any(m => string.IsNullOrWhiteSpace(m.ExternalKey) || m.ExternalKey.Trim().Length > 255 || m.ProductId == Guid.Empty))
            {
                return EndpointHelpers.Invalid("mappings", "Each mapping needs a Shopify item key and a product.");
            }

            var orgId = tenant.FarmId.Value;
            var connection = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
            await using (var tx = await conn.BeginTransactionAsync(cancellationToken))
            {
                var productIds = mappings.Select(m => m.ProductId).Distinct().ToArray();
                await using (var check = EndpointHelpers.Sql(conn, tx, """
                    select count(*) from public.products
                    where organization_id = @org_id and id = any(@ids) and is_active
                    """))
                {
                    check.Parameters.AddWithValue("org_id", orgId);
                    check.Parameters.AddWithValue("ids", productIds);
                    if ((long)(await check.ExecuteScalarAsync(cancellationToken))! != productIds.Length)
                    {
                        return EndpointHelpers.Invalid("mappings", "Pick active products from your catalog.");
                    }
                }

                foreach (var mapping in mappings)
                {
                    await using var upsert = EndpointHelpers.Sql(conn, tx, """
                        insert into public.integration_product_mappings
                            (connection_id, organization_id, external_key, external_title, product_id)
                        values (@connection_id, @org_id, @key, @title, @product_id)
                        on conflict (connection_id, external_key) do update set
                            external_title = coalesce(excluded.external_title, public.integration_product_mappings.external_title),
                            product_id = excluded.product_id
                        """);
                    upsert.Parameters.AddWithValue("connection_id", connection.Id);
                    upsert.Parameters.AddWithValue("org_id", orgId);
                    upsert.Parameters.AddWithValue("key", mapping.ExternalKey!.Trim());
                    upsert.Parameters.AddWithValue("title", (object?)Clip(mapping.ExternalTitle, 255) ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("product_id", mapping.ProductId);
                    await upsert.ExecuteNonQueryAsync(cancellationToken);
                }

                await tx.CommitAsync(cancellationToken);
            }

            var retried = await RetryImportsAsync(dataSource, importer, connection, [ImportStatuses.NeedsMapping], null, cancellationToken);
            return Results.Ok(retried);
        }).RequirePermission("orders:create");

        group.MapPost("/imports/{id:guid}/retry", async (
            Guid id,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ShopifyOrderImporter importer,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            var retried = await RetryImportsAsync(
                dataSource, importer, connection, [ImportStatuses.NeedsMapping, ImportStatuses.Failed], id, cancellationToken);
            return retried.Attempted == 0
                ? EndpointHelpers.NotFound("No waiting Shopify order with that id.")
                : Results.Ok(retried);
        }).RequirePermission("orders:create");

        group.MapPost("/imports/{id:guid}/skip", async (
            Guid id,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                update public.integration_order_imports
                set status = 'skipped', error = 'Skipped by the farm.'
                where id = @id and connection_id = @connection_id and status in ('needs_mapping', 'failed')
                """;
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("connection_id", connection.Id);
            return await cmd.ExecuteNonQueryAsync(cancellationToken) == 0
                ? EndpointHelpers.NotFound("No waiting Shopify order with that id.")
                : Results.NoContent();
        }).RequirePermission("orders:create");

        app.MapPost("/api/v1/integrations/shopify/webhooks/{connectionId:guid}", async (
            Guid connectionId,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] ShopifyOrderImporter importer,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (http.Request.ContentLength is > MaxWebhookBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            var body = await ReadBodyAsync(http.Request, cancellationToken);
            if (body is null)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            var connection = secrets.IsConfigured ? await LoadByIdAsync(dataSource, connectionId, cancellationToken) : null;
            if (connection is null)
            {
                return Results.StatusCode(StatusCodes.Status410Gone);
            }

            var apiSecret = secrets.Open(connection.ApiSecret, SecretContext(connection.OrganizationId));
            if (!IsValidSignature(body, http.Request.Headers["X-Shopify-Hmac-Sha256"].ToString(), apiSecret))
            {
                return Results.Unauthorized();
            }

            var shopHeader = http.Request.Headers["X-Shopify-Shop-Domain"].ToString();
            if (!string.Equals(shopHeader, connection.ShopDomain, StringComparison.OrdinalIgnoreCase))
            {
                return Results.Unauthorized();
            }

            if (!string.Equals(http.Request.Headers["X-Shopify-Topic"].ToString(), WebhookTopic, StringComparison.OrdinalIgnoreCase))
            {
                return Results.Ok();
            }

            JsonElement payload;
            try
            {
                using var document = JsonDocument.Parse(body);
                payload = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return Results.BadRequest();
            }

            var outcome = await importer.ImportAsync(connection.Target, payload, cancellationToken);
            if (outcome.Status == ImportStatuses.Failed)
            {
                loggerFactory.CreateLogger(typeof(ShopifyEndpoints)).LogWarning(
                    "Shopify webhook order for connection {ConnectionId} was recorded as failed: {Error}", connection.Id, outcome.Error);
            }

            return Results.Ok();
        }).AllowAnonymous().DisableAntiforgery();

        return app;
    }

    public static bool IsValidSignature(byte[] body, string? signatureHeader, string apiSecret)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader))
        {
            return false;
        }

        byte[] provided;
        try
        {
            provided = Convert.FromBase64String(signatureHeader.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(apiSecret), body);
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    public static string? NormalizeShopDomain(string? input)
    {
        var value = EndpointHelpers.TrimOrNull(input)?.ToLowerInvariant();
        if (value is null)
        {
            return null;
        }

        value = SchemePattern().Replace(value, string.Empty);
        var slash = value.IndexOf('/');
        if (slash >= 0)
        {
            value = value[..slash];
        }

        if (!value.Contains('.'))
        {
            value += ".myshopify.com";
        }

        return ShopDomainPattern().IsMatch(value) && value.Length <= 255 ? value : null;
    }

    private static string TokenContext(Guid organizationId) => $"{organizationId}:shopify:access_token";

    private static string SecretContext(Guid organizationId) => $"{organizationId}:shopify:api_secret";

    private static IResult NotConfigured() => Results.Problem(
        "Integrations are not set up on this server yet.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Integrations unavailable");

    private static IResult NotConnected() => EndpointHelpers.NotFound("Shopify is not connected.");

    private static string PublicBaseUrl(HttpContext http, IConfiguration configuration)
    {
        var configured = EndpointHelpers.TrimOrNull(configuration["Integrations:PublicBaseUrl"]);
        return (configured ?? $"{http.Request.Scheme}://{http.Request.Host}").TrimEnd('/');
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxWebhookBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static async Task<object> StatusAsync(
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        ConnectionRow? connection,
        CancellationToken cancellationToken)
    {
        if (connection is null)
        {
            return new { configured = secrets.IsConfigured, connected = false };
        }

        long needsMapping = 0, failed = 0;
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                select count(*) filter (where status = 'needs_mapping'),
                       count(*) filter (where status = 'failed')
                from public.integration_order_imports
                where connection_id = @id
                """;
            cmd.Parameters.AddWithValue("id", connection.Id);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                needsMapping = reader.GetInt64(0);
                failed = reader.GetInt64(1);
            }
        }

        return new
        {
            configured = secrets.IsConfigured,
            connected = true,
            shopDomain = connection.ShopDomain,
            shopName = connection.ShopName,
            credentialType = connection.ClientId is null ? "custom_app_token" : "client_credentials",
            facilityId = connection.FacilityId,
            autoConfirm = connection.AutoConfirm,
            webhookActive = connection.WebhookIds.Length > 0,
            lastSyncedAt = connection.LastSyncedAt,
            lastError = connection.LastError,
            needsMappingCount = needsMapping,
            failedCount = failed,
        };
    }

    private static Task<ConnectionRow?> LoadByOrganizationAsync(NpgsqlDataSource dataSource, Guid organizationId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "organization_id = @key and provider = 'shopify'", organizationId, cancellationToken);

    private static Task<ConnectionRow?> LoadByIdAsync(NpgsqlDataSource dataSource, Guid connectionId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "id = @key and provider = 'shopify'", connectionId, cancellationToken);

    private static async Task<ConnectionRow?> LoadAsync(NpgsqlDataSource dataSource, string where, Guid key, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            select id, organization_id, shop_domain, shop_name, facility_id, auto_confirm, client_id,
                   access_token_ciphertext, api_secret_ciphertext, webhook_ids, last_synced_at, last_error
            from public.integration_connections
            where {where}
            """;
        cmd.Parameters.AddWithValue("key", key);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ConnectionRow(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetGuid(4),
            reader.GetBoolean(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<byte[]>(7),
            reader.GetFieldValue<byte[]>(8),
            reader.GetFieldValue<long[]>(9),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            reader.IsDBNull(11) ? null : reader.GetString(11));
    }

    private static async Task<Guid?> ResolveFacilityAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid? requested,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select id from public.facilities
            where organization_id = @org_id and is_active and (@requested::uuid is null or id = @requested)
            order by is_primary desc, created_at
            limit 1
            """;
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddTyped("requested", NpgsqlDbType.Uuid, requested);
        return await cmd.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private static Task<string> AccessTokenAsync(
        IShopifyClient shopify,
        SecretBox secrets,
        ShopifyAccessTokens tokens,
        ConnectionRow connection,
        CancellationToken cancellationToken)
    {
        if (connection.ClientId is { } clientId)
        {
            var clientSecret = secrets.Open(connection.ApiSecret, SecretContext(connection.OrganizationId));
            return tokens.GetAsync(shopify, connection.Id, connection.ShopDomain, clientId, clientSecret, cancellationToken);
        }

        return Task.FromResult(secrets.Open(connection.AccessToken!, TokenContext(connection.OrganizationId)));
    }

    private static async Task RemoveWebhooksAsync(
        IShopifyClient shopify,
        SecretBox secrets,
        ShopifyAccessTokens tokens,
        ConnectionRow connection,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (connection.WebhookIds.Length == 0 || !secrets.IsConfigured)
        {
            return;
        }

        try
        {
            var token = await AccessTokenAsync(shopify, secrets, tokens, connection, cancellationToken);
            foreach (var webhookId in connection.WebhookIds)
            {
                await shopify.DeleteWebhookAsync(connection.ShopDomain, token, webhookId, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is ShopifyApiException or CryptographicException)
        {
            // An orphaned webhook only ever reaches a connection id that no longer
            // verifies, so failing to remove it must not block reconnecting.
            loggerFactory.CreateLogger(typeof(ShopifyEndpoints)).LogWarning(
                exception, "Could not remove Shopify webhooks for connection {ConnectionId}.", connection.Id);
        }
    }

    private static async Task SetSyncStateAsync(
        NpgsqlDataSource dataSource,
        Guid connectionId,
        DateTimeOffset? syncedAt,
        string? error,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            update public.integration_connections
            set last_synced_at = coalesce(@synced_at, last_synced_at), last_error = @error
            where id = @id
            """;
        cmd.Parameters.AddWithValue("id", connectionId);
        cmd.Parameters.AddTyped("synced_at", NpgsqlDbType.TimestampTz, syncedAt);
        cmd.Parameters.AddWithValue("error", (object?)error ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public sealed record RetryResult(int Attempted, int Imported, int NeedsMapping, int Failed);

    private static async Task<RetryResult> RetryImportsAsync(
        NpgsqlDataSource dataSource,
        ShopifyOrderImporter importer,
        ConnectionRow connection,
        string[] statuses,
        Guid? importId,
        CancellationToken cancellationToken)
    {
        var payloads = new List<string>();
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                select payload::text from public.integration_order_imports
                where connection_id = @connection_id and status = any(@statuses)
                  and (@import_id::uuid is null or id = @import_id)
                order by received_at
                limit {MaxRetryImports}
                """;
            cmd.Parameters.AddWithValue("connection_id", connection.Id);
            cmd.Parameters.AddWithValue("statuses", statuses);
            cmd.Parameters.AddTyped("import_id", NpgsqlDbType.Uuid, importId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                payloads.Add(reader.GetString(0));
            }
        }

        int imported = 0, needsMapping = 0, failed = 0;
        foreach (var payload in payloads)
        {
            using var document = JsonDocument.Parse(payload);
            var outcome = await importer.ImportAsync(connection.Target, document.RootElement, cancellationToken);
            switch (outcome.Status)
            {
                case ImportStatuses.Imported:
                    imported++;
                    break;
                case ImportStatuses.NeedsMapping:
                    needsMapping++;
                    break;
                case ImportStatuses.Failed:
                    failed++;
                    break;
            }
        }

        return new RetryResult(payloads.Count, imported, needsMapping, failed);
    }

    private static object[] UnmatchedItems(string payloadJson, string[] unmatchedKeys)
    {
        if (unmatchedKeys.Length == 0)
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var order = ShopifyOrder.Parse(document.RootElement);
            return unmatchedKeys
                .Select(key =>
                {
                    var line = order.Lines.FirstOrDefault(l => l.Key == key);
                    return (object)new
                    {
                        key,
                        title = line?.Title ?? key,
                        sku = line?.Sku,
                        quantity = order.Lines.Where(l => l.Key == key).Sum(l => l.Quantity),
                    };
                })
                .ToArray();
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return unmatchedKeys.Select(key => (object)new { key, title = key, sku = (string?)null, quantity = 0m }).ToArray();
        }
    }

    private static string? Clip(string? value, int max)
    {
        var trimmed = EndpointHelpers.TrimOrNull(value);
        return trimmed is not null && trimmed.Length > max ? trimmed[..max] : trimmed;
    }

    [GeneratedRegex("^https?://")]
    private static partial Regex SchemePattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*\\.myshopify\\.com$")]
    private static partial Regex ShopDomainPattern();
}
