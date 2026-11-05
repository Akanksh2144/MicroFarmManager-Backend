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
/// WooCommerce connection for one farm. The store owner approves MicroFarm
/// Manager on their own WordPress admin; WooCommerce posts REST API keys to
/// <c>/oauth/callback</c>, which holds them (encrypted) until the web app calls
/// <c>/oauth/complete</c> to check them, save the connection and subscribe to
/// order webhooks. Orders then arrive by signed webhook or "Sync now" and go
/// through the same import queue as Shopify.
/// </summary>
public static partial class WooCommerceEndpoints
{
    public const string CredentialType = "woocommerce_keys";
    public static readonly string[] WebhookTopics = ["order.created", "order.updated"];
    private const int MaxWebhookBytes = 1_048_576;
    private const int MaxCallbackBytes = 16_384;
    private const int MaxSyncPages = 10;
    private static readonly TimeSpan InitialSyncWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan SyncOverlap = TimeSpan.FromHours(1);
    private static readonly TimeSpan PendingLifetime = TimeSpan.FromHours(1);

    public sealed record OAuthStartRequest(string? StoreUrl, Guid? FacilityId, bool? AutoConfirm);

    /// <param name="UserId">The <c>user_id</c> WooCommerce put on the return URL: our signed state.</param>
    /// <param name="Success">WooCommerce's <c>success</c> flag: "1" when the store owner approved.</param>
    public sealed record OAuthCompleteRequest(string? UserId, string? Success);

    public sealed record UpdateRequest(bool? AutoConfirm, Guid? FacilityId);

    private sealed record ConnectionRow(
        Guid Id,
        Guid OrganizationId,
        string StoreAddress,
        string? StoreName,
        Guid FacilityId,
        bool AutoConfirm,
        byte[] ConsumerKey,
        byte[] ConsumerSecret,
        byte[]? WebhookSecret,
        long[] WebhookIds,
        DateTimeOffset? LastSyncedAt,
        string? LastError)
    {
        public StorefrontConnectionTarget Target => new(Id, OrganizationId, FacilityId, AutoConfirm, StorefrontProviders.WooCommerce);
    }

