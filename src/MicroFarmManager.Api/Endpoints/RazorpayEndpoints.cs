using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Razorpay connection for one farm. The farm pastes its own Key ID and Key
/// Secret; we check them, generate a webhook secret and show the webhook URL
/// for the farm to add in its Razorpay dashboard. Payment links and in-app
/// checkout orders are then created with the farm's keys, and Razorpay's signed
/// webhooks record the payments against the farm's sales orders.
/// </summary>
public static partial class RazorpayEndpoints
{
    public const string CredentialType = "razorpay_keys";
    /// <summary>How long after a payment our own record of it can still be on its way.</summary>
    private static readonly TimeSpan EarlyFor = TimeSpan.FromHours(1);

    public static readonly string[] WebhookEvents =
    [
        "payment_link.paid",
        "payment_link.partially_paid",
        "payment_link.expired",
        "payment_link.cancelled",
        "order.paid",
        "payment.captured",
        "refund.processed",
        "refund.failed",
        "qr_code.credited",
    ];

    private const int MaxWebhookBytes = 1_048_576;

    public sealed record ConnectRequest(string? KeyId, string? KeySecret);

    public sealed record ConnectionRow(
        Guid Id,
        Guid OrganizationId,
        string KeyId,
        string? AccountName,
        byte[] KeySecret,
        byte[] WebhookSecret,
        DateTimeOffset? WebhookVerifiedAt,
        DateTimeOffset CreatedAt);

