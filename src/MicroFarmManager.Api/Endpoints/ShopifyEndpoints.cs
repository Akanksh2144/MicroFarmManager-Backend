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
    private const int MaxCursorLength = 500;
    private static readonly TimeSpan InitialSyncWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan SyncOverlap = TimeSpan.FromHours(1);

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

    public sealed record UpdateRequest(bool? AutoConfirm, Guid? FacilityId, string? LocationId = null);

    public sealed record OAuthStartRequest(string? ShopDomain, Guid? FacilityId, bool? AutoConfirm);

    /// <param name="Params">Every query parameter Shopify put on the redirect back to the web app.</param>
    public sealed record OAuthCompleteRequest(Dictionary<string, string>? Params);

    public static class CredentialTypes
    {
        public const string OAuth = "oauth";
        public const string ClientCredentials = "client_credentials";
        public const string CustomAppToken = "custom_app_token";
    }

    public const string UninstalledTopic = "app/uninstalled";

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

    private sealed record ConnectionRow(
        Guid Id,
        Guid OrganizationId,
        string ShopDomain,
        string? ShopName,
        Guid FacilityId,
        bool AutoConfirm,
        string CredentialType,
        string? ClientId,
        byte[]? AccessToken,
        byte[]? ApiSecret,
        byte[]? RefreshToken,
        DateTimeOffset? AccessTokenExpiresAt,
        long[] WebhookIds,
        DateTimeOffset? LastSyncedAt,
        string? LastError,
        string? GrantedScopes,
        string? LocationId,
        string? LocationName,
        string? CustomerDetails,
        DateTimeOffset? ItemsReadAt,
        DateTimeOffset? ConnectedAt)
    {
        public StorefrontConnectionTarget Target => new(Id, OrganizationId, FacilityId, AutoConfirm, StorefrontProviders.Shopify);
    }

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
            [FromServices] ShopifyOAuth oauth,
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
                http, user, dataSource, secrets, shopify, tokens, oauth, configuration, loggerFactory,
                orgId, domain, shop, token, facilityId.Value, request.AutoConfirm ?? true, credentials, cancellationToken);
        }).RequirePermission("organization:manage");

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
        }).RequirePermission("organization:manage");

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
                http, user, dataSource, secrets, shopify, tokens, oauth, configuration, loggerFactory,
                orgId, domain, shop, granted.AccessToken, facilityId.Value, state.AutoConfirm, credentials, cancellationToken);
        }).RequirePermission("organization:manage");

        group.MapPatch("/", async (
            [FromBody] UpdateRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IShopifyClient shopify,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] ShopifyOAuth oauth,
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
            }

            await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    update public.integration_connections
                    set auto_confirm = @auto_confirm, facility_id = @facility_id,
                        location_id = coalesce(@location_id, location_id), location_name = coalesce(@location_name, location_name)
                    where id = @id
                    """;
                cmd.Parameters.AddTyped("location_id", NpgsqlDbType.Varchar, location?.Id);
                cmd.Parameters.AddTyped("location_name", NpgsqlDbType.Varchar, location?.Name);
                cmd.Parameters.AddWithValue("id", connection.Id);
                cmd.Parameters.AddWithValue("auto_confirm", request.AutoConfirm ?? connection.AutoConfirm);
                cmd.Parameters.AddWithValue("facility_id", facilityId);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            var saved = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, secrets, oauth, saved, cancellationToken));
        }).RequirePermission("organization:manage");

        group.MapDelete("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IShopifyClient shopify,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] ShopifyOAuth oauth,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            if (connection is null)
            {
                return Results.NoContent();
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
        }).RequirePermission("organization:manage");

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
            [FromServices] StorefrontOrderImporter importer,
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
            var resumePoint = new SyncResumePoint(startedAt);

            try
            {
                var token = await AccessTokenAsync(new TokenSource(shopify, secrets, tokens, oauth, dataSource), connection, cancellationToken);
                string? pageInfo = null;
                for (var page = 0; page < MaxSyncPages && time.GetElapsedTime(started) <= budget; page++)
                {
                    var result = await shopify.ListOrdersAsync(connection.ShopDomain, token, since, pageInfo, cancellationToken);
                    var outOfTime = false;
                    for (var i = 0; i < result.Orders.Count; i++)
                    {
                        var order = result.Orders[i];
                        if (time.GetElapsedTime(started) > budget)
                        {
                            outOfTime = true;
                            resumePoint.Unfinished(result.Orders.Skip(i).Select(ShopifyOrder.ProviderCreatedAt));
                            break;
                        }

                        var outcome = await importer.ImportAsync(connection.Target, order, cancellationToken);
                        if (outcome.AlreadyRecorded)
                        {
                            alreadyImported++;
                        }
                        else
                        {
                            counts[outcome.Status]++;
                        }

                        resumePoint.Finished(ShopifyOrder.ProviderCreatedAt(order));
                    }

                    if (outOfTime)
                    {
                        break;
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
                complete ? startedAt : resumePoint.Value,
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

        group.MapStorefrontImportRoutes(StorefrontProviders.Shopify);
        MapStoreRoutes(group);

        app.MapPost("/api/v1/integrations/shopify/webhooks/{connectionId:guid}", async (
            Guid connectionId,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] ShopifyOAuth oauth,
            [FromServices] ShopifyAccessTokens tokens,
            [FromServices] StorefrontOrderImporter importer,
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

            var topic = http.Request.Headers["X-Shopify-Topic"].ToString();
            if (string.Equals(topic, UninstalledTopic, StringComparison.OrdinalIgnoreCase))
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

            if (!string.Equals(topic, WebhookTopic, StringComparison.OrdinalIgnoreCase))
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

    private static string TokenContext(Guid organizationId) => $"{organizationId}:shopify:access_token";

    private static string SecretContext(Guid organizationId) => $"{organizationId}:shopify:api_secret";

    private static string RefreshContext(Guid organizationId) => $"{organizationId}:shopify:refresh_token";

    private static IResult NotConfigured() => Results.Problem(
        "Integrations are not set up on this server yet.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Integrations unavailable");

    private static IResult OAuthNotConfigured() => Results.Problem(
        "Connect with Shopify is not set up on this server yet. Use your own Shopify app under Advanced instead.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Connect with Shopify unavailable");

    /// <summary>Everything needed to get a working Admin API token for a stored connection.</summary>
    private sealed record TokenSource(
        IShopifyClient Shopify,
        SecretBox Secrets,
        ShopifyAccessTokens Tokens,
        ShopifyOAuth OAuth,
        NpgsqlDataSource DataSource);

    private static async Task<IResult> SaveConnectionAsync(
        HttpContext http,
        ClaimsPrincipal user,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        IShopifyClient shopify,
        ShopifyAccessTokens tokens,
        ShopifyOAuth oauth,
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

        var address = $"{StorefrontImportEndpoints.PublicBaseUrl(http, configuration)}/api/v1/integrations/shopify/webhooks/{connectionId}";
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
                webhookIds.Add(await shopify.CreateWebhookAsync(domain, token, WebhookTopic, address, cancellationToken));
                webhookIds.Add(await shopify.CreateWebhookAsync(domain, token, UninstalledTopic, address, cancellationToken));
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
                webhook_ids = '{}', items_reading = null, items_reading_since = null, last_error = null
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
            lastError = connection.LastError,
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

    private static Task<ConnectionRow?> LoadByOrganizationAsync(NpgsqlDataSource dataSource, Guid organizationId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "organization_id = @key and provider = 'shopify' and disconnected_at is null", organizationId, cancellationToken);

    private static Task<ConnectionRow?> LoadByIdAsync(NpgsqlDataSource dataSource, Guid connectionId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "id = @key and provider = 'shopify' and disconnected_at is null", connectionId, cancellationToken);

    private static async Task<ConnectionRow?> LoadAsync(NpgsqlDataSource dataSource, string where, Guid key, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            select id, organization_id, shop_domain, shop_name, facility_id, auto_confirm, credential_type, client_id,
                   access_token_ciphertext, api_secret_ciphertext, refresh_token_ciphertext, access_token_expires_at,
                   webhook_ids, last_synced_at, last_error, granted_scopes, location_id, location_name, customer_details,
                   items_read_at, connected_at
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
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetFieldValue<byte[]>(8),
            reader.IsDBNull(9) ? null : reader.GetFieldValue<byte[]>(9),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<byte[]>(10),
            reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
            reader.GetFieldValue<long[]>(12),
            reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13),
            reader.IsDBNull(14) ? null : reader.GetString(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.IsDBNull(16) ? null : reader.GetString(16),
            reader.IsDBNull(17) ? null : reader.GetString(17),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            reader.IsDBNull(19) ? null : reader.GetFieldValue<DateTimeOffset>(19),
            reader.IsDBNull(20) ? null : reader.GetFieldValue<DateTimeOffset>(20));
    }

    private static Task<string> AccessTokenAsync(TokenSource source, ConnectionRow connection, CancellationToken cancellationToken)
    {
        var secrets = source.Secrets;
        if (connection.CredentialType == CredentialTypes.ClientCredentials)
        {
            var clientSecret = secrets.Open(connection.ApiSecret!, SecretContext(connection.OrganizationId));
            return source.Tokens.GetAsync(
                source.Shopify, connection.Id, connection.ShopDomain, connection.ClientId!, clientSecret, cancellationToken);
        }

        if (connection.CredentialType == CredentialTypes.OAuth && IsExpiring(connection.AccessTokenExpiresAt))
        {
            return RefreshOAuthTokenAsync(source, connection, cancellationToken);
        }

        return Task.FromResult(secrets.Open(connection.AccessToken!, TokenContext(connection.OrganizationId)));
    }

    private static bool IsExpiring(DateTimeOffset? expiresAt) =>
        expiresAt is { } at && at - TimeSpan.FromMinutes(5) <= DateTimeOffset.UtcNow;

    /// <summary>
    /// Refresh tokens are single use, so the row is locked while refreshing:
    /// a concurrent caller waits, then finds the fresh token already saved.
    /// </summary>
    private static async Task<string> RefreshOAuthTokenAsync(TokenSource source, ConnectionRow connection, CancellationToken cancellationToken)
    {
        var orgId = connection.OrganizationId;
        await using var conn = await source.DataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        byte[] accessToken;
        byte[]? refreshToken;
        DateTimeOffset? expiresAt;
        await using (var select = EndpointHelpers.Sql(conn, tx, """
            select access_token_ciphertext, refresh_token_ciphertext, access_token_expires_at
            from public.integration_connections
            where id = @id and disconnected_at is null
            for update
            """))
        {
            select.Parameters.AddWithValue("id", connection.Id);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new ShopifyApiException("Shopify is no longer connected.");
            }

            accessToken = reader.GetFieldValue<byte[]>(0);
            refreshToken = reader.IsDBNull(1) ? null : reader.GetFieldValue<byte[]>(1);
            expiresAt = reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2);
        }

        if (!IsExpiring(expiresAt))
        {
            return source.Secrets.Open(accessToken, TokenContext(orgId));
        }

        if (refreshToken is null)
        {
            throw new ShopifyApiException("Shopify's access has expired. Disconnect and connect Shopify again.");
        }

        var refreshed = await source.Shopify.RefreshTokenAsync(
            connection.ShopDomain,
            source.OAuth.ClientId ?? throw new ShopifyApiException("Connect with Shopify is not set up on this server."),
            source.OAuth.ClientSecret!,
            source.Secrets.Open(refreshToken, RefreshContext(orgId)),
            cancellationToken);

        await using (var update = EndpointHelpers.Sql(conn, tx, """
            update public.integration_connections
            set access_token_ciphertext = @token,
                refresh_token_ciphertext = coalesce(@refresh, refresh_token_ciphertext),
                access_token_expires_at = @expires_at
            where id = @id and disconnected_at is null
            """))
        {
            update.Parameters.AddWithValue("id", connection.Id);
            update.Parameters.AddWithValue("token", source.Secrets.Seal(refreshed.AccessToken, TokenContext(orgId)));
            update.Parameters.AddTyped("refresh", NpgsqlDbType.Bytea,
                refreshed.RefreshToken is null ? null : source.Secrets.Seal(refreshed.RefreshToken, RefreshContext(orgId)));
            update.Parameters.AddTyped("expires_at", NpgsqlDbType.TimestampTz, refreshed.ExpiresAt);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return refreshed.AccessToken;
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
            set last_synced_at = greatest(last_synced_at, @synced_at), last_error = @error
            where id = @id
            """;
        cmd.Parameters.AddWithValue("id", connectionId);
        cmd.Parameters.AddTyped("synced_at", NpgsqlDbType.TimestampTz, syncedAt);
        cmd.Parameters.AddWithValue("error", (object?)error ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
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