    public static IEndpointRouteBuilder MapWooCommerceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/integrations/woocommerce").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, secrets, connection, cancellationToken));
        }).RequirePermission("orders:view", "organization:manage");

        group.MapPost("/oauth/start", async (
            HttpContext http,
            ClaimsPrincipal user,
            [FromBody] OAuthStartRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] WooCommerceAuth auth,
            [FromServices] IWooCommerceClient woo,
            [FromServices] IConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            if (!auth.IsConfigured)
            {
                return NotConfigured();
            }

            var orgId = tenant.FarmId.Value;
            var address = NormalizeStoreAddress(request.StoreUrl);
            if (address is null)
            {
                return EndpointHelpers.Invalid("storeUrl", "Enter your store's web address, for example greenleaf.com.");
            }

            var facilityId = await StorefrontImportEndpoints.ResolveFacilityAsync(dataSource, orgId, request.FacilityId, cancellationToken);
            if (facilityId is null)
            {
                return EndpointHelpers.Invalid("facilityId", "Choose an active facility for WooCommerce orders.");
            }

            var callerId = OrganizationAuthorization.CallerId(user);
            if (callerId is null)
            {
                return Results.Unauthorized();
            }

            var callbackUrl = $"{StorefrontImportEndpoints.PublicBaseUrl(http, configuration)}/api/v1/integrations/woocommerce/oauth/callback";
            var returnBase = ReturnBase(http, configuration);
            if (!callbackUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || returnBase is null)
            {
                return NotConfigured();
            }

            WooCommerceStore store;
            try
            {
                store = await woo.GetStoreAsync(address, cancellationToken);
            }
            catch (WooCommerceApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest, title: "WooCommerce store not reachable");
            }

            var storeAddress = NormalizeStoreAddress(store.Address) ?? address;
            var state = auth.SignState(orgId, callerId.Value, storeAddress, facilityId, request.AutoConfirm ?? true, DateTimeOffset.UtcNow);
            return Results.Ok(new
            {
                authorizeUrl = WooCommerceAuth.AuthorizeUrl(storeAddress, state, $"{returnBase}/integrations/woocommerce/callback", callbackUrl),
            });
        }).RequirePermission("organization:manage");

        // WooCommerce posts the new keys here from the store's server before
        // sending the store owner back. Anything but 200 makes WooCommerce
        // delete the key and show the owner an error.
        app.MapPost("/api/v1/integrations/woocommerce/oauth/callback", async (
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] WooCommerceAuth auth,
            CancellationToken cancellationToken) =>
        {
            if (!auth.IsConfigured)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            var body = await StorefrontImportEndpoints.ReadBodyAsync(http.Request, MaxCallbackBytes, cancellationToken);
            if (body is null)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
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

            if (payload.ValueKind != JsonValueKind.Object)
            {
                return Results.BadRequest();
            }

            var state = auth.ReadState(JsonText(payload, "user_id"), DateTimeOffset.UtcNow);
            var key = JsonText(payload, "consumer_key");
            var secret = JsonText(payload, "consumer_secret");
            var permissions = JsonText(payload, "key_permissions");
            if (state is null || key is null || secret is null || key.Length > 255 || secret.Length > 255)
            {
                return Results.BadRequest();
            }

            if (permissions is not null && !string.Equals(permissions, WooCommerceAuth.Scope, StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest();
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using (var cleanup = conn.CreateCommand())
            {
                cleanup.CommandText = "delete from public.integration_pending_credentials where created_at < now() - @age";
                cleanup.Parameters.AddWithValue("age", PendingLifetime);
                await cleanup.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                insert into public.integration_pending_credentials
                    (nonce, organization_id, provider, external_key_id, access_token_ciphertext, api_secret_ciphertext, key_permissions)
                values (@nonce, @org_id, 'woocommerce', @key_id, @key, @secret, @permissions)
                on conflict (nonce) do update set
                    external_key_id = excluded.external_key_id,
                    access_token_ciphertext = excluded.access_token_ciphertext,
                    api_secret_ciphertext = excluded.api_secret_ciphertext,
                    key_permissions = excluded.key_permissions,
                    created_at = now()
                """;
            cmd.Parameters.AddWithValue("nonce", state.Nonce);
            cmd.Parameters.AddWithValue("org_id", state.OrganizationId);
            cmd.Parameters.AddTyped("key_id", NpgsqlDbType.Varchar, Clip(JsonText(payload, "key_id"), 64));
            cmd.Parameters.AddWithValue("key", secrets.Seal(key, PendingContext(state, "consumer_key")));
            cmd.Parameters.AddWithValue("secret", secrets.Seal(secret, PendingContext(state, "consumer_secret")));
            cmd.Parameters.AddTyped("permissions", NpgsqlDbType.Varchar, Clip(permissions, 20));
            try
            {
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
            {
                return Results.BadRequest();
            }

            return Results.Ok(new { received = true });
        }).AllowAnonymous().DisableAntiforgery();

        group.MapPost("/oauth/complete", async (
            HttpContext http,
            ClaimsPrincipal user,
            [FromBody] OAuthCompleteRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] WooCommerceAuth auth,
            [FromServices] IWooCommerceClient woo,
            [FromServices] IConfiguration configuration,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!auth.IsConfigured)
            {
                return NotConfigured();
            }

            var state = auth.ReadState(request.UserId, DateTimeOffset.UtcNow);
            if (state is null)
            {
                return Results.Problem(
                    "This WooCommerce approval has expired. Start connecting again from Settings.",
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "WooCommerce approval expired");
            }

            var orgId = tenant.FarmId.Value;
            if (state.OrganizationId != orgId || state.UserId != OrganizationAuthorization.CallerId(user))
            {
                return Results.Problem(
                    "This WooCommerce approval was started by someone else or for another farm. Start connecting again.",
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "WooCommerce approval belongs to someone else");
            }

            var pending = await TakePendingAsync(dataSource, secrets, state, cancellationToken);
            if (request.Success != "1" || pending is null)
            {
                return Results.Problem(
                    request.Success == "1"
                        ? "WooCommerce did not send MicroFarm Manager's keys. Start connecting again from Settings."
                        : "The store owner did not approve MicroFarm Manager in WooCommerce.",
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "WooCommerce not approved");
            }

            var facilityId = await StorefrontImportEndpoints.ResolveFacilityAsync(dataSource, orgId, state.FacilityId, cancellationToken);
            if (facilityId is null)
            {
                return EndpointHelpers.Invalid("facilityId", "Choose an active facility for WooCommerce orders.");
            }

            WooCommerceStore store;
            try
            {
                await woo.VerifyCredentialsAsync(state.StoreAddress, pending.Credentials, cancellationToken);
                store = await woo.GetStoreAsync(state.StoreAddress, cancellationToken);
            }
            catch (WooCommerceApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest, title: "WooCommerce rejected the connection");
            }

            return await SaveConnectionAsync(
                http, user, dataSource, secrets, woo, configuration, loggerFactory, orgId, state.StoreAddress, store.Name,
                facilityId.Value, state.AutoConfirm, pending, cancellationToken);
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
                var resolved = await StorefrontImportEndpoints.ResolveFacilityAsync(dataSource, orgId, requested, cancellationToken);
                if (resolved is null)
                {
                    return EndpointHelpers.Invalid("facilityId", "Choose an active facility for WooCommerce orders.");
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
            [FromServices] IWooCommerceClient woo,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            if (connection is null)
            {
                return Results.NoContent();
            }

            await RemoveWebhooksAsync(woo, secrets, connection, loggerFactory, cancellationToken);
            await DeleteConnectionAsync(dataSource, connection.Id, connection.OrganizationId, cancellationToken);
            return Results.NoContent();
        }).RequirePermission("organization:manage");

        group.MapPost("/sync", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IWooCommerceClient woo,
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
                var credentials = Credentials(secrets, connection);
                for (var page = 1; page <= MaxSyncPages && time.GetElapsedTime(started) <= budget; page++)
                {
                    var result = await woo.ListOrdersAsync(connection.StoreAddress, credentials, since, page, cancellationToken);
                    var outOfTime = false;
                    for (var i = 0; i < result.Orders.Count; i++)
                    {
                        var order = result.Orders[i];
                        if (time.GetElapsedTime(started) > budget)
                        {
                            outOfTime = true;
                            resumePoint.Unfinished(result.Orders.Skip(i).Select(WooCommerceOrder.ProviderCreatedAt));
                            break;
                        }

                        if (!WooCommerceOrder.IsAwaitingCheckout(order))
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

                        resumePoint.Finished(WooCommerceOrder.ProviderCreatedAt(order));
                    }

                    if (outOfTime)
                    {
                        break;
                    }

                    if (!result.HasMore)
                    {
                        complete = true;
                        break;
                    }
                }
            }
            catch (Exception exception) when (exception is WooCommerceApiException or CryptographicException)
            {
                var message = exception is WooCommerceApiException ? exception.Message : "The stored WooCommerce keys could not be read. Connect the store again.";
                await SetSyncStateAsync(dataSource, connection.Id, null, message, cancellationToken);
                return Results.Problem(message, statusCode: StatusCodes.Status502BadGateway, title: "WooCommerce sync failed");
            }

            await SetSyncStateAsync(
                dataSource,
                connection.Id,
                complete ? startedAt : resumePoint.Value,
                complete ? null : "More orders are waiting in WooCommerce; run Sync now again.",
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

        group.MapPost("/catalog", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IWooCommerceClient woo,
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

            try
            {
                var result = await StorefrontCatalogImporter.ImportWooCommerceAsync(
                    woo, dataSource, connection.OrganizationId, connection.Id, connection.StoreAddress, Credentials(secrets, connection), cancellationToken);
                return Results.Ok(new
                {
                    created = result.Created,
                    updated = result.Updated,
                    skipped = result.Skipped,
                    complete = result.Complete,
                });
            }
            catch (Exception exception) when (exception is WooCommerceApiException or CryptographicException)
            {
                var message = exception is WooCommerceApiException ? exception.Message : "The stored WooCommerce keys could not be read. Connect the store again.";
                return Results.Problem(message, statusCode: StatusCodes.Status502BadGateway, title: "WooCommerce product import failed");
            }
        }).RequirePermission("crops:manage");

        group.MapStorefrontImportRoutes(StorefrontProviders.WooCommerce);

        app.MapPost("/api/v1/integrations/woocommerce/webhooks/{connectionId:guid}", async (
            Guid connectionId,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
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

            var signature = http.Request.Headers["X-WC-Webhook-Signature"].ToString();

            // WooCommerce pings a new webhook with an unsigned "webhook_id=N" form
            // body; answering 200 keeps the webhook active and does nothing else.
            if (string.IsNullOrEmpty(signature) && PingPattern().IsMatch(Encoding.UTF8.GetString(body)))
            {
                return Results.Ok();
            }

            var connection = secrets.IsConfigured ? await LoadByIdAsync(dataSource, connectionId, cancellationToken) : null;
            if (connection?.WebhookSecret is null)
            {
                return Results.StatusCode(StatusCodes.Status410Gone);
            }

            string webhookSecret;
            try
            {
                webhookSecret = secrets.Open(connection.WebhookSecret, WebhookSecretContext(connection.OrganizationId));
            }
            catch (CryptographicException)
            {
                return Results.Unauthorized();
            }

            if (!ShopifyEndpoints.IsValidSignature(body, signature, webhookSecret))
            {
                return Results.Unauthorized();
            }

            var topic = http.Request.Headers["X-WC-Webhook-Topic"].ToString();
            if (!WebhookTopics.Contains(topic, StringComparer.OrdinalIgnoreCase))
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

            if (payload.ValueKind != JsonValueKind.Object || WooCommerceOrder.IsAwaitingCheckout(payload))
            {
                return Results.Ok();
            }

            var outcome = await importer.ImportAsync(connection.Target, payload, cancellationToken);
            if (outcome.Status == ImportStatuses.Failed && !outcome.AlreadyRecorded)
            {
                loggerFactory.CreateLogger(typeof(WooCommerceEndpoints)).LogWarning(
                    "WooCommerce webhook order for connection {ConnectionId} was recorded as failed: {Error}", connection.Id, outcome.Error);
            }

            // WooCommerce turns a webhook off after repeated non-2xx answers, so
            // an order that could not be imported still gets 200: it waits in
            // the import queue for the farm instead.
            return Results.Ok();
        }).AllowAnonymous().DisableAntiforgery();

        return app;
    }

    /// <summary>
    /// The store address as host plus optional sub-folder, lower-case host, no
    /// scheme, port, query or trailing slash. IP addresses and single-label
    /// hosts are refused: stores are reached by public domain name over HTTPS.
    /// </summary>
    public static string? NormalizeStoreAddress(string? input)
    {
        var value = EndpointHelpers.TrimOrNull(input);
        if (value is null || value.Length > 300)
        {
            return null;
        }

        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "https://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !uri.IsDefaultPort
            || uri.HostNameType != UriHostNameType.Dns)
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        var adminAt = segments.FindIndex(s => s is "wp-admin" or "wp-json" or "wp-login.php");
        if (adminAt >= 0)
        {
            segments = segments[..adminAt];
        }

        var path = segments.Count == 0 ? "" : "/" + string.Join('/', segments.Select(Uri.UnescapeDataString));
        var address = uri.IdnHost.ToLowerInvariant().TrimEnd('.') + path;
        return address.Length <= 255 && StoreAddressPattern().IsMatch(address) ? address : null;
    }

    private static string? ReturnBase(HttpContext http, IConfiguration configuration)
    {
        var configured = EndpointHelpers.TrimOrNull(configuration["WooCommerce:ReturnUrl"]);
        if (configured is not null)
        {
            return configured.TrimEnd('/');
        }

        var origin = http.Request.Headers.Origin.ToString().TrimEnd('/');
        var allowed = CorsOrigins.Normalize(configuration.GetSection("Cors:AllowedOrigins").Get<string[]>());
        if (origin.Length > 0 && allowed.Contains(origin, StringComparer.OrdinalIgnoreCase))
        {
            return origin;
        }

        return SupabaseInviteEmailSender.WebUrl(configuration);
    }

    private sealed record PendingCredentials(WooCommerceCredentials Credentials, string? ExternalKeyId);

    /// <summary>Reads and deletes the keys WooCommerce posted for this approval, so they are used once.</summary>
    private static async Task<PendingCredentials?> TakePendingAsync(
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        WooCommerceAuth.State state,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            delete from public.integration_pending_credentials
            where nonce = @nonce and organization_id = @org_id and provider = 'woocommerce' and created_at >= now() - @age
            returning access_token_ciphertext, api_secret_ciphertext, external_key_id
            """;
        cmd.Parameters.AddWithValue("nonce", state.Nonce);
        cmd.Parameters.AddWithValue("org_id", state.OrganizationId);
        cmd.Parameters.AddWithValue("age", PendingLifetime);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        try
        {
            return new(
                new WooCommerceCredentials(
                    secrets.Open(reader.GetFieldValue<byte[]>(0), PendingContext(state, "consumer_key")),
                    secrets.Open(reader.GetFieldValue<byte[]>(1), PendingContext(state, "consumer_secret"))),
                reader.IsDBNull(2) ? null : reader.GetString(2));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static async Task<IResult> SaveConnectionAsync(
        HttpContext http,
        ClaimsPrincipal user,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        IWooCommerceClient woo,
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        Guid orgId,
        string storeAddress,
        string storeName,
        Guid facilityId,
        bool autoConfirm,
        PendingCredentials pending,
        CancellationToken cancellationToken)
    {
        var previous = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
        if (previous is not null)
        {
            await RemoveWebhooksAsync(woo, secrets, previous, loggerFactory, cancellationToken);
        }

        var webhookSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Guid connectionId;
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                insert into public.integration_connections
                    (organization_id, provider, shop_domain, shop_name, facility_id, credential_type, client_id,
                     access_token_ciphertext, api_secret_ciphertext, webhook_secret_ciphertext, auto_confirm,
                     webhook_ids, last_synced_at, last_error, created_by)
                values (@org_id, 'woocommerce', @store, @store_name, @facility_id, @credential_type, @key_id,
                        @key, @secret, @webhook_secret, @auto_confirm, '{}', null, null, @created_by)
                on conflict (organization_id, provider) do update set
                    shop_domain = excluded.shop_domain,
                    shop_name = excluded.shop_name,
                    facility_id = excluded.facility_id,
                    credential_type = excluded.credential_type,
                    client_id = excluded.client_id,
                    access_token_ciphertext = excluded.access_token_ciphertext,
                    api_secret_ciphertext = excluded.api_secret_ciphertext,
                    webhook_secret_ciphertext = excluded.webhook_secret_ciphertext,
                    refresh_token_ciphertext = null,
                    access_token_expires_at = null,
                    granted_scopes = null,
                    auto_confirm = excluded.auto_confirm,
                    webhook_ids = '{}',
                    last_synced_at = case
                        when public.integration_connections.shop_domain = excluded.shop_domain
                        then public.integration_connections.last_synced_at end,
                    last_error = null
                returning id
                """;
            cmd.Parameters.AddWithValue("org_id", orgId);
            cmd.Parameters.AddWithValue("store", storeAddress);
            cmd.Parameters.AddWithValue("store_name", Clip(storeName, 200) ?? storeAddress);
            cmd.Parameters.AddWithValue("facility_id", facilityId);
            cmd.Parameters.AddWithValue("credential_type", CredentialType);
            cmd.Parameters.AddTyped("key_id", NpgsqlDbType.Varchar, Clip(pending.ExternalKeyId, 100));
            cmd.Parameters.AddWithValue("key", secrets.Seal(pending.Credentials.ConsumerKey, KeyContext(orgId)));
            cmd.Parameters.AddWithValue("secret", secrets.Seal(pending.Credentials.ConsumerSecret, SecretContext(orgId)));
            cmd.Parameters.AddWithValue("webhook_secret", secrets.Seal(webhookSecret, WebhookSecretContext(orgId)));
            cmd.Parameters.AddWithValue("auto_confirm", autoConfirm);
            cmd.Parameters.AddTyped("created_by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
            connectionId = (Guid)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Problem(
                "This WooCommerce store is already connected to another farm.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Store already connected");
        }

        var deliveryUrl = $"{StorefrontImportEndpoints.PublicBaseUrl(http, configuration)}/api/v1/integrations/woocommerce/webhooks/{connectionId}";
        string? webhookError = null;
        var webhookIds = new List<long>();
        if (!deliveryUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            webhookError = "Live order updates need a public HTTPS address; use Sync now to pull orders.";
        }
        else
        {
            try
            {
                foreach (var topic in WebhookTopics)
                {
                    webhookIds.Add(await woo.CreateWebhookAsync(storeAddress, pending.Credentials, topic, deliveryUrl, webhookSecret, cancellationToken));
                }
            }
            catch (WooCommerceApiException exception)
            {
                webhookError = webhookIds.Count == 0
                    ? $"Live order updates could not be turned on: {exception.Message} Use Sync now to pull orders."
                    : "Order changes made after checkout may not arrive live; use Sync now if an order looks out of date.";
                loggerFactory.CreateLogger(typeof(WooCommerceEndpoints)).LogWarning(
                    exception, "Could not create every WooCommerce webhook for connection {ConnectionId}.", connectionId);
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
        return Results.Ok(await StatusAsync(dataSource, secrets, saved, cancellationToken));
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

        var summary = await StorefrontImportEndpoints.SummaryAsync(dataSource, connection.Id, cancellationToken);
        return new
        {
            configured = secrets.IsConfigured,
            connected = true,
            storeUrl = connection.StoreAddress,
            storeName = connection.StoreName,
            facilityId = connection.FacilityId,
            autoConfirm = connection.AutoConfirm,
            webhookActive = connection.WebhookIds.Length > 0,
            lastSyncedAt = connection.LastSyncedAt,
            lastError = connection.LastError,
            needsMappingCount = summary.NeedsMapping,
            failedCount = summary.Failed,
            importedCount = summary.Imported,
            recentOrders = summary.RecentOrders,
        };
    }

    private static WooCommerceCredentials Credentials(SecretBox secrets, ConnectionRow connection) => new(
        secrets.Open(connection.ConsumerKey, KeyContext(connection.OrganizationId)),
        secrets.Open(connection.ConsumerSecret, SecretContext(connection.OrganizationId)));

    private static async Task RemoveWebhooksAsync(
        IWooCommerceClient woo,
        SecretBox secrets,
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
            var credentials = Credentials(secrets, connection);
            foreach (var webhookId in connection.WebhookIds)
            {
                await woo.DeleteWebhookAsync(connection.StoreAddress, credentials, webhookId, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is WooCommerceApiException or CryptographicException)
        {
            // An orphaned webhook only reaches a connection id that no longer
            // verifies, so failing to remove it must not block disconnecting.
            loggerFactory.CreateLogger(typeof(WooCommerceEndpoints)).LogWarning(
                exception, "Could not remove WooCommerce webhooks for connection {ConnectionId}.", connection.Id);
        }
    }

    private static async Task DeleteConnectionAsync(NpgsqlDataSource dataSource, Guid connectionId, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "delete from public.integration_connections where id = @id and organization_id = @org_id";
        cmd.Parameters.AddWithValue("id", connectionId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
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

    private static Task<ConnectionRow?> LoadByOrganizationAsync(NpgsqlDataSource dataSource, Guid organizationId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "organization_id = @key and provider = 'woocommerce'", organizationId, cancellationToken);

    private static Task<ConnectionRow?> LoadByIdAsync(NpgsqlDataSource dataSource, Guid connectionId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "id = @key and provider = 'woocommerce'", connectionId, cancellationToken);

    private static async Task<ConnectionRow?> LoadAsync(NpgsqlDataSource dataSource, string where, Guid key, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            select id, organization_id, shop_domain, shop_name, facility_id, auto_confirm,
                   access_token_ciphertext, api_secret_ciphertext, webhook_secret_ciphertext,
                   webhook_ids, last_synced_at, last_error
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
            reader.GetFieldValue<byte[]>(6),
            reader.GetFieldValue<byte[]>(7),
            reader.IsDBNull(8) ? null : reader.GetFieldValue<byte[]>(8),
            reader.GetFieldValue<long[]>(9),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            reader.IsDBNull(11) ? null : reader.GetString(11));
    }

    private static string KeyContext(Guid organizationId) => $"{organizationId}:woocommerce:consumer_key";

    private static string SecretContext(Guid organizationId) => $"{organizationId}:woocommerce:consumer_secret";

    private static string WebhookSecretContext(Guid organizationId) => $"{organizationId}:woocommerce:webhook_secret";

    private static string PendingContext(WooCommerceAuth.State state, string field) =>
        $"{state.OrganizationId}:woocommerce:pending:{state.Nonce}:{field}";

    private static IResult NotConfigured() => Results.Problem(
        "Connecting WooCommerce is not set up on this server yet.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "WooCommerce unavailable");

    private static IResult NotConnected() => StorefrontImportEndpoints.NotConnected("WooCommerce");

    private static string? JsonText(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => EndpointHelpers.TrimOrNull(value.GetString()),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    private static string? Clip(string? value, int max)
    {
        var trimmed = EndpointHelpers.TrimOrNull(value);
        return trimmed is not null && trimmed.Length > max ? trimmed[..max] : trimmed;
    }

    [GeneratedRegex(@"^webhook_id=\d+$")]
    private static partial Regex PingPattern();

    [GeneratedRegex(@"^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+(/[A-Za-z0-9._~-]+)*$")]
    private static partial Regex StoreAddressPattern();
}
