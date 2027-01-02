using System.Globalization;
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
using static MicroFarmManager.Api.Integrations.ShopifyConnections;
using ConnectionRow = MicroFarmManager.Api.Integrations.ShopifyConnection;
using TokenSource = MicroFarmManager.Api.Integrations.ShopifyTokenSource;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Shopify connection for one farm: credentials are encrypted server-side and
/// never returned, orders arrive through a signed webhook or "Sync now", and
/// items without a matching SKU wait in an import queue until mapped.
/// </summary>
public static partial class ShopifyEndpoints
{
    private const int MaxWebhookBytes = 1_048_576;
    private const int MaxCursorLength = 500;

    /// <param name="ClientId">Dev Dashboard app; <paramref name="ApiSecret"/> is then its client secret.</param>
    /// <param name="AccessToken">Admin-created custom app (legacy) instead of <paramref name="ClientId"/>.</param>
    /// <param name="LocationId">The Shopify location a brand sells from. With it, the app needs every permission in <see cref="ShopifyPermissions"/>.</param>
    public sealed record ConnectRequest(
        string? ShopDomain,
        string? ClientId,
        string? AccessToken,
        string? ApiSecret,
        Guid? FacilityId,
        bool? AutoConfirm,
        string? LocationId = null);

    /// <param name="TellWhenSent">Whether Shopify hears that an order was sent from here.</param>
    public sealed record UpdateRequest(bool? AutoConfirm, Guid? FacilityId, string? LocationId = null, bool? TellWhenSent = null);

    public sealed record OAuthStartRequest(string? ShopDomain, Guid? FacilityId, bool? AutoConfirm);

    /// <param name="Params">Every query parameter Shopify put on the redirect back to the web app.</param>
    public sealed record OAuthCompleteRequest(Dictionary<string, string>? Params);

    /// <summary>What gets sealed and stored for a new or replaced connection.</summary>
    private sealed record NewCredentials(
        string CredentialType,
        string? ClientId,
        string? AccessToken,
        string? ApiSecret,
        string? RefreshToken,
        DateTimeOffset? AccessTokenExpiresAt,
        string? GrantedScopes,
        ShopifyLocation? Location = null,
        string? CustomerDetails = null);

