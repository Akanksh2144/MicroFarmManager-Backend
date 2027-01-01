using System.Globalization;
using System.Net;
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
/// Stripe connection for one farm. The farm pastes its own secret key (or a restricted
/// key); we check it, then create the webhook endpoint in the farm's Stripe account
/// ourselves, so there is nothing to paste back into Stripe. Payment links and in-app
/// checkouts are Stripe Checkout Sessions made with the farm's key, and Stripe's signed
/// webhooks record the payments against the farm's sales orders.
/// </summary>
public static partial class StripeEndpoints
{
    public const string CredentialType = "stripe_keys";
    public const string ReturnPath = "/api/v1/integrations/stripe/return";
    public static readonly string[] WebhookEvents =
    [
        "checkout.session.completed",
        "checkout.session.async_payment_succeeded",
        "checkout.session.async_payment_failed",
        "checkout.session.expired",
    ];

    private const int MaxWebhookBytes = 1_048_576;
    private static readonly TimeSpan SignatureTolerance = TimeSpan.FromMinutes(5);

    public sealed record ConnectRequest(string? SecretKey);

    public sealed record ConnectionRow(
        Guid Id,
        Guid OrganizationId,
        string AccountId,
        string? AccountName,
        byte[] SecretKey,
        byte[] WebhookSecret,
        string? WebhookEndpointId,
        DateTimeOffset? WebhookVerifiedAt,
        DateTimeOffset CreatedAt);