    public static IEndpointRouteBuilder MapRazorpayEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/integrations/razorpay").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            HttpContext http,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IPermissionChecker permissions,
            [FromServices] IConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadByOrganizationAsync(dataSource, tenant.FarmId.Value, cancellationToken);
            var canManage = await permissions.HasAnyPermissionAsync(["payments:manage"], cancellationToken);
            return Results.Ok(await StatusAsync(http, configuration, dataSource, secrets, connection, canManage, cancellationToken));
        }).RequirePermission("orders:view", "organization:manage", "payments:manage");

        group.MapPut("/", async (
            [FromBody] ConnectRequest request,
            HttpContext http,
            ClaimsPrincipal user,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IRazorpayClient razorpay,
            [FromServices] IConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            if (!secrets.IsConfigured)
            {
                return NotConfigured();
            }

            var keyId = EndpointHelpers.TrimOrNull(request.KeyId);
            var keySecret = EndpointHelpers.TrimOrNull(request.KeySecret);
            if (keyId is null || !KeyIdPattern().IsMatch(keyId))
            {
                return EndpointHelpers.Invalid("keyId", "Paste the Key ID from Razorpay: it starts with rzp_test_ or rzp_live_.");
            }

            if (keySecret is null || keySecret.Length is < 8 or > 100)
            {
                return EndpointHelpers.Invalid("keySecret", "Paste the Key Secret Razorpay showed when the key was generated.");
            }

            var orgId = tenant.FarmId.Value;
            var sandbox = GatewayMode.IsTestRazorpayKeyId(keyId);

            try
            {
                await razorpay.VerifyKeysAsync(new RazorpayCredentials(keyId, keySecret), cancellationToken);
            }
            catch (RazorpayApiException exception)
            {
                return EndpointHelpers.Invalid("keySecret", exception.Message);
            }

            var facilityId = await StorefrontImportEndpoints.ResolveFacilityAsync(dataSource, orgId, null, cancellationToken);
            if (facilityId is null)
            {
                return EndpointHelpers.Invalid("facilityId", "Add an active facility before connecting Razorpay.");
            }

            // Reconnecting with the same key keeps the webhook secret already
            // pasted into the Razorpay dashboard working.
            var previous = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            var keyChanged = previous is not null && previous.KeyId != keyId;
            string webhookSecret;
            DateTimeOffset? verifiedAt = null;
            if (previous is not null && !keyChanged && TryOpen(secrets, previous.WebhookSecret, WebhookSecretContext(orgId)) is { } kept)
            {
                webhookSecret = kept;
                verifiedAt = previous.WebhookVerifiedAt;
            }
            else
            {
                webhookSecret = NewWebhookSecret();
            }

            try
            {
                await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
                await using var tx = await conn.BeginTransactionAsync(cancellationToken);
                await GatewayMode.SetPaymentsSandboxAsync(conn, tx, orgId, sandbox, cancellationToken);
                if (keyChanged)
                {
                    await GatewayMode.CancelOpenLinksAsync(conn, tx, orgId, GatewayPayments.Razorpay, cancellationToken);
                }

                await using var cmd = new NpgsqlCommand("""
                    insert into public.integration_connections
                        (organization_id, provider, shop_domain, shop_name, facility_id, credential_type, client_id,
                         access_token_ciphertext, api_secret_ciphertext, webhook_secret_ciphertext, auto_confirm,
                         webhook_ids, webhook_verified_at, last_synced_at, last_error, created_by)
                    values (@org_id, 'razorpay', @key_id, @name, @facility_id, @credential_type, @key_id,
                            null, @secret, @webhook_secret, false, '{}', @verified_at, null, null, @created_by)
                    on conflict (organization_id, provider) do update set
                        shop_domain = excluded.shop_domain,
                        shop_name = excluded.shop_name,
                        facility_id = excluded.facility_id,
                        credential_type = excluded.credential_type,
                        client_id = excluded.client_id,
                        access_token_ciphertext = null,
                        api_secret_ciphertext = excluded.api_secret_ciphertext,
                        webhook_secret_ciphertext = excluded.webhook_secret_ciphertext,
                        refresh_token_ciphertext = null,
                        access_token_expires_at = null,
                        granted_scopes = null,
                        webhook_verified_at = excluded.webhook_verified_at,
                        last_error = null
                    """, conn, tx);
                cmd.Parameters.AddWithValue("org_id", orgId);
                cmd.Parameters.AddWithValue("key_id", keyId);
                cmd.Parameters.AddWithValue("name", GatewayMode.IsLiveKeyId(keyId) ? "Razorpay (live)" : "Razorpay (test)");
                cmd.Parameters.AddWithValue("facility_id", facilityId.Value);
                cmd.Parameters.AddWithValue("credential_type", CredentialType);
                cmd.Parameters.AddWithValue("secret", secrets.Seal(keySecret, KeySecretContext(orgId)));
                cmd.Parameters.AddWithValue("webhook_secret", secrets.Seal(webhookSecret, WebhookSecretContext(orgId)));
                cmd.Parameters.AddTyped("verified_at", NpgsqlDbType.TimestampTz, verifiedAt);
                cmd.Parameters.AddTyped("created_by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return Results.Problem(
                    "This Razorpay key is already connected to another farm.",
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Key already connected");
            }

            var saved = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            return Results.Ok(await StatusAsync(http, configuration, dataSource, secrets, saved, true, cancellationToken));
        }).RequirePermission("payments:manage");

        group.MapPost("/webhook-secret/rotate", async (
            HttpContext http,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            if (!secrets.IsConfigured)
            {
                return NotConfigured();
            }

            var orgId = tenant.FarmId.Value;
            var connection = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    update public.integration_connections
                    set webhook_secret_ciphertext = @webhook_secret, webhook_verified_at = null
                    where id = @id
                    """;
                cmd.Parameters.AddWithValue("id", connection.Id);
                cmd.Parameters.AddWithValue("webhook_secret", secrets.Seal(NewWebhookSecret(), WebhookSecretContext(orgId)));
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            var saved = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            return Results.Ok(await StatusAsync(http, configuration, dataSource, secrets, saved, true, cancellationToken));
        }).RequirePermission("payments:manage");

        group.MapDelete("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "delete from public.integration_connections where organization_id = @org_id and provider = 'razorpay'";
            cmd.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return Results.NoContent();
        }).RequirePermission("payments:manage");

        app.MapPost("/api/v1/integrations/razorpay/webhooks/{connectionId:guid}", async (
            Guid connectionId,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IRealtimeEventService realtime,
            [FromServices] IRazorpayClient razorpay,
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
            if (webhookSecret is null || !IsValidSignature(body, http.Request.Headers["X-Razorpay-Signature"].ToString(), webhookSecret))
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

            var eventType = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String
                ? e.GetString() ?? ""
                : "";
            var eventId = EndpointHelpers.TrimOrNull(http.Request.Headers["X-Razorpay-Event-Id"].ToString());

            GatewayPayments.Outcome? outcome = null;
            Guid? orderId = null;
            var awaitLink = false;
            string? refundedStatus = null;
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
                        values ('razorpay', @event_id, @org_id)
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
                        refundedStatus = handled.RefundedStatus;
                        if (awaitLink && eventId is not null)
                        {
                            // Let Razorpay retry until the local payment_links row exists.
                            await using var forget = new NpgsqlCommand("rollback to savepoint webhook_event", conn, tx);
                            await forget.ExecuteNonQueryAsync(cancellationToken);
                        }
                    }
                    catch (JsonException exception)
                    {
                        loggerFactory.CreateLogger(typeof(RazorpayEndpoints)).LogWarning(
                            exception, "Razorpay {Event} webhook for connection {ConnectionId} could not be read.", eventType, connection.Id);
                    }
                }

                await tx.CommitAsync(cancellationToken);
            }

            if (awaitLink)
            {
                // Razorpay turns a webhook off when it keeps failing, so only ask for another try when it can help.
                return await MayBeOursAsync(dataSource, secrets, razorpay, connection.OrganizationId, eventType, payload, cancellationToken)
                    ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
                    : Results.Ok();
            }

            if (outcome is not null && orderId is { } id)
            {
                GatewayPayments.Publish(realtime, connection.OrganizationId, id, outcome);
            }
            else if (refundedStatus is not null && orderId is { } refundedOrder)
            {
                // Someone may have refunded it in Razorpay, and then its bill needs a credit note too.
                await OrderBills.FollowAsync(
                    dataSource, loggerFactory.CreateLogger("OrderBills"), connection.OrganizationId, refundedOrder, userId: null, CreditNotes.PriceLowered);
                GatewayRefunds.Publish(realtime, connection.OrganizationId, refundedOrder, refundedStatus);
            }

            return Results.Ok();
        }).AllowAnonymous().DisableAntiforgery();

        return app;
    }

    /// <summary>Razorpay signs the raw body with HMAC-SHA256 and sends the digest as lower-case hex.</summary>
    public static bool IsValidSignature(byte[] body, string? signature, string secret)
    {
        if (string.IsNullOrWhiteSpace(signature))
        {
            return false;
        }

        byte[] provided;
        try
        {
            provided = Convert.FromHexString(signature.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body);
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    /// <summary>The Checkout handler's signature: HMAC-SHA256 of <c>order_id|payment_id</c> with the Key Secret, hex.</summary>
    public static bool IsValidCheckoutSignature(string orderId, string paymentId, string? signature, string keySecret) =>
        IsValidSignature(Encoding.UTF8.GetBytes($"{orderId}|{paymentId}"), signature, keySecret);

    /// <param name="RefundedStatus">The order's payment status after a refund on it changed.</param>
    private sealed record HandleResult(GatewayPayments.Outcome? Outcome, Guid? OrderId, bool AwaitLink, string? RefundedStatus = null);

    private static async Task<HandleResult> HandleEventAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        string eventType,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (!payload.TryGetProperty("payload", out var inner) || inner.ValueKind != JsonValueKind.Object)
        {
            return new(null, null, false);
        }

        if (eventType.StartsWith("refund.", StringComparison.Ordinal))
        {
            // The account's other shops have refunds too. Those aren't on any order here, and there's nothing to wait for.
            return Entity(inner, "refund") is { } refund
                && await GatewayRefunds.ApplyAsync(conn, tx, organizationId, RazorpayJson.ParseRefund(refund), cancellationToken) is { } changed
                    ? new(null, changed.OrderId, false, changed.PaymentStatus)
                    : new(null, null, false);
        }

        var payment = Entity(inner, "payment") is { } p ? RazorpayJson.ParsePayment(p) : null;
        if (eventType.StartsWith("qr_code.", StringComparison.Ordinal))
        {
            // The brand can have QR codes of its own in the same account. Only a counter's are ours.
            if (Entity(inner, "qr_code") is { } qr && payment is not null)
            {
                await PosUpiQrs.SavePaymentAsync(conn, tx, organizationId, RazorpayJson.ParseQr(qr).Id, payment, cancellationToken);
            }

            return new(null, null, false);
        }

        GatewayPayments.LinkRow? link;
        string status;
        decimal amountPaid;

        if (eventType.StartsWith("payment_link.", StringComparison.Ordinal))
        {
            if (Entity(inner, "payment_link") is not { } entity)
            {
                return new(null, null, false);
            }

            var parsed = RazorpayJson.ParseLink(entity);
            link = await GatewayPayments.FindByExternalIdAsync(conn, tx, organizationId, GatewayPayments.Razorpay, parsed.Id, cancellationToken);
            if (link is null)
            {
                return new(null, null, true);
            }

            status = parsed.Status;
            amountPaid = parsed.AmountPaid;
        }
        else
        {
            var order = Entity(inner, "order") is { } o ? RazorpayJson.ParseOrder(o) : null;
            var razorpayOrderId = order?.Id ?? payment?.OrderId;
            if (razorpayOrderId is null)
            {
                return new(null, null, false);
            }

            link = await GatewayPayments.FindByExternalIdAsync(conn, tx, organizationId, GatewayPayments.Razorpay, razorpayOrderId, cancellationToken);
            if (link is null)
            {
                return new(null, null, true);
            }

            if (link.Kind != GatewayPayments.CheckoutKind)
            {
                return new(null, null, false);
            }

            amountPaid = order?.AmountPaid ?? 0;
            status = eventType == "order.paid" ? "paid" : link.Status;
        }

        var outcome = await GatewayPayments.ApplyAsync(
            conn, tx, link, status, amountPaid, GatewayPayments.Captured(payment is null ? [] : [payment]), cancellationToken);
        return new(outcome, link.SalesOrderId, false);
    }

    /// <summary>
    /// Whether a payment we have no record of could still be ours: the webhook can arrive before our order
    /// is saved. A brand's Razorpay account also takes payments from its other shops and pages, and those
    /// never will be. Our own payment links are the same: their hidden Razorpay order isn't one we made.
    /// </summary>
    private static async Task<bool> MayBeOursAsync(
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        IRazorpayClient razorpay,
        Guid organizationId,
        string eventType,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (payload.TryGetProperty("created_at", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out var seconds)
            && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds > (long)EarlyFor.TotalSeconds)
        {
            return false;
        }

        try
        {
            var inner = payload.GetProperty("payload");
            if (eventType.StartsWith("payment_link.", StringComparison.Ordinal))
            {
                return Entity(inner, "payment_link") is { } link
                    && (!link.TryGetProperty("notes", out _) || RazorpayJson.OurOrderId(link) is not null);
            }

            if (Entity(inner, "order") is { } entity && entity.TryGetProperty("notes", out _))
            {
                return RazorpayJson.ParseOrder(entity).IsOurCheckout;
            }

            var id = Entity(inner, "order") is { } known
                ? RazorpayJson.ParseOrder(known).Id
                : Entity(inner, "payment") is { } payment ? RazorpayJson.ParsePayment(payment).OrderId : null;
            if (id is null || await CredentialsAsync(dataSource, secrets, organizationId, cancellationToken) is not { } keys)
            {
                return false;
            }

            return (await razorpay.GetOrderAsync(keys.Credentials, id, cancellationToken)).IsOurCheckout;
        }
        catch (RazorpayApiException exception)
        {
            // Razorpay says it has no such order for this brand. Anything else means we couldn't ask.
            return exception.Status is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static JsonElement? Entity(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var wrapper)
        && wrapper.ValueKind == JsonValueKind.Object
        && wrapper.TryGetProperty("entity", out var entity)
        && entity.ValueKind == JsonValueKind.Object
            ? entity
            : null;

    private static async Task<object> StatusAsync(
        HttpContext http,
        IConfiguration configuration,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        ConnectionRow? connection,
        bool canManage,
        CancellationToken cancellationToken)
    {
        if (connection is null)
        {
            return new { configured = secrets.IsConfigured, connected = false };
        }

        int open = 0, paid = 0;
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                select count(*) filter (where status in ('created', 'partially_paid') and (expires_at is null or expires_at > now())),
                       count(*) filter (where status = 'paid')
                from public.payment_links
                where organization_id = @org_id and provider = 'razorpay'
                """;
            cmd.Parameters.AddWithValue("org_id", connection.OrganizationId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                open = (int)reader.GetInt64(0);
                paid = (int)reader.GetInt64(1);
            }
        }

        return new
        {
            configured = secrets.IsConfigured,
            connected = true,
            keyId = connection.KeyId,
            mode = connection.KeyId.StartsWith("rzp_live_", StringComparison.Ordinal) ? "live" : "test",
            connectedAt = connection.CreatedAt,
            webhookUrl = $"{StorefrontImportEndpoints.PublicBaseUrl(http, configuration)}/api/v1/integrations/razorpay/webhooks/{connection.Id}",
            webhookSecret = canManage ? TryOpen(secrets, connection.WebhookSecret, WebhookSecretContext(connection.OrganizationId)) : null,
            webhookEvents = WebhookEvents,
            webhookVerifiedAt = connection.WebhookVerifiedAt,
            openLinkCount = open,
            paidLinkCount = paid,
        };
    }

    /// <summary>The farm's keys, or null when Razorpay is not connected or the secret no longer opens.</summary>
    public static async Task<(ConnectionRow Connection, RazorpayCredentials Credentials)?> CredentialsAsync(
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
    public static async Task<(ConnectionRow Connection, RazorpayCredentials Credentials)?> CredentialsAsync(
        NpgsqlConnection conn,
        SecretBox secrets,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        if (!secrets.IsConfigured)
        {
            return null;
        }

        var connection = await LoadAsync(conn, "organization_id = @key and provider = 'razorpay'", organizationId, cancellationToken);
        if (connection is null || TryOpen(secrets, connection.KeySecret, KeySecretContext(organizationId)) is not { } keySecret)
        {
            return null;
        }

        return (connection, new RazorpayCredentials(connection.KeyId, keySecret));
    }

    public static Task<ConnectionRow?> LoadByOrganizationAsync(NpgsqlDataSource dataSource, Guid organizationId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "organization_id = @key and provider = 'razorpay'", organizationId, cancellationToken);

    private static Task<ConnectionRow?> LoadByIdAsync(NpgsqlDataSource dataSource, Guid connectionId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "id = @key and provider = 'razorpay'", connectionId, cancellationToken);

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
                   webhook_verified_at, created_at
            from public.integration_connections
            where {where} and credential_type = 'razorpay_keys'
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
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.GetFieldValue<DateTimeOffset>(7));
    }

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

    private static string NewWebhookSecret() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string KeySecretContext(Guid organizationId) => $"{organizationId}:razorpay:key_secret";

    private static string WebhookSecretContext(Guid organizationId) => $"{organizationId}:razorpay:webhook_secret";

    public static IResult NotConfigured() => Results.Problem(
        "Connecting Razorpay is not set up on this server yet.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Razorpay unavailable");

    public static IResult NotConnected() => StorefrontImportEndpoints.NotConnected("Razorpay");

    [GeneratedRegex(@"^rzp_(test|live)_[A-Za-z0-9]{6,40}$")]
    private static partial Regex KeyIdPattern();
}