    public static IEndpointRouteBuilder MapShopifyEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/integrations/shopify").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] ShopifyOAuth oauth,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, secrets, oauth, connection, cancellationToken));
        }).RequirePermission("orders:view", "organization:manage", "apps:manage");

        group.MapPut("/", async (
            HttpContext http,
            ClaimsPrincipal user,
            [FromBody] ConnectRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IShopifyClient shopify,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] ShopifyOAuth oauth,
            [FromServices] IConfiguration configuration,
            [FromServices] ShopifyStock stock,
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

            var facilityId = await StorefrontImportEndpoints.ResolveFacilityAsync(dataSource, orgId, request.FacilityId, cancellationToken);
            if (facilityId is null)
            {
                return EndpointHelpers.Invalid("facilityId", "Choose an active facility for Shopify orders.");
            }

            var locationId = clientId is null ? null : EndpointHelpers.TrimOrNull(request.LocationId);
            string token;
            ShopifyShop shop;
            StoreCheck? store = null;
            try
            {
                token = clientId is null
                    ? legacyToken!
                    : (await shopify.RequestAccessTokenAsync(domain, clientId, apiSecret, cancellationToken)).Token;
                shop = await shopify.GetShopAsync(domain, token, cancellationToken);
                if (locationId is not null)
                {
                    store = await CheckStoreAsync(shopify, domain, token, cancellationToken);
                }
            }
            catch (ShopifyApiException exception)
            {
                return Rejected(exception);
            }

            if (store?.Missing.Count > 0)
            {
                return MissingPermissions(store.Missing);
            }

            var location = store?.Locations.FirstOrDefault(l => l.Id == locationId);
            if (store is not null && location is null)
            {
                return NoSuchLocation();
            }

            var credentials = clientId is null
                ? new NewCredentials(CredentialTypes.CustomAppToken, null, legacyToken, apiSecret, null, null, null)
                : new NewCredentials(CredentialTypes.ClientCredentials, clientId, null, apiSecret, null, null,
                    store is null ? null : Clip(string.Join(',', store.Granted), 500), location, store?.CustomerDetails);
            return await SaveConnectionAsync(
                http, user, dataSource, secrets, shopify, tokens, oauth, stock, configuration, loggerFactory,
                orgId, domain, shop, token, facilityId.Value, request.AutoConfirm ?? true, credentials, cancellationToken);
        }).RequirePermission("apps:manage");

        group.MapPost("/oauth/start", async (
            ClaimsPrincipal user,
            [FromBody] OAuthStartRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] ShopifyOAuth oauth,
            CancellationToken cancellationToken) =>
        {
            if (!secrets.IsConfigured || !oauth.IsConfigured)
            {
                return OAuthNotConfigured();
            }

            var orgId = tenant.FarmId.Value;
            var domain = NormalizeShopDomain(request.ShopDomain);
            if (domain is null)
            {
                return EndpointHelpers.Invalid("shopDomain", "Enter your store's .myshopify.com address, for example green-leaf.myshopify.com.");
            }

            var facilityId = await StorefrontImportEndpoints.ResolveFacilityAsync(dataSource, orgId, request.FacilityId, cancellationToken);
            if (facilityId is null)
            {
                return EndpointHelpers.Invalid("facilityId", "Choose an active facility for Shopify orders.");
            }

            var callerId = OrganizationAuthorization.CallerId(user);
            if (callerId is null)
            {
                return Results.Unauthorized();
            }

            var state = oauth.SignState(orgId, callerId.Value, domain, facilityId, request.AutoConfirm ?? true, DateTimeOffset.UtcNow);
            return Results.Ok(new { authorizeUrl = oauth.AuthorizeUrl(domain, state) });
        }).RequirePermission("apps:manage");

        group.MapPost("/oauth/complete", async (
            HttpContext http,
            ClaimsPrincipal user,
            [FromBody] OAuthCompleteRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IShopifyClient shopify,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] ShopifyOAuth oauth,
            [FromServices] IConfiguration configuration,
            [FromServices] ShopifyStock stock,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!secrets.IsConfigured || !oauth.IsConfigured)
            {
                return OAuthNotConfigured();
            }

            var query = request.Params ?? [];
            if (query.Count > 20 || !oauth.IsValidQuerySignature(query))
            {
                return Results.Problem(
                    "Shopify's reply could not be verified. Start connecting again from Settings.",
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Shopify sign-in not verified");
            }

            var state = oauth.ReadState(query.GetValueOrDefault("state"), DateTimeOffset.UtcNow);
            if (state is null)
            {
                return Results.Problem(
                    "This Shopify sign-in has expired. Start connecting again from Settings.",
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Shopify sign-in expired");
            }

            var orgId = tenant.FarmId.Value;
            if (state.OrganizationId != orgId || state.UserId != OrganizationAuthorization.CallerId(user))
            {
                return Results.Problem(
                    "This Shopify sign-in was started by someone else or for another farm. Start connecting again.",
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Shopify sign-in belongs to someone else");
            }

            var domain = NormalizeShopDomain(query.GetValueOrDefault("shop"));
            var code = EndpointHelpers.TrimOrNull(query.GetValueOrDefault("code"));
            if (domain is null || domain != state.ShopDomain || code is null)
            {
                return Results.Problem(
                    "Shopify sent back a different store than the one you started with. Start connecting again.",
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Shopify sign-in did not match");
            }

            var facilityId = await StorefrontImportEndpoints.ResolveFacilityAsync(dataSource, orgId, state.FacilityId, cancellationToken);
            if (facilityId is null)
            {
                return EndpointHelpers.Invalid("facilityId", "Choose an active facility for Shopify orders.");
            }

            ShopifyOAuthToken granted;
            ShopifyShop shop;
            try
            {
                granted = await shopify.ExchangeCodeAsync(domain, oauth.ClientId!, oauth.ClientSecret!, code, cancellationToken);
                var missing = oauth.MissingScopes(granted.Scope);
                if (missing.Count > 0)
                {
                    return Results.Problem(
                        $"Shopify did not grant {string.Join(", ", missing)}. Connect again and approve every permission.",
                        statusCode: StatusCodes.Status400BadRequest,
                        title: "Shopify permissions missing");
                }

                shop = await shopify.GetShopAsync(domain, granted.AccessToken, cancellationToken);
            }
            catch (ShopifyApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest, title: "Shopify rejected the connection");
            }

            var credentials = new NewCredentials(
                CredentialTypes.OAuth, null, granted.AccessToken, null, granted.RefreshToken, granted.ExpiresAt, Clip(granted.Scope, 500));
            return await SaveConnectionAsync(
                http, user, dataSource, secrets, shopify, tokens, oauth, stock, configuration, loggerFactory,
                orgId, domain, shop, granted.AccessToken, facilityId.Value, state.AutoConfirm, credentials, cancellationToken);
        }).RequirePermission("apps:manage");

        group.MapPatch("/", async (
            [FromBody] UpdateRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IShopifyClient shopify,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] ShopifyOAuth oauth,
            [FromServices] ShopifyStock stock,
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
                var resolved = await StorefrontImportEndpoints.ResolveFacilityAsync(dataSource, orgId, requested, cancellationToken);
                if (resolved is null)
                {
                    return EndpointHelpers.Invalid("facilityId", "Choose an active facility for Shopify orders.");
                }

                facilityId = resolved.Value;
            }

            ShopifyLocation? location = null;
            if (EndpointHelpers.TrimOrNull(request.LocationId) is { } locationId)
            {
                try
                {
                    var token = await AccessTokenAsync(new TokenSource(shopify, secrets, tokens, oauth, dataSource), connection, cancellationToken);
                    location = (await shopify.ListLocationsAsync(connection.ShopDomain, token, cancellationToken)).FirstOrDefault(l => l.Id == locationId);
                }
                catch (ShopifyApiException exception)
                {
                    return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Couldn't read your Shopify locations");
                }

                if (location is null)
                {
                    return NoSuchLocation();
                }

                if (location.Id != connection.LocationId && !await stock.StopSharingAsync(connection, anyway: false, cancellationToken))
                {
                    return ShopifyNotTold();
                }
            }

            await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    update public.integration_connections
                    set auto_confirm = @auto_confirm, facility_id = @facility_id, tell_when_sent = @tell_when_sent,
                        location_id = coalesce(@location_id, location_id), location_name = coalesce(@location_name, location_name)
                    where id = @id
                    """;
                cmd.Parameters.AddTyped("location_id", NpgsqlDbType.Varchar, location?.Id);
                cmd.Parameters.AddTyped("location_name", NpgsqlDbType.Varchar, location?.Name);
                cmd.Parameters.AddWithValue("id", connection.Id);
                cmd.Parameters.AddWithValue("auto_confirm", request.AutoConfirm ?? connection.AutoConfirm);
                cmd.Parameters.AddWithValue("tell_when_sent", request.TellWhenSent ?? connection.TellWhenSent);
                cmd.Parameters.AddWithValue("facility_id", facilityId);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            var saved = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, secrets, oauth, saved, cancellationToken));
        }).RequirePermission("apps:manage");

        group.MapDelete("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IShopifyClient shopify,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] ShopifyOAuth oauth,
            [FromServices] ShopifyStock stock,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken,
            bool anyway = false) =>
        {
            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            if (connection is null)
            {
                return Results.NoContent();
            }

            if (!await stock.StopSharingAsync(connection, anyway, cancellationToken))
            {
                return ShopifyNotTold();
            }

            var credentials = new TokenSource(shopify, secrets, tokens, oauth, dataSource);
            await RemoveWebhooksAsync(credentials, connection, loggerFactory, cancellationToken);
            if (connection.CredentialType == CredentialTypes.OAuth)
            {
                await RevokeAppAsync(credentials, connection, loggerFactory, cancellationToken);
            }

            tokens.Forget(connection.Id);
            await DisconnectAsync(dataSource, connection, removedInShop: false, cancellationToken);
            return Results.NoContent();
        }).RequirePermission("apps:manage");

        // One page of the store's products, to choose from. Nothing is saved here.
        group.MapGet("/products", async (
            string? cursor,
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

            if (cursor?.Length > MaxCursorLength)
            {
                return EndpointHelpers.Invalid(nameof(cursor), "Start the list again.");
            }

            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            try
            {
                var token = await AccessTokenAsync(new TokenSource(shopify, secrets, tokens, oauth, dataSource), connection, cancellationToken);
                var page = await shopify.ListProductsAsync(connection.ShopDomain, token, EndpointHelpers.TrimOrNull(cursor), cancellationToken);
                var linked = await LinkedSizesAsync(
                    dataSource, connection, [.. page.Products.SelectMany(p => p.Variants).Select(v => v.ExternalKey).Distinct()], cancellationToken);
                return Results.Ok(new
                {
                    page.Products,
                    page.NextCursor,
                    page.Total,
                    page.Currency,
                    page.TaxesIncluded,
                    linked,
                });
            }
            catch (ShopifyApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Couldn't read your Shopify products");
            }
        }).RequirePermission("crops:manage");

        group.MapPost("/sync", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IShopifyClient shopify,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] ShopifyOAuth oauth,
            [FromServices] ShopifyOrders orders,
            [FromServices] IConfiguration configuration,
            [FromServices] TimeProvider time,
            CancellationToken cancellationToken) =>
        {
            var budget = StorefrontProviders.SyncBudget(configuration);
            var started = time.GetTimestamp();
            if (!secrets.IsConfigured)
            {
                return NotConfigured();
            }

            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            try
            {
                var token = await AccessTokenAsync(new TokenSource(shopify, secrets, tokens, oauth, dataSource), connection, cancellationToken);
                var result = await orders.BringInAsync(connection, token, started, budget, cancellationToken);
                await orders.AnsweredAsync(connection.Id, cancellationToken);
                return Results.Ok(new
                {
                    imported = result.Counts[ImportStatuses.Imported],
                    needsMapping = result.Counts[ImportStatuses.NeedsMapping],
                    failed = result.Counts[ImportStatuses.Failed],
                    skipped = result.Counts[ImportStatuses.Skipped],
                    alreadyImported = result.AlreadyImported,
                    complete = result.IsComplete,
                });
            }
            catch (ShopifyApiException exception)
            {
                await SetSyncStateAsync(dataSource, connection.Id, null, exception.Message, cancellationToken);
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Shopify sync failed");
            }
        }).RequirePermission("orders:create");

        group.MapStorefrontImportRoutes(StorefrontProviders.Shopify);
        MapStoreRoutes(group);
        MapStockRoutes(group);

        app.MapPost("/api/v1/integrations/shopify/webhooks/{connectionId:guid}", async (
            Guid connectionId,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] ShopifyOAuth oauth,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] ShopifyOrders orders,
            [FromServices] ShopifyStock stock,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (http.Request.ContentLength is > MaxWebhookBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            var body = await StorefrontImportEndpoints.ReadBodyAsync(http.Request, MaxWebhookBytes, cancellationToken);
            if (body is null)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            var connection = secrets.IsConfigured ? await LoadByIdAsync(dataSource, connectionId, cancellationToken) : null;
            if (connection is null)
            {
                return Results.StatusCode(StatusCodes.Status410Gone);
            }

            string? signingSecret;
            try
            {
                signingSecret = connection.CredentialType == CredentialTypes.OAuth
                    ? oauth.ClientSecret
                    : secrets.Open(connection.ApiSecret!, SecretContext(connection.OrganizationId));
            }
            catch (CryptographicException)
            {
                return Results.Unauthorized();
            }

            if (signingSecret is null
                || !IsValidSignature(body, http.Request.Headers["X-Shopify-Hmac-Sha256"].ToString(), signingSecret))
            {
                return Results.Unauthorized();
            }

            var shopHeader = http.Request.Headers["X-Shopify-Shop-Domain"].ToString();
            if (!string.Equals(shopHeader, connection.ShopDomain, StringComparison.OrdinalIgnoreCase))
            {
                return Results.Unauthorized();
            }

            var topic = http.Request.Headers["X-Shopify-Topic"].ToString().ToLowerInvariant();
            if (topic == ShopifyAlerts.Uninstalled)
            {
                // Shopify keeps trying for hours when we don't answer. By then the app may have been added again.
                if (connection.ConnectedAt is { } connectedAt
                    && DateTimeOffset.TryParse(http.Request.Headers["X-Shopify-Triggered-At"].ToString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var removedAt)
                    && removedAt < connectedAt)
                {
                    return Results.Ok();
                }

                tokens.Forget(connection.Id);
                await DisconnectAsync(dataSource, connection, removedInShop: true, cancellationToken);
                return Results.Ok();
            }

            if (ShopifyAlerts.OrderChanges.Contains(topic))
            {
                if (connection.Follows)
                {
                    await orders.HeardAsync(connection, cancellationToken);
                }

                return Results.Ok();
            }

            if (topic is not (ShopifyAlerts.NewOrder or ShopifyAlerts.Stock))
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

            if (topic == ShopifyAlerts.Stock)
            {
                await stock.HeardAsync(connection, payload, cancellationToken);
                return Results.Ok();
            }

            if (await orders.PlacedAsync(connection, payload, cancellationToken) is { Status: ImportStatuses.Failed } outcome)
            {
                loggerFactory.CreateLogger(typeof(ShopifyEndpoints)).LogWarning(
                    "Shopify webhook order for connection {ConnectionId} was recorded as failed: {Error}", connection.Id, outcome.Error);
            }

            return Results.Ok();
        }).AllowAnonymous().DisableAntiforgery();

        // Shopify's mandatory privacy webhooks for public apps, configured once on
        // the app (not per store) and signed with the app's client secret.
        app.MapPost("/api/v1/integrations/shopify/compliance", async (
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ShopifyOAuth oauth,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (http.Request.ContentLength is > MaxWebhookBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            var body = await StorefrontImportEndpoints.ReadBodyAsync(http.Request, MaxWebhookBytes, cancellationToken);
            if (body is null)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            if (oauth.ClientSecret is null
                || !IsValidSignature(body, http.Request.Headers["X-Shopify-Hmac-Sha256"].ToString(), oauth.ClientSecret))
            {
                return Results.Unauthorized();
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

            var shopDomain = NormalizeShopDomain(
                payload.TryGetProperty("shop_domain", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null);
            var topic = http.Request.Headers["X-Shopify-Topic"].ToString().ToLowerInvariant();
            var logger = loggerFactory.CreateLogger(typeof(ShopifyEndpoints));
            if (shopDomain is null)
            {
                return Results.Ok();
            }

            switch (topic)
            {
                case "shop/redact":
                    await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
                    await using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = """
                            delete from public.integration_connections
                            where provider = 'shopify' and shop_domain = @domain
                            returning id
                            """;
                        cmd.Parameters.AddWithValue("domain", shopDomain);
                        if (await cmd.ExecuteScalarAsync(cancellationToken) is Guid removed)
                        {
                            tokens.Forget(removed);
                        }
                    }

                    break;

                case "customers/redact":
                    var orderIds = payload.TryGetProperty("orders_to_redact", out var orders) && orders.ValueKind == JsonValueKind.Array
                        ? orders.EnumerateArray()
                            .Select(o => o.ValueKind == JsonValueKind.Number ? o.GetRawText() : o.GetString())
                            .OfType<string>()
                            .ToArray()
                        : [];
                    if (orderIds.Length > 0)
                    {
                        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
                        await using var cmd = conn.CreateCommand();
                        cmd.CommandText = """
                            update public.integration_order_imports i
                            set payload = i.payload - 'customer' - 'email' - 'contact_email' - 'phone'
                                - 'billing_address' - 'shipping_address' - 'note' - 'browser_ip' - 'client_details'
                            from public.integration_connections c
                            where c.id = i.connection_id and c.provider = 'shopify' and c.shop_domain = @domain
                              and i.external_order_id = any(@order_ids)
                            """;
                        cmd.Parameters.AddWithValue("domain", shopDomain);
                        cmd.Parameters.AddWithValue("order_ids", orderIds);
                        await cmd.ExecuteNonQueryAsync(cancellationToken);
                    }

                    break;

                case "customers/data_request":
                    logger.LogInformation("Shopify customer data request received for {ShopDomain}.", shopDomain);
                    break;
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

    /// <summary>Where Shopify sends its alerts about one store.</summary>
    internal static string WebhookAddress(string baseUrl, Guid connectionId) =>
        $"{baseUrl.TrimEnd('/')}/api/v1/integrations/shopify/webhooks/{connectionId}";

    private static IResult NotConfigured() => Results.Problem(
        "Integrations are not set up on this server yet.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Integrations unavailable");

    private static IResult OAuthNotConfigured() => Results.Problem(
        "Connect with Shopify is not set up on this server yet. Use your own Shopify app under Advanced instead.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Connect with Shopify unavailable");

    private static async Task<IResult> SaveConnectionAsync(
        HttpContext http,
        ClaimsPrincipal user,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        IShopifyClient shopify,
        ShopifyAccessTokens tokens,
        ShopifyOAuth oauth,
        ShopifyStock stock,
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        Guid orgId,
        string domain,
        ShopifyShop shop,
        string token,
        Guid facilityId,
        bool autoConfirm,
        NewCredentials credentials,
        CancellationToken cancellationToken)
    {
        var source = new TokenSource(shopify, secrets, tokens, oauth, dataSource);
        var previous = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
        if (previous is not null)
        {
            // Another store or location has its own count, so this one hears the last changes now. New codes work even when the old ones don't.
            if (previous.ShopDomain != domain || previous.LocationId != credentials.Location?.Id)
            {
                await stock.StopSharingAsync(previous, anyway: true, cancellationToken, previous.ShopDomain == domain ? token : null);
            }

            await RemoveWebhooksAsync(source, previous, loggerFactory, cancellationToken);
            if (previous.CredentialType == CredentialTypes.OAuth
                && (previous.ShopDomain != domain || credentials.CredentialType != CredentialTypes.OAuth))
            {
                await RevokeAppAsync(source, previous, loggerFactory, cancellationToken);
            }

            tokens.Forget(previous.Id);
        }

        Guid connectionId;
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);

            // Another store sells other items. The same store finds its links again, even after it was disconnected.
            await using (var forget = EndpointHelpers.Sql(conn, tx, """
                delete from public.integration_shop_items i
                using public.integration_connections c
                where c.organization_id = @org_id and c.provider = 'shopify' and c.shop_domain <> @domain and i.connection_id = c.id
                """))
            {
                forget.Parameters.AddWithValue("org_id", orgId);
                forget.Parameters.AddWithValue("domain", domain);
                await forget.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var cmd = EndpointHelpers.Sql(conn, tx, """
                insert into public.integration_connections
                    (organization_id, provider, shop_domain, shop_name, facility_id, credential_type, client_id,
                     access_token_ciphertext, api_secret_ciphertext, refresh_token_ciphertext, access_token_expires_at,
                     granted_scopes, auto_confirm, webhook_ids, last_synced_at, last_error, created_by,
                     location_id, location_name, customer_details, connected_at)
                values (@org_id, 'shopify', @domain, @shop_name, @facility_id, @credential_type, @client_id,
                        @token, @secret, @refresh, @expires_at, @scopes, @auto_confirm, '{}', null, null, @created_by,
                        @location_id, @location_name, @customer_details, now())
                on conflict (organization_id, provider) do update set
                    shop_domain = excluded.shop_domain,
                    shop_name = excluded.shop_name,
                    facility_id = excluded.facility_id,
                    credential_type = excluded.credential_type,
                    client_id = excluded.client_id,
                    access_token_ciphertext = excluded.access_token_ciphertext,
                    api_secret_ciphertext = excluded.api_secret_ciphertext,
                    refresh_token_ciphertext = excluded.refresh_token_ciphertext,
                    access_token_expires_at = excluded.access_token_expires_at,
                    granted_scopes = excluded.granted_scopes,
                    auto_confirm = excluded.auto_confirm,
                    webhook_ids = '{}',
                    last_synced_at = case
                        when public.integration_connections.shop_domain = excluded.shop_domain
                        then public.integration_connections.last_synced_at end,
                    items_read_at = case
                        when public.integration_connections.shop_domain = excluded.shop_domain
                        then public.integration_connections.items_read_at end,
                    items_reading = null,
                    items_reading_since = null,
                    orders_look_at = now(),
                    orders_looked_at = null,
                    orders_failing_since = null,
                    orders_error = null,
                    location_id = excluded.location_id,
                    location_name = excluded.location_name,
                    customer_details = excluded.customer_details,
                    connected_at = excluded.connected_at,
                    disconnected_at = null,
                    removed_in_shop = false,
                    last_error = null
                returning id
                """);
            cmd.Parameters.AddWithValue("org_id", orgId);
            cmd.Parameters.AddWithValue("domain", domain);
            cmd.Parameters.AddWithValue("shop_name", (object?)Clip(shop.Name, 200) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("facility_id", facilityId);
            cmd.Parameters.AddWithValue("credential_type", credentials.CredentialType);
            cmd.Parameters.AddTyped("client_id", NpgsqlDbType.Varchar, credentials.ClientId);
            cmd.Parameters.AddTyped("token", NpgsqlDbType.Bytea,
                credentials.AccessToken is null ? null : secrets.Seal(credentials.AccessToken, TokenContext(orgId)));
            cmd.Parameters.AddTyped("secret", NpgsqlDbType.Bytea,
                credentials.ApiSecret is null ? null : secrets.Seal(credentials.ApiSecret, SecretContext(orgId)));
            cmd.Parameters.AddTyped("refresh", NpgsqlDbType.Bytea,
                credentials.RefreshToken is null ? null : secrets.Seal(credentials.RefreshToken, RefreshContext(orgId)));
            cmd.Parameters.AddTyped("expires_at", NpgsqlDbType.TimestampTz, credentials.AccessTokenExpiresAt);
            cmd.Parameters.AddTyped("scopes", NpgsqlDbType.Varchar, credentials.GrantedScopes);
            cmd.Parameters.AddWithValue("auto_confirm", autoConfirm);
            cmd.Parameters.AddTyped("created_by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
            cmd.Parameters.AddTyped("location_id", NpgsqlDbType.Varchar, credentials.Location?.Id);
            cmd.Parameters.AddTyped("location_name", NpgsqlDbType.Varchar, credentials.Location?.Name);
            cmd.Parameters.AddTyped("customer_details", NpgsqlDbType.Text, credentials.CustomerDetails);
            connectionId = (Guid)(await cmd.ExecuteScalarAsync(cancellationToken))!;
            await tx.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Problem(
                "This Shopify store is already connected to another farm.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Store already connected");
        }

        var address = WebhookAddress(StorefrontImportEndpoints.PublicBaseUrl(http, configuration), connectionId);
        string? webhookError = null;
        var webhookIds = new List<long>();
        if (!address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            webhookError = "Live order updates need a public HTTPS address; use Sync now to pull orders.";
        }
        else
        {
            try
            {
                // The ones about changes to an order are asked for a moment later, when its orders are read.
                webhookIds.Add(await shopify.CreateWebhookAsync(domain, token, ShopifyAlerts.NewOrder, address, cancellationToken));
                webhookIds.Add(await shopify.CreateWebhookAsync(domain, token, ShopifyAlerts.Uninstalled, address, cancellationToken));
            }
            catch (ShopifyApiException exception) when (webhookIds.Count == 0)
            {
                webhookError = $"Live order updates could not be turned on: {exception.Message} Use Sync now to pull orders.";
            }
            catch (ShopifyApiException exception)
            {
                loggerFactory.CreateLogger(typeof(ShopifyEndpoints)).LogWarning(
                    exception, "Could not subscribe connection {ConnectionId} to app/uninstalled.", connectionId);
            }
        }

        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "update public.integration_connections set webhook_ids = @ids, last_error = @error where id = @id and organization_id = @org_id";
            cmd.Parameters.AddWithValue("id", connectionId);
            cmd.Parameters.AddWithValue("org_id", orgId);
            cmd.Parameters.AddWithValue("ids", webhookIds.ToArray());
            cmd.Parameters.AddWithValue("error", (object?)webhookError ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var saved = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
        return Results.Ok(await StatusAsync(dataSource, secrets, oauth, saved, cancellationToken));
    }

    /// <summary>
    /// The keys go at once. The links and what already came in wait 30 days, so connecting the same store again is
    /// quick and doesn't bring last week's orders in twice. Then <c>private.forget_disconnected_shops</c> deletes them.
    /// </summary>
    private static async Task DisconnectAsync(
        NpgsqlDataSource dataSource, ConnectionRow connection, bool removedInShop, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            update public.integration_connections
            set disconnected_at = now(), removed_in_shop = @removed, client_id = null, access_token_ciphertext = null,
                api_secret_ciphertext = null, refresh_token_ciphertext = null, access_token_expires_at = null,
                webhook_ids = '{}', items_reading = null, items_reading_since = null, last_error = null,
                orders_failing_since = null, orders_error = null
            where id = @id and organization_id = @org_id and disconnected_at is null
            """;
        cmd.Parameters.AddWithValue("id", connection.Id);
        cmd.Parameters.AddWithValue("org_id", connection.OrganizationId);
        cmd.Parameters.AddWithValue("removed", removedInShop);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task RevokeAppAsync(
        TokenSource source,
        ConnectionRow connection,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        try
        {
            var token = await AccessTokenAsync(source, connection, cancellationToken);
            await source.Shopify.RevokeAsync(connection.ShopDomain, token, cancellationToken);
        }
        catch (Exception exception) when (exception is ShopifyApiException or CryptographicException)
        {
            // The farm can still remove the app from Shopify's admin; disconnecting here must not fail.
            loggerFactory.CreateLogger(typeof(ShopifyEndpoints)).LogWarning(
                exception, "Could not uninstall the Shopify app for connection {ConnectionId}.", connection.Id);
        }
    }

    private static IResult NotConnected() => StorefrontImportEndpoints.NotConnected("Shopify");

    private static async Task<object> StatusAsync(
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        ShopifyOAuth oauth,
        ConnectionRow? connection,
        CancellationToken cancellationToken)
    {
        var oauthAvailable = secrets.IsConfigured && oauth.IsConfigured;
        var permissions = ShopifyPermissions.Needed;
        if (connection is null)
        {
            return new
            {
                configured = secrets.IsConfigured,
                oauthAvailable,
                connected = false,
                permissions,
            };
        }

        var summary = await StorefrontImportEndpoints.SummaryAsync(dataSource, connection.Id, cancellationToken);
        var items = await CountItemsAsync(dataSource, connection, cancellationToken);
        return new
        {
            configured = secrets.IsConfigured,
            oauthAvailable,
            connected = true,
            shopDomain = connection.ShopDomain,
            shopName = connection.ShopName,
            credentialType = connection.CredentialType,
            facilityId = connection.FacilityId,
            autoConfirm = connection.AutoConfirm,
            webhookActive = connection.WebhookIds.Length > 0,
            lastSyncedAt = connection.LastSyncedAt,

            // A brand's next look goes on by itself.
            lastError = connection is { Follows: true, LastError: ShopifyOrders.MoreWaiting } ? null : connection.LastError,
            needsMappingCount = summary.NeedsMapping,
            failedCount = summary.Failed,
            importedCount = summary.Imported,
            recentOrders = summary.RecentOrders,
            permissions,
            missingPermissions = ShopifyPermissions.Missing(ShopifyPermissions.Split(connection.GrantedScopes)),
            connection.LocationId,
            connection.LocationName,
            connection.CustomerDetails,
            connection.ConnectedAt,
            connection.ItemsReadAt,
            items,
            stock = await SharedStockAsync(dataSource, connection, cancellationToken),
            orders = connection.Follows ? await OrdersInStepAsync(dataSource, connection, cancellationToken) : null,
        };
    }

    /// <summary>Which of these store items already is a size here, so an import can find it again after a rename.</summary>
    private static async Task<IReadOnlyList<object>> LinkedSizesAsync(
        NpgsqlDataSource dataSource, ConnectionRow connection, string[] keys, CancellationToken cancellationToken)
    {
        if (keys.Length == 0)
        {
            return [];
        }

        await using var cmd = dataSource.CreateCommand("""
            select m.external_key, p.id, p.group_id
            from public.integration_product_mappings m
            join public.products p on p.id = m.product_id and p.organization_id = m.organization_id
            join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id
            where m.connection_id = @connection_id and m.organization_id = @org_id and m.external_key = any(@keys)
              and p.is_active and g.removed_at is null
            """);
        cmd.Parameters
            .AddTyped("connection_id", NpgsqlDbType.Uuid, connection.Id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, connection.OrganizationId)
            .AddTyped("keys", NpgsqlDbType.Array | NpgsqlDbType.Text, keys);
        var linked = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            linked.Add(new { externalKey = reader.GetString(0), sizeId = reader.GetGuid(1), groupId = reader.GetGuid(2) });
        }

        return linked;
    }

    private static async Task RemoveWebhooksAsync(
        TokenSource source,
        ConnectionRow connection,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (connection.WebhookIds.Length == 0 || !source.Secrets.IsConfigured)
        {
            return;
        }

        try
        {
            var token = await AccessTokenAsync(source, connection, cancellationToken);
            foreach (var webhookId in connection.WebhookIds)
            {
                await source.Shopify.DeleteWebhookAsync(connection.ShopDomain, token, webhookId, cancellationToken);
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