    public static IEndpointRouteBuilder MapStripeEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/integrations/stripe").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, secrets, connection, cancellationToken));
        }).RequirePermission("orders:view", "organization:manage", "payments:manage");

        group.MapPut("/", async (
            [FromBody] ConnectRequest request,
            HttpContext http,
            ClaimsPrincipal user,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IStripeClient stripe,
            [FromServices] IConfiguration configuration,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!secrets.IsConfigured)
            {
                return NotConfigured();
            }

            var secretKey = EndpointHelpers.TrimOrNull(request.SecretKey);
            if (secretKey is null || !SecretKeyPattern().IsMatch(secretKey))
            {
                return EndpointHelpers.Invalid("secretKey", "Paste a secret key from Stripe: it starts with sk_live_, sk_test_, rk_live_ or rk_test_.");
            }

            var orgId = tenant.FarmId.Value;
            var sandbox = GatewayMode.IsTestStripeSecret(secretKey);

            StripeAccount account;
            try
            {
                account = await stripe.GetAccountAsync(secretKey, cancellationToken);
            }
            catch (StripeApiException exception)
            {
                return EndpointHelpers.Invalid("secretKey", exception.Message);
            }

            if (!AccountIdPattern().IsMatch(account.Id))
            {
                return EndpointHelpers.Invalid("secretKey", "Stripe returned an account id MicroFarm Manager does not recognise.");
            }

            var facilityId = await StorefrontImportEndpoints.ResolveFacilityAsync(dataSource, orgId, null, cancellationToken);
            if (facilityId is null)
            {
                return EndpointHelpers.Invalid("facilityId", "Add an active facility before connecting Stripe.");
            }

            var previous = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            var accountChanged = previous is not null && previous.AccountId != account.Id;
            var connectionId = previous?.Id ?? Guid.NewGuid();
            StripeWebhookEndpoint endpoint;
            try
            {
                endpoint = await stripe.CreateWebhookEndpointAsync(
                    secretKey,
                    WebhookUrl(http, configuration, connectionId),
                    WebhookEvents,
                    new Dictionary<string, string> { ["connection_id"] = connectionId.ToString() },
                    cancellationToken);
            }
            catch (StripeApiException exception)
            {
                return EndpointHelpers.Invalid(
                    "secretKey",
                    exception.Status == HttpStatusCode.Forbidden
                        ? $"{exception.Message} A restricted key needs write access to Webhook Endpoints and Checkout Sessions."
                        : exception.Message);
            }

            try
            {
                await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
                await using var tx = await conn.BeginTransactionAsync(cancellationToken);
                await GatewayMode.SetPaymentsSandboxAsync(conn, tx, orgId, sandbox, cancellationToken);
                if (accountChanged)
                {
                    await GatewayMode.CancelOpenLinksAsync(conn, tx, orgId, GatewayPayments.Stripe, cancellationToken);
                }

                await using var cmd = new NpgsqlCommand("""
                    insert into public.integration_connections
                        (id, organization_id, provider, shop_domain, shop_name, facility_id, credential_type, client_id,
                         access_token_ciphertext, api_secret_ciphertext, webhook_secret_ciphertext, webhook_endpoint_id,
                         auto_confirm, webhook_ids, webhook_verified_at, last_synced_at, last_error, created_by)
                    values (@id, @org_id, 'stripe', @account_id, @name, @facility_id, @credential_type, @account_id,
                            null, @secret, @webhook_secret, @endpoint_id, false, '{}', null, null, null, @created_by)
                    on conflict (organization_id, provider) do update set
                        shop_domain = excluded.shop_domain,
                        shop_name = excluded.shop_name,
                        facility_id = excluded.facility_id,
                        credential_type = excluded.credential_type,
                        client_id = excluded.client_id,
                        access_token_ciphertext = null,
                        api_secret_ciphertext = excluded.api_secret_ciphertext,
                        webhook_secret_ciphertext = excluded.webhook_secret_ciphertext,
                        webhook_endpoint_id = excluded.webhook_endpoint_id,
                        refresh_token_ciphertext = null,
                        access_token_expires_at = null,
                        granted_scopes = null,
                        webhook_verified_at = null,
                        last_error = null
                    """, conn, tx);
                cmd.Parameters.AddWithValue("id", connectionId);
                cmd.Parameters.AddWithValue("org_id", orgId);
                cmd.Parameters.AddWithValue("account_id", account.Id);
                cmd.Parameters.AddWithValue("name", Clip(account.Name, 200) ?? "Stripe");
                cmd.Parameters.AddWithValue("facility_id", facilityId.Value);
                cmd.Parameters.AddWithValue("credential_type", CredentialType);
                cmd.Parameters.AddWithValue("secret", secrets.Seal(secretKey, SecretKeyContext(orgId)));
                cmd.Parameters.AddWithValue("webhook_secret", secrets.Seal(endpoint.Secret, WebhookSecretContext(orgId)));
                cmd.Parameters.AddWithValue("endpoint_id", endpoint.Id);
                cmd.Parameters.AddTyped("created_by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                await DeleteEndpointQuietlyAsync(stripe, secretKey, endpoint.Id, loggerFactory);
                return Results.Problem(
                    "This Stripe account is already connected to another farm.",
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Account already connected");
            }

            // The old endpoint would keep sending events signed with a secret we no longer hold.
            if (previous?.WebhookEndpointId is { } oldEndpoint
                && TryOpen(secrets, previous.SecretKey, SecretKeyContext(orgId)) is { } oldKey)
            {
                await DeleteEndpointQuietlyAsync(stripe, oldKey, oldEndpoint, loggerFactory);
            }

            var saved = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, secrets, saved, cancellationToken));
        }).RequirePermission("payments:manage");

        group.MapDelete("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IStripeClient stripe,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var connection = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            if (connection?.WebhookEndpointId is { } endpointId
                && secrets.IsConfigured
                && TryOpen(secrets, connection.SecretKey, SecretKeyContext(orgId)) is { } secretKey)
            {
                await DeleteEndpointQuietlyAsync(stripe, secretKey, endpointId, loggerFactory);
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "delete from public.integration_connections where organization_id = @org_id and provider = 'stripe'";
            cmd.Parameters.AddWithValue("org_id", orgId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return Results.NoContent();
        }).RequirePermission("payments:manage");

        app.MapPost("/api/v1/integrations/stripe/webhooks/{connectionId:guid}", async (
            Guid connectionId,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IRealtimeEventService realtime,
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

            var webhookSecret = TryOpen(secrets, connection.WebhookSecret, WebhookSecretContext(connection.OrganizationId));
            if (webhookSecret is null
                || !IsValidSignature(body, http.Request.Headers["Stripe-Signature"].ToString(), webhookSecret, DateTimeOffset.UtcNow))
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

            if (payload.ValueKind != JsonValueKind.Object)
            {
                return Results.BadRequest();
            }

            var eventType = StripeJson.Text(payload, "type") ?? "";
            var eventId = StripeJson.Text(payload, "id");

            GatewayPayments.Outcome? outcome = null;
            Guid? orderId = null;
            var awaitLink = false;
            await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
            await using (var tx = await conn.BeginTransactionAsync(cancellationToken))
            {
                await using (var verified = new NpgsqlCommand(
                    "update public.integration_connections set webhook_verified_at = coalesce(webhook_verified_at, now()) where id = @id",
                    conn, tx))
                {
                    verified.Parameters.AddWithValue("id", connection.Id);
                    await verified.ExecuteNonQueryAsync(cancellationToken);
                }

                var fresh = true;
                if (eventId is not null)
                {
                    // Savepoint so an early webhook can drop the event row without DELETE
                    // (mfm_api has no delete on this append-only table).
                    await using (var mark = new NpgsqlCommand("savepoint webhook_event", conn, tx))
                    {
                        await mark.ExecuteNonQueryAsync(cancellationToken);
                    }

                    await using var seen = new NpgsqlCommand("""
                        insert into public.payment_webhook_events (provider, event_id, organization_id)
                        values ('stripe', @event_id, @org_id)
                        on conflict do nothing
                        """, conn, tx);
                    seen.Parameters.AddWithValue("event_id", eventId.Length > 100 ? eventId[..100] : eventId);
                    seen.Parameters.AddWithValue("org_id", connection.OrganizationId);
                    fresh = await seen.ExecuteNonQueryAsync(cancellationToken) > 0;
                }

                if (fresh && WebhookEvents.Contains(eventType))
                {
                    try
                    {
                        var handled = await HandleEventAsync(conn, tx, connection.OrganizationId, eventType, payload, cancellationToken);
                        outcome = handled.Outcome;
                        orderId = handled.OrderId;
                        awaitLink = handled.AwaitLink;
                        if (awaitLink && eventId is not null)
                        {
                            await using var forget = new NpgsqlCommand("rollback to savepoint webhook_event", conn, tx);
                            await forget.ExecuteNonQueryAsync(cancellationToken);
                        }
                    }
                    catch (JsonException exception)
                    {
                        loggerFactory.CreateLogger(typeof(StripeEndpoints)).LogWarning(
                            exception, "Stripe {Event} webhook for connection {ConnectionId} could not be read.", eventType, connection.Id);
                    }
                }

                await tx.CommitAsync(cancellationToken);
            }

            if (awaitLink)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            if (outcome is not null && orderId is { } id)
            {
                GatewayPayments.Publish(realtime, connection.OrganizationId, id, outcome);
            }

            return Results.Ok();
        }).AllowAnonymous().DisableAntiforgery();

        // Where Stripe Checkout sends the payer afterwards. A checkout goes back to the app,
        // which then asks the API for the result; anyone else is told they can close the page.
        app.MapGet(ReturnPath, (string? result, [FromQuery(Name = "app")] string? client) =>
        {
            var paid = result == "paid";
            var heading = paid ? "Payment received" : "Payment not completed";
            var message = paid
                ? "Thank you. The farm has been told you paid."
                : "No money was taken. You can try again from the same link while it is open.";
            var scheme = client switch
            {
                "shiso" => "shiso",
                _ => null,
            };
            var redirect = scheme is null ? null : $"{scheme}://payment?result={(paid ? "paid" : "cancelled")}";
            var appName = scheme switch
            {
                "shiso" => "Shiso",
                _ => null,
            };
            var html = $$"""
                <!doctype html>
                <html lang="en">
                <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <title>{{heading}}</title>
                {{(redirect is null ? "" : $"<meta http-equiv=\"refresh\" content=\"0;url={redirect}\">")}}
                <style>body{font-family:system-ui,sans-serif;max-width:28rem;margin:4rem auto;padding:0 1.5rem;color:#1f2a1f}h1{font-size:1.4rem}a{color:#2f6b3a}</style>
                </head>
                <body>
                <h1>{{heading}}</h1>
                <p>{{message}}</p>
                {{(redirect is null ? "" : $"<p><a href=\"{redirect}\">Back to {appName}</a></p>")}}
                </body>
                </html>
                """;
            return Results.Content(html, "text/html; charset=utf-8");
        }).AllowAnonymous();

        return app;
    }

    /// <summary>
    /// Stripe's <c>Stripe-Signature</c> header: <c>t=timestamp,v1=hex,...</c>, where v1 is
    /// HMAC-SHA256 of <c>"{t}.{body}"</c> with the endpoint's signing secret. Old timestamps
    /// are rejected so a captured request cannot be replayed later.
    /// </summary>
    public static bool IsValidSignature(byte[] body, string? header, string secret, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        string? timestamp = null;
        var signatures = new List<byte[]>();
        foreach (var part in header.Split(','))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2)
            {
                continue;
            }

            var key = pair[0].Trim();
            var value = pair[1].Trim();
            if (key == "t")
            {
                timestamp = value;
            }
            else if (key == "v1")
            {
                try
                {
                    signatures.Add(Convert.FromHexString(value));
                }
                catch (FormatException)
                {
                }
            }
        }

        if (timestamp is null
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || signatures.Count == 0)
        {
            return false;
        }

        if (Math.Abs(now.ToUnixTimeSeconds() - seconds) > (long)SignatureTolerance.TotalSeconds)
        {
            return false;
        }

        var signed = new byte[timestamp.Length + 1 + body.Length];
        Encoding.ASCII.GetBytes(timestamp + ".", signed);
        body.CopyTo(signed, timestamp.Length + 1);
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed);
        return signatures.Any(s => CryptographicOperations.FixedTimeEquals(expected, s));
    }

    /// <summary>The URLs Stripe Checkout returns the payer to.</summary>
    public static (string Success, string Cancel) ReturnUrls(HttpContext http, IConfiguration configuration, string? app = null)
    {
        var baseUrl = $"{StorefrontImportEndpoints.PublicBaseUrl(http, configuration)}{ReturnPath}";
        var suffix = app is null ? "" : "&app=" + Uri.EscapeDataString(app);
        return ($"{baseUrl}?result=paid{suffix}", $"{baseUrl}?result=cancelled{suffix}");
    }

    private sealed record HandleResult(GatewayPayments.Outcome? Outcome, Guid? OrderId, bool AwaitLink);

    private static async Task<HandleResult> HandleEventAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        string eventType,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (!payload.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("object", out var entity)
            || entity.ValueKind != JsonValueKind.Object)
        {
            return new(null, null, false);
        }

        var session = StripeJson.ParseSession(entity);
        var link = await GatewayPayments.FindByExternalIdAsync(conn, tx, organizationId, GatewayPayments.Stripe, session.Id, cancellationToken);
        if (link is null)
        {
            return new(null, null, true);
        }

        var status = eventType == "checkout.session.async_payment_failed" ? "expired" : session.LinkStatus;
        var outcome = await GatewayPayments.ApplyAsync(conn, tx, link, status, session.AmountPaid, session.Payments, cancellationToken);
        return new(outcome, link.SalesOrderId, false);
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

        int open = 0, paid = 0;
        string? mode = null;
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                select count(*) filter (where status in ('created', 'partially_paid') and (expires_at is null or expires_at > now())),
                       count(*) filter (where status = 'paid')
                from public.payment_links
                where organization_id = @org_id and provider = 'stripe'
                """;
            cmd.Parameters.AddWithValue("org_id", connection.OrganizationId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                open = (int)reader.GetInt64(0);
                paid = (int)reader.GetInt64(1);
            }
        }

        if (secrets.IsConfigured && TryOpen(secrets, connection.SecretKey, SecretKeyContext(connection.OrganizationId)) is { } key)
        {
            mode = key.Contains("_live_", StringComparison.Ordinal) ? "live" : "test";
        }

        return new
        {
            configured = secrets.IsConfigured,
            connected = true,
            accountId = connection.AccountId,
            accountName = connection.AccountName,
            mode,
            connectedAt = connection.CreatedAt,
            webhookEvents = WebhookEvents,
            webhookVerifiedAt = connection.WebhookVerifiedAt,
            openLinkCount = open,
            paidLinkCount = paid,
        };
    }

    /// <summary>The farm's secret key, or null when Stripe is not connected or the key no longer opens.</summary>
    public static async Task<(ConnectionRow Connection, StripeCredentials Credentials)?> CredentialsAsync(
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        if (!secrets.IsConfigured)
        {
            return null;
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        return await CredentialsAsync(conn, secrets, organizationId, cancellationToken);
    }

    /// <summary>
    /// The same, for a caller that already holds a connection. Opening a second one while holding the first would
    /// let a rush of checkouts use them all up and wait for each other.
    /// </summary>
    public static async Task<(ConnectionRow Connection, StripeCredentials Credentials)?> CredentialsAsync(
        NpgsqlConnection conn,
        SecretBox secrets,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        if (!secrets.IsConfigured)
        {
            return null;
        }

        var connection = await LoadAsync(conn, "organization_id = @key and provider = 'stripe'", organizationId, cancellationToken);
        if (connection is null || TryOpen(secrets, connection.SecretKey, SecretKeyContext(organizationId)) is not { } secretKey)
        {
            return null;
        }

        return (connection, new StripeCredentials(connection.AccountId, secretKey));
    }

    public static Task<ConnectionRow?> LoadByOrganizationAsync(NpgsqlDataSource dataSource, Guid organizationId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "organization_id = @key and provider = 'stripe'", organizationId, cancellationToken);

    private static Task<ConnectionRow?> LoadByIdAsync(NpgsqlDataSource dataSource, Guid connectionId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "id = @key and provider = 'stripe'", connectionId, cancellationToken);

    private static async Task<ConnectionRow?> LoadAsync(NpgsqlDataSource dataSource, string where, Guid key, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        return await LoadAsync(conn, where, key, cancellationToken);
    }

    private static async Task<ConnectionRow?> LoadAsync(NpgsqlConnection conn, string where, Guid key, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            select id, organization_id, client_id, shop_name, api_secret_ciphertext, webhook_secret_ciphertext,
                   webhook_endpoint_id, webhook_verified_at, created_at
            from public.integration_connections
            where {where} and credential_type = 'stripe_keys'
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
            reader.GetFieldValue<byte[]>(4),
            reader.GetFieldValue<byte[]>(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
            reader.GetFieldValue<DateTimeOffset>(8));
    }

    private static async Task DeleteEndpointQuietlyAsync(IStripeClient stripe, string secretKey, string endpointId, ILoggerFactory loggerFactory)
    {
        try
        {
            await stripe.DeleteWebhookEndpointAsync(secretKey, endpointId, CancellationToken.None);
        }
        catch (StripeApiException exception)
        {
            loggerFactory.CreateLogger(typeof(StripeEndpoints)).LogWarning(
                exception, "Could not delete Stripe webhook endpoint {EndpointId}.", endpointId);
        }
    }

    private static string WebhookUrl(HttpContext http, IConfiguration configuration, Guid connectionId) =>
        $"{StorefrontImportEndpoints.PublicBaseUrl(http, configuration)}/api/v1/integrations/stripe/webhooks/{connectionId}";

    private static string? TryOpen(SecretBox secrets, byte[] ciphertext, string context)
    {
        try
        {
            return secrets.Open(ciphertext, context);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static string? Clip(string? value, int max)
    {
        var trimmed = EndpointHelpers.TrimOrNull(value);
        return trimmed is not null && trimmed.Length > max ? trimmed[..max] : trimmed;
    }

    private static string SecretKeyContext(Guid organizationId) => $"{organizationId}:stripe:secret_key";

    private static string WebhookSecretContext(Guid organizationId) => $"{organizationId}:stripe:webhook_secret";

    public static IResult NotConfigured() => Results.Problem(
        "Connecting Stripe is not set up on this server yet.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Stripe unavailable");

    public static IResult NotConnected() => StorefrontImportEndpoints.NotConnected("Stripe");

    [GeneratedRegex(@"^(sk|rk)_(test|live)_[A-Za-z0-9]{10,240}$")]
    private static partial Regex SecretKeyPattern();

    [GeneratedRegex(@"^acct_[A-Za-z0-9]{6,40}$")]
    private static partial Regex AccountIdPattern();
}
