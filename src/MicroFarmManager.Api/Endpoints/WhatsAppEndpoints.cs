using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Messaging;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// WhatsApp order intake for one farm: the farm's own WhatsApp Business number
/// (Meta Cloud API) posts customer messages to a signed webhook, each becomes an
/// order request in the farm's inbox, and nothing becomes a sales order until
/// someone confirms it. The apps create the order through POST /api/v1/orders
/// (so pricing and permissions are the usual ones) and then link it here, which
/// also sends the customer a confirmation.
/// </summary>
public static partial class WhatsAppEndpoints
{
    private const int MaxWebhookBytes = 1_048_576;
    private const int MaxListedRequests = 100;

    public sealed record ConnectRequest(
        string? PhoneNumberId,
        string? BusinessAccountId,
        string? AccessToken,
        string? AppSecret,
        Guid? FacilityId,
        bool? AcknowledgeOrders);

    /// <param name="BusinessAccountId">Offers need it. It can be added later, without the token and secret again.</param>
    public sealed record UpdateRequest(bool? AcknowledgeOrders, Guid? FacilityId, string? BusinessAccountId = null);

    public sealed record PhraseMapping(string? Phrase, Guid ProductId);

    /// <param name="SendReply">Defaults to true: message the customer that the order is confirmed.</param>
    public sealed record ConfirmRequest(Guid SalesOrderId, IReadOnlyList<PhraseMapping>? Mappings, bool? SendReply);

    public static IEndpointRouteBuilder MapWhatsAppEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/integrations/whatsapp").RequireAuthorization().RequireActiveMember();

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
            var canManage = await permissions.HasAnyPermissionAsync(["apps:manage"], cancellationToken);
            return Results.Ok(await StatusAsync(http, configuration, dataSource, secrets, connection, canManage, cancellationToken));
        }).RequirePermission("orders:view", "organization:manage", "apps:manage");

        group.MapPut("/", async (
            HttpContext http,
            ClaimsPrincipal user,
            [FromBody] ConnectRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IWhatsAppClient whatsApp,
            [FromServices] IConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            if (!secrets.IsConfigured)
            {
                return NotConfigured();
            }

            var orgId = tenant.FarmId.Value;
            var phoneNumberId = EndpointHelpers.TrimOrNull(request.PhoneNumberId);
            if (phoneNumberId is null || !MetaIdPattern().IsMatch(phoneNumberId))
            {
                return EndpointHelpers.Invalid("phoneNumberId", "Paste the Phone number ID from WhatsApp → API Setup in your Meta app (digits only).");
            }

            var businessAccountId = EndpointHelpers.TrimOrNull(request.BusinessAccountId);
            if (businessAccountId is not null && !MetaIdPattern().IsMatch(businessAccountId))
            {
                return EndpointHelpers.Invalid("businessAccountId", "The WhatsApp Business Account ID is digits only.");
            }

            var accessToken = EndpointHelpers.TrimOrNull(request.AccessToken);
            if (accessToken is null || accessToken.Length is < 20 or > 2048 || accessToken.Any(char.IsWhiteSpace))
            {
                return EndpointHelpers.Invalid("accessToken", "Paste a permanent access token from a System User with WhatsApp permissions.");
            }

            var appSecret = EndpointHelpers.TrimOrNull(request.AppSecret);
            if (appSecret is null || appSecret.Length is < 16 or > 128 || appSecret.Any(char.IsWhiteSpace))
            {
                return EndpointHelpers.Invalid("appSecret", "Paste the App secret from App settings → Basic in your Meta app.");
            }

            var facilityId = await ResolveFacilityAsync(dataSource, orgId, request.FacilityId, cancellationToken);
            if (facilityId is null)
            {
                return EndpointHelpers.Invalid("facilityId", "Choose an active facility for WhatsApp orders.");
            }

            WhatsAppPhoneNumber number;
            try
            {
                number = await whatsApp.GetPhoneNumberAsync(phoneNumberId, accessToken, cancellationToken);
            }
            catch (WhatsAppApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest, title: "WhatsApp rejected the connection");
            }

            try
            {
                await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    insert into public.whatsapp_connections
                        (organization_id, facility_id, phone_number_id, business_account_id, display_phone, verified_name,
                         access_token_ciphertext, app_secret_ciphertext, verify_token, acknowledge_orders, created_by)
                    values (@org_id, @facility_id, @phone_number_id, @business_account_id, @display_phone, @verified_name,
                            @token, @secret, @verify_token, @acknowledge, @created_by)
                    on conflict (organization_id) do update set
                        facility_id = excluded.facility_id,
                        phone_number_id = excluded.phone_number_id,
                        business_account_id = excluded.business_account_id,
                        display_phone = excluded.display_phone,
                        verified_name = excluded.verified_name,
                        access_token_ciphertext = excluded.access_token_ciphertext,
                        app_secret_ciphertext = excluded.app_secret_ciphertext,
                        acknowledge_orders = excluded.acknowledge_orders,
                        last_error = null
                    """;
                cmd.Parameters.AddWithValue("org_id", orgId);
                cmd.Parameters.AddWithValue("facility_id", facilityId.Value);
                cmd.Parameters.AddWithValue("phone_number_id", phoneNumberId);
                cmd.Parameters.AddTyped("business_account_id", NpgsqlDbType.Varchar, businessAccountId);
                cmd.Parameters.AddTyped("display_phone", NpgsqlDbType.Varchar, WhatsAppInbox.Clip(number.DisplayPhone, 32));
                cmd.Parameters.AddTyped("verified_name", NpgsqlDbType.Varchar, WhatsAppInbox.Clip(number.VerifiedName, 255));
                cmd.Parameters.AddWithValue("token", secrets.Seal(accessToken, WhatsAppInbox.TokenContext(orgId)));
                cmd.Parameters.AddWithValue("secret", secrets.Seal(appSecret, WhatsAppInbox.SecretContext(orgId)));
                cmd.Parameters.AddWithValue("verify_token", RandomNumberGenerator.GetHexString(40, lowercase: true));
                cmd.Parameters.AddWithValue("acknowledge", request.AcknowledgeOrders ?? true);
                cmd.Parameters.AddTyped("created_by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return Results.Problem(
                    "This WhatsApp number is already connected to another farm.",
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Number already connected");
            }

            var saved = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            return Results.Ok(await StatusAsync(http, configuration, dataSource, secrets, saved, true, cancellationToken));
        }).RequirePermission("apps:manage");

        group.MapPatch("/", async (
            HttpContext http,
            [FromBody] UpdateRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IWhatsAppClient whatsApp,
            [FromServices] IConfiguration configuration,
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
                    return EndpointHelpers.Invalid("facilityId", "Choose an active facility for WhatsApp orders.");
                }

                facilityId = resolved.Value;
            }

            var businessAccountId = EndpointHelpers.TrimOrNull(request.BusinessAccountId);
            if (businessAccountId is not null)
            {
                if (!MetaIdPattern().IsMatch(businessAccountId))
                {
                    return EndpointHelpers.Invalid("businessAccountId", "The WhatsApp Business Account ID is digits only.");
                }

                try
                {
                    // Listing its messages is what offers do first, so it shows the ID is right and the token may use it.
                    var token = secrets.Open(connection.AccessToken, WhatsAppInbox.TokenContext(orgId));
                    await whatsApp.ListTemplatesAsync(businessAccountId, token, cancellationToken);
                }
                catch (WhatsAppApiException exception) when (exception is { ErrorCode: null, Status: null })
                {
                    return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Couldn't reach Meta");
                }
                catch (Exception exception) when (exception is WhatsAppApiException or CryptographicException)
                {
                    return EndpointHelpers.Invalid(
                        "businessAccountId",
                        "Meta didn't accept this ID. Check it, and that your token has whatsapp_business_management.");
                }
            }

            await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    update public.whatsapp_connections
                    set acknowledge_orders = @acknowledge, facility_id = @facility_id,
                        business_account_id = coalesce(@business_account_id, business_account_id)
                    where id = @id and organization_id = @org_id
                    """;
                cmd.Parameters.AddTyped("business_account_id", NpgsqlDbType.Varchar, businessAccountId);
                cmd.Parameters.AddWithValue("id", connection.Id);
                cmd.Parameters.AddWithValue("org_id", orgId);
                cmd.Parameters.AddWithValue("acknowledge", request.AcknowledgeOrders ?? connection.AcknowledgeOrders);
                cmd.Parameters.AddWithValue("facility_id", facilityId);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            var saved = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            return Results.Ok(await StatusAsync(http, configuration, dataSource, secrets, saved, true, cancellationToken));
        }).RequirePermission("apps:manage");

        group.MapDelete("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "delete from public.whatsapp_connections where organization_id = @org_id";
            cmd.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return Results.NoContent();
        }).RequirePermission("apps:manage");

        group.MapGet("/requests", async (
            HttpContext http,
            string? status,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            var filter = string.IsNullOrWhiteSpace(status) ? WhatsAppRequestStatuses.NeedsReview : status.Trim();
            if (filter != "all" && !WhatsAppRequestStatuses.All.Contains(filter))
            {
                return EndpointHelpers.Invalid(nameof(status), "Status must be needs_review, confirmed, skipped or all.");
            }

            var orgId = tenant.FarmId.Value;
            var connection = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            if (connection is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken)).Allows(connection.FacilityId))
            {
                return Results.Ok(Array.Empty<object>());
            }

            return Results.Ok(await ListRequestsAsync(dataSource, orgId, filter == "all" ? null : filter, cancellationToken));
        }).RequirePermission("orders:view");

        group.MapPost("/requests/{id:guid}/confirm", async (
            Guid id,
            HttpContext http,
            ClaimsPrincipal user,
            [FromBody] ConfirmRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] WhatsAppInbox inbox,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (request.SalesOrderId == Guid.Empty)
            {
                return EndpointHelpers.Invalid("salesOrderId", "Create the order first, then confirm the WhatsApp request with its id.");
            }

            var mappings = request.Mappings ?? [];
            if (mappings.Count > 50)
            {
                return EndpointHelpers.Invalid("mappings", "Send at most 50 phrase mappings.");
            }

            var normalizedMappings = new List<(string Phrase, Guid ProductId)>();
            foreach (var mapping in mappings)
            {
                if (WhatsAppOrderParser.NormalizePhrase(mapping.Phrase) is not { } phrase || mapping.ProductId == Guid.Empty)
                {
                    return EndpointHelpers.Invalid("mappings", "Each mapping needs the customer's wording and a product.");
                }

                normalizedMappings.Add((phrase, mapping.ProductId));
            }

            var orgId = tenant.FarmId.Value;
            var connection = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            if (!(await FacilityAccess.GetScopeAsync(http, cancellationToken)).Allows(connection.FacilityId))
            {
                return EndpointHelpers.FacilityForbidden();
            }

            string waId;
            await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
            await using (var tx = await conn.BeginTransactionAsync(cancellationToken))
            {
                string requestStatus;
                Guid? linkedOrder;
                await using (var load = EndpointHelpers.Sql(conn, tx, """
                    select status, sales_order_id, wa_id from public.whatsapp_order_requests
                    where id = @id and organization_id = @org_id
                    for update
                    """))
                {
                    load.Parameters.AddWithValue("id", id);
                    load.Parameters.AddWithValue("org_id", orgId);
                    await using var reader = await load.ExecuteReaderAsync(cancellationToken);
                    if (!await reader.ReadAsync(cancellationToken))
                    {
                        return EndpointHelpers.NotFound("No WhatsApp order request with that id.");
                    }

                    requestStatus = reader.GetString(0);
                    linkedOrder = reader.IsDBNull(1) ? null : reader.GetGuid(1);
                    waId = reader.GetString(2);
                }

                if (requestStatus == WhatsAppRequestStatuses.Confirmed && linkedOrder == request.SalesOrderId)
                {
                    return Results.Ok(new { status = requestStatus, salesOrderId = linkedOrder, replySent = false, replyError = (string?)null });
                }

                if (requestStatus != WhatsAppRequestStatuses.NeedsReview)
                {
                    return Results.Problem(
                        $"This WhatsApp order was already {(requestStatus == WhatsAppRequestStatuses.Skipped ? "skipped" : "confirmed")}.",
                        statusCode: StatusCodes.Status409Conflict,
                        title: "Already reviewed");
                }

                Guid? customerId = null;
                await using (var order = EndpointHelpers.Sql(conn, tx, """
                    select customer_id from public.sales_orders where id = @id and organization_id = @org_id
                    """))
                {
                    order.Parameters.AddWithValue("id", request.SalesOrderId);
                    order.Parameters.AddWithValue("org_id", orgId);
                    customerId = await order.ExecuteScalarAsync(cancellationToken) as Guid?;
                }

                if (customerId is null)
                {
                    return EndpointHelpers.Invalid("salesOrderId", "That order does not exist.");
                }

                if (normalizedMappings.Count > 0)
                {
                    var productIds = normalizedMappings.Select(m => m.ProductId).Distinct().ToArray();
                    await using (var check = EndpointHelpers.Sql(conn, tx, """
                        select count(*) from public.products
                        where organization_id = @org_id and id = any(@ids) and is_active and loose_unit is null
                        """))
                    {
                        check.Parameters.AddWithValue("org_id", orgId);
                        check.Parameters.AddWithValue("ids", productIds);
                        if ((long)(await check.ExecuteScalarAsync(cancellationToken))! != productIds.Length)
                        {
                            return EndpointHelpers.Invalid("mappings", "Pick active products from your catalog.");
                        }
                    }

                    foreach (var (phrase, productId) in normalizedMappings)
                    {
                        await using var upsert = EndpointHelpers.Sql(conn, tx, """
                            insert into public.whatsapp_phrase_mappings (connection_id, organization_id, phrase, product_id)
                            values (@connection_id, @org_id, @phrase, @product_id)
                            on conflict (connection_id, phrase) do update set product_id = excluded.product_id
                            """);
                        upsert.Parameters.AddWithValue("connection_id", connection.Id);
                        upsert.Parameters.AddWithValue("org_id", orgId);
                        upsert.Parameters.AddWithValue("phrase", phrase);
                        upsert.Parameters.AddWithValue("product_id", productId);
                        await upsert.ExecuteNonQueryAsync(cancellationToken);
                    }
                }

                await using (var update = EndpointHelpers.Sql(conn, tx, """
                    update public.whatsapp_order_requests
                    set status = 'confirmed', sales_order_id = @order_id, customer_id = @customer_id,
                        reviewed_by = @reviewed_by, reviewed_at = now(), reply_error = null
                    where id = @id
                    """))
                {
                    update.Parameters.AddWithValue("id", id);
                    update.Parameters.AddWithValue("order_id", request.SalesOrderId);
                    update.Parameters.AddWithValue("customer_id", customerId.Value);
                    update.Parameters.AddTyped("reviewed_by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
                    await update.ExecuteNonQueryAsync(cancellationToken);
                }

                // Staff typed the order in, but the customer placed it on WhatsApp.
                await using (var source = EndpointHelpers.Sql(conn, tx, """
                    update public.sales_orders set channel = 'whatsapp'
                    where id = @order_id and organization_id = @org_id and channel = 'staff'
                    """))
                {
                    source.Parameters.AddWithValue("order_id", request.SalesOrderId);
                    source.Parameters.AddWithValue("org_id", orgId);
                    await source.ExecuteNonQueryAsync(cancellationToken);
                }

                await tx.CommitAsync(cancellationToken);
            }

            string? replyError = null;
            var replySent = false;
            if (request.SendReply ?? true)
            {
                var text = await ConfirmationTextAsync(dataSource, orgId, request.SalesOrderId, cancellationToken);
                replyError = await inbox.SendAsync(connection, waId, text, id, cancellationToken);
                replySent = replyError is null;
                if (replyError is not null)
                {
                    await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = "update public.whatsapp_order_requests set reply_error = @error where id = @id";
                    cmd.Parameters.AddWithValue("id", id);
                    cmd.Parameters.AddWithValue("error", WhatsAppInbox.Clip(replyError, 1000)!);
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }
            }

            realtime.Publish(orgId, WhatsAppInbox.RequestEvent, new { requestId = id, status = WhatsAppRequestStatuses.Confirmed, salesOrderId = request.SalesOrderId });
            return Results.Ok(new { status = WhatsAppRequestStatuses.Confirmed, salesOrderId = request.SalesOrderId, replySent, replyError });
        }).RequirePermission("orders:create");

        group.MapPost("/requests/{id:guid}/skip", async (
            Guid id,
            HttpContext http,
            ClaimsPrincipal user,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var connection = await LoadByOrganizationAsync(dataSource, orgId, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            if (!(await FacilityAccess.GetScopeAsync(http, cancellationToken)).Allows(connection.FacilityId))
            {
                return EndpointHelpers.FacilityForbidden();
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                update public.whatsapp_order_requests
                set status = 'skipped', reviewed_by = @reviewed_by, reviewed_at = now()
                where id = @id and organization_id = @org_id and status = 'needs_review'
                """;
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("org_id", orgId);
            cmd.Parameters.AddTyped("reviewed_by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return EndpointHelpers.NotFound("No WhatsApp order waiting for review with that id.");
            }

            realtime.Publish(orgId, WhatsAppInbox.RequestEvent, new { requestId = id, status = WhatsAppRequestStatuses.Skipped });
            return Results.NoContent();
        }).RequirePermission("orders:create");

        app.MapGet("/api/v1/integrations/whatsapp/webhooks/{connectionId:guid}", async (
            Guid connectionId,
            [FromQuery(Name = "hub.mode")] string? mode,
            [FromQuery(Name = "hub.verify_token")] string? verifyToken,
            [FromQuery(Name = "hub.challenge")] string? challenge,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadByIdAsync(dataSource, connectionId, cancellationToken);
            if (connection is null
                || mode != "subscribe"
                || string.IsNullOrEmpty(challenge)
                || challenge.Length > 256
                || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(verifyToken ?? string.Empty),
                    Encoding.UTF8.GetBytes(connection.VerifyToken)))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return Results.Text(challenge, "text/plain");
        }).AllowAnonymous();

        app.MapPost("/api/v1/integrations/whatsapp/webhooks/{connectionId:guid}", async (
            Guid connectionId,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] WhatsAppInbox inbox,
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

            string appSecret;
            try
            {
                appSecret = secrets.Open(connection.AppSecret, WhatsAppInbox.SecretContext(connection.OrganizationId));
            }
            catch (CryptographicException)
            {
                return Results.StatusCode(StatusCodes.Status410Gone);
            }

            if (!IsValidSignature(body, http.Request.Headers["X-Hub-Signature-256"].ToString(), appSecret))
            {
                return Results.Unauthorized();
            }

            WebhookBatch batch;
            try
            {
                using var document = JsonDocument.Parse(body);
                batch = ReadWebhook(document.RootElement, connection.PhoneNumberId);
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                return Results.BadRequest();
            }

            foreach (var message in batch.Messages)
            {
                await inbox.ReceiveAsync(connection, message, cancellationToken);
            }

            await SaveStatusesAsync(dataSource, inbox, connection, batch.Statuses, cancellationToken);
            await SaveOfferNewsAsync(dataSource, connection, batch, cancellationToken);

            if (batch.Messages.Count > 0)
            {
                loggerFactory.CreateLogger(typeof(WhatsAppEndpoints)).LogInformation(
                    "WhatsApp webhook for connection {ConnectionId} received {Count} message(s).", connection.Id, batch.Messages.Count);
            }

            return Results.Ok();
        }).AllowAnonymous().DisableAntiforgery();

        return app;
    }

    /// <summary>Meta signs each webhook body with the app secret: X-Hub-Signature-256: sha256=&lt;hex&gt;.</summary>
    public static bool IsValidSignature(byte[] body, string? signatureHeader, string appSecret)
    {
        const string prefix = "sha256=";
        if (string.IsNullOrWhiteSpace(signatureHeader) || !signatureHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        byte[] provided;
        try
        {
            provided = Convert.FromHexString(signatureHeader[prefix.Length..].Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), body);
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    /// <summary>
    /// Meta can tell us that a message arrived before we've written down its id. So news about one we don't know is tried
    /// once more, a moment later.
    /// </summary>
    private static async Task SaveStatusesAsync(
        NpgsqlDataSource dataSource,
        WhatsAppInbox inbox,
        WhatsAppConnection connection,
        IReadOnlyList<WebhookStatus> statuses,
        CancellationToken cancellationToken)
    {
        var unknown = await TryAsync(statuses);
        if (unknown.Any(status => status.Status != "sent"))
        {
            await Task.Delay(1500, cancellationToken);
            await TryAsync(unknown);
        }

        async Task<List<WebhookStatus>> TryAsync(IReadOnlyList<WebhookStatus> tried)
        {
            var missing = new List<WebhookStatus>();
            foreach (var status in tried)
            {
                if (await inbox.UpdateStatusAsync(connection, status.Wamid, status.Status, status.Error, cancellationToken))
                {
                    continue;
                }

                await using var open = await dataSource.OpenConnectionAsync(cancellationToken);
                if (!await OfferDelivery.ApplyAsync(
                    open, connection.OrganizationId, status.Wamid, status.Status, status.ErrorCode, status.Error, cancellationToken))
                {
                    missing.Add(status);
                }
            }

            return missing;
        }
    }

    /// <summary>Who turned offers off or on inside WhatsApp, and which messages Meta approved or not.</summary>
    private static async Task SaveOfferNewsAsync(
        NpgsqlDataSource dataSource, WhatsAppConnection connection, WebhookBatch batch, CancellationToken cancellationToken)
    {
        if (batch.Choices.Count == 0 && batch.Templates.Count == 0)
        {
            return;
        }

        await using var open = await dataSource.OpenConnectionAsync(cancellationToken);
        foreach (var choice in batch.Choices)
        {
            await OfferDelivery.SaveReplyAsync(open, connection.OrganizationId, $"+{choice.WaId}", choice.Wants, choice.At, cancellationToken);
        }

        foreach (var template in batch.Templates)
        {
            await using var command = new NpgsqlCommand("""
                update public.whatsapp_templates set status = @status, rejected_reason = @reason, last_synced_at = now()
                where organization_id = @org_id and meta_template_id = @meta_id
                """, open);
            command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, connection.OrganizationId)
                .AddTyped("meta_id", NpgsqlDbType.Text, template.MetaTemplateId)
                .AddTyped("status", NpgsqlDbType.Text, template.Status)
                .AddTyped("reason", NpgsqlDbType.Text, template.Reason);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <param name="ErrorCode">Meta's number for why it failed.</param>
    public sealed record WebhookStatus(string Wamid, string Status, string? Error, string? ErrorCode = null);

    /// <summary>Somebody turned offers from the brand off or on in WhatsApp itself.</summary>
    public sealed record WebhookChoice(string WaId, bool Wants, DateTimeOffset? At = null);

    /// <param name="Status">In our own words, as <see cref="WhatsAppOffers.StatusOf"/> gives them.</param>
    public sealed record WebhookTemplate(string MetaTemplateId, string Status, string? Reason);

    public sealed record WebhookBatch(
        IReadOnlyList<WhatsAppInboundMessage> Messages,
        IReadOnlyList<WebhookStatus> Statuses,
        IReadOnlyList<WebhookChoice> Choices,
        IReadOnlyList<WebhookTemplate> Templates);

    /// <summary>
    /// Pulls customer messages, delivery statuses and choices about offers for this phone number out of a Cloud API webhook
    /// body, and what Meta decided about messages. That last news is about the account, so it names no number.
    /// </summary>
    public static WebhookBatch ReadWebhook(JsonElement root, string phoneNumberId)
    {
        var messages = new List<WhatsAppInboundMessage>();
        var statuses = new List<WebhookStatus>();
        var choices = new List<WebhookChoice>();
        var templates = new List<WebhookTemplate>();
        if (!root.TryGetProperty("entry", out var entries) || entries.ValueKind != JsonValueKind.Array)
        {
            return new(messages, statuses, choices, templates);
        }

        foreach (var entry in entries.EnumerateArray())
        {
            if (!entry.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var change in changes.EnumerateArray())
            {
                var field = Text(change, "field");
                if (field is not ("messages" or "user_preferences" or "message_template_status_update") || !change.TryGetProperty("value", out var value))
                {
                    continue;
                }

                if (field == "message_template_status_update")
                {
                    if (TextOrNumber(value, "message_template_id") is { } templateId && Text(value, "event") is { } decided)
                    {
                        templates.Add(new WebhookTemplate(
                            templateId, WhatsAppOffers.StatusOf(decided), Text(value, "reason") is { Length: > 0 } reason && reason != "NONE" ? reason : null));
                    }

                    continue;
                }

                if (!value.TryGetProperty("metadata", out var metadata) || Text(metadata, "phone_number_id") != phoneNumberId)
                {
                    continue;
                }

                if (field == "user_preferences")
                {
                    if (value.TryGetProperty("user_preferences", out var preferences) && preferences.ValueKind == JsonValueKind.Array)
                    {
                        choices.AddRange(
                            from preference in preferences.EnumerateArray()
                            let who = Text(preference, "wa_id")
                            let choice = Text(preference, "value")
                            where Text(preference, "category") == "marketing_messages" && (choice is "stop" or "resume")
                                && who is not null && WaIdPattern().IsMatch(who)
                            select new WebhookChoice(who, choice == "resume", When(preference)));
                    }

                    continue;
                }

                var names = new Dictionary<string, string>(StringComparer.Ordinal);
                if (value.TryGetProperty("contacts", out var contacts) && contacts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var contact in contacts.EnumerateArray())
                    {
                        if (Text(contact, "wa_id") is { } waId
                            && contact.TryGetProperty("profile", out var profile)
                            && Text(profile, "name") is { } name)
                        {
                            names[waId] = name;
                        }
                    }
                }

                if (value.TryGetProperty("messages", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        var from = Text(item, "from");
                        var wamid = Text(item, "id");
                        if (from is null || !WaIdPattern().IsMatch(from) || wamid is null || wamid.Length > 255
                            || MessageBody(item) is not { } messageBody)
                        {
                            continue;
                        }

                        messages.Add(new WhatsAppInboundMessage(from, names.GetValueOrDefault(from), wamid, messageBody, When(item)));
                    }
                }

                if (value.TryGetProperty("statuses", out var updates) && updates.ValueKind == JsonValueKind.Array)
                {
                    foreach (var update in updates.EnumerateArray())
                    {
                        if (Text(update, "id") is not { } wamid || Text(update, "status") is not { } status)
                        {
                            continue;
                        }

                        string? error = null, errorCode = null;
                        if (update.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
                        {
                            var first = errors[0];
                            error = (first.TryGetProperty("error_data", out var data) ? Text(data, "details") : null)
                                ?? Text(first, "message")
                                ?? Text(first, "title");
                            errorCode = TextOrNumber(first, "code");
                        }

                        statuses.Add(new WebhookStatus(wamid, status, error, errorCode));
                    }
                }
            }
        }

        return new(messages, statuses, choices, templates);
    }

    /// <summary>Meta's seconds since 1970, which it writes as text in one place and as a number in another.</summary>
    private static DateTimeOffset? When(JsonElement item) =>
        long.TryParse(TextOrNumber(item, "timestamp"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and < 99_999_999_999
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    private static string? TextOrNumber(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetRawText()
            : Text(element, property);

    private static string? MessageBody(JsonElement message)
    {
        var type = Text(message, "type");
        string? Nested(string property, string field) =>
            message.TryGetProperty(property, out var inner) && inner.ValueKind == JsonValueKind.Object ? Text(inner, field) : null;

        var body = type switch
        {
            "text" => Nested("text", "body"),
            "button" => Nested("button", "text"),
            "interactive" => message.TryGetProperty("interactive", out var interactive)
                ? (interactive.TryGetProperty("button_reply", out var button) ? Text(button, "title")
                    : interactive.TryGetProperty("list_reply", out var list) ? Text(list, "title") : null)
                : null,
            "image" => WithCaption("[Photo]", Nested("image", "caption")),
            "video" => WithCaption("[Video]", Nested("video", "caption")),
            "document" => WithCaption("[Document]", Nested("document", "caption")),
            "audio" => "[Voice message: open WhatsApp to listen]",
            "location" => "[Location shared]",
            "contacts" => "[Contact card]",
            _ => null,
        };
        return string.IsNullOrWhiteSpace(body) ? null : body.Trim();
    }

    private static string WithCaption(string placeholder, string? caption) =>
        string.IsNullOrWhiteSpace(caption) ? placeholder : $"{placeholder}\n{caption.Trim()}";

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static async Task<string> ConfirmationTextAsync(NpgsqlDataSource dataSource, Guid orgId, Guid orderId, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select order_number, target_delivery_date, total_amount, currency::text from public.sales_orders
            where id = @id and organization_id = @org_id;
            select product_name, quantity_ordered from public.sales_order_lines
            where sales_order_id = @id and organization_id = @org_id and line_kind = 'product'
            order by line_number;
            """;
        cmd.Parameters.AddWithValue("id", orderId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        string orderNumber = string.Empty, currency = string.Empty;
        DateOnly delivery = default;
        decimal total = 0;
        if (await reader.ReadAsync(cancellationToken))
        {
            orderNumber = reader.GetString(0).ToUpperInvariant();
            delivery = reader.GetFieldValue<DateOnly>(1);
            total = reader.GetDecimal(2);
            currency = reader.GetString(3).Trim();
        }

        text.Append("Your order is confirmed. Order ").Append(orderNumber).Append('\n');
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            text.Append("• ")
                .Append(reader.GetDecimal(1).ToString("0.##", CultureInfo.InvariantCulture))
                .Append(" × ")
                .Append(reader.GetString(0))
                .Append('\n');
        }

        text.Append("Delivery: ").Append(delivery.ToString("dddd d MMM", CultureInfo.InvariantCulture)).Append('\n');
        text.Append("Total: ").Append(EndpointHelpers.MoneyText(total, currency)).Append('\n');
        text.Append("Thank you!");
        return text.ToString();
    }

    private static async Task<List<object>> ListRequestsAsync(
        NpgsqlDataSource dataSource,
        Guid orgId,
        string? status,
        CancellationToken cancellationToken)
    {
        var rows = new List<RequestRow>();
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                select r.id, r.wa_id, r.profile_name, r.customer_id, c.name, r.message_text, r.parsed_lines::text,
                       r.requested_date, r.status, r.sales_order_id, so.order_number, r.reply_error, r.last_message_at, r.created_at
                from public.whatsapp_order_requests r
                left join public.customers c on c.id = r.customer_id and c.organization_id = r.organization_id
                left join public.sales_orders so on so.id = r.sales_order_id and so.organization_id = r.organization_id
                where r.organization_id = @org_id
                  and (@status::text is null or r.status = @status)
                order by r.last_message_at desc
                limit {MaxListedRequests}
                """;
            cmd.Parameters.AddWithValue("org_id", orgId);
            cmd.Parameters.AddTyped("status", NpgsqlDbType.Text, status);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new RequestRow(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetString(5),
                    JsonSerializer.Deserialize<List<ParsedOrderLine>>(reader.GetString(6), WhatsAppInbox.Json) ?? [],
                    reader.IsDBNull(7) ? null : reader.GetFieldValue<DateOnly>(7),
                    reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetGuid(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.GetFieldValue<DateTimeOffset>(12),
                    reader.GetFieldValue<DateTimeOffset>(13)));
            }
        }

        var productIds = rows.SelectMany(r => r.Lines).Where(l => l.ProductId is not null).Select(l => l.ProductId!.Value).Distinct().ToArray();
        var products = new Dictionary<Guid, (string Name, string? Sku, decimal? UnitPrice, string Currency)>();
        if (productIds.Length > 0)
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                select p.id, p.name, p.sku,
                       private.product_price_on(p.unit_price, p.sale_price, p.sale_starts_on, p.sale_ends_on,
                           (now() at time zone coalesce(nullif(o.timezone, ''), 'UTC'))::date),
                       p.currency::text
                from public.products p
                join public.organizations o on o.id = p.organization_id
                where p.organization_id = @org_id and p.id = any(@ids) and p.is_active
                """;
            cmd.Parameters.AddWithValue("org_id", orgId);
            cmd.Parameters.AddWithValue("ids", productIds);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                products[reader.GetGuid(0)] = (
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetDecimal(3),
                    reader.GetString(4).Trim());
            }
        }

        return rows.Select(r => (object)new
        {
            id = r.Id,
            waId = r.WaId,
            phone = $"+{r.WaId}",
            profileName = r.ProfileName,
            customerId = r.CustomerId,
            customerName = r.CustomerName,
            messageText = r.MessageText,
            requestedDate = r.RequestedDate,
            status = r.Status,
            salesOrderId = r.SalesOrderId,
            orderNumber = r.OrderNumber,
            replyError = r.ReplyError,
            lastMessageAt = r.LastMessageAt,
            createdAt = r.CreatedAt,
            lines = r.Lines.Select(line =>
            {
                var found = line.ProductId is { } pid && products.TryGetValue(pid, out var product) ? product : default;
                var matched = line.ProductId is { } p && products.ContainsKey(p);
                return new
                {
                    phrase = line.Phrase,
                    quantity = line.Quantity,
                    productId = matched ? line.ProductId : null,
                    productName = matched ? found.Name : null,
                    productSku = matched ? found.Sku : null,
                    unitPrice = matched ? found.UnitPrice : null,
                    currency = matched ? found.Currency : null,
                };
            }).ToArray(),
        }).ToList();
    }

    private sealed record RequestRow(
        Guid Id,
        string WaId,
        string? ProfileName,
        Guid? CustomerId,
        string? CustomerName,
        string MessageText,
        List<ParsedOrderLine> Lines,
        DateOnly? RequestedDate,
        string Status,
        Guid? SalesOrderId,
        string? OrderNumber,
        string? ReplyError,
        DateTimeOffset LastMessageAt,
        DateTimeOffset CreatedAt);

    private static async Task<object> StatusAsync(
        HttpContext http,
        IConfiguration configuration,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        WhatsAppConnection? connection,
        bool canManage,
        CancellationToken cancellationToken)
    {
        if (connection is null)
        {
            return new { configured = secrets.IsConfigured, connected = false };
        }

        long needsReview;
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "select count(*) from public.whatsapp_order_requests where connection_id = @id and status = 'needs_review'";
            cmd.Parameters.AddWithValue("id", connection.Id);
            needsReview = (long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        }

        return new
        {
            configured = secrets.IsConfigured,
            connected = true,
            phoneNumberId = connection.PhoneNumberId,
            businessAccountId = connection.BusinessAccountId,
            displayPhone = connection.DisplayPhone,
            verifiedName = connection.VerifiedName,
            facilityId = connection.FacilityId,
            acknowledgeOrders = connection.AcknowledgeOrders,
            webhookUrl = canManage ? $"{PublicBaseUrl(http, configuration)}/api/v1/integrations/whatsapp/webhooks/{connection.Id}" : null,
            verifyToken = canManage ? connection.VerifyToken : null,
            lastMessageAt = connection.LastMessageAt,
            lastError = connection.LastError,
            needsReviewCount = needsReview,
        };
    }

    private static IResult NotConfigured() => Results.Problem(
        "Integrations are not set up on this server yet.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Integrations unavailable");

    private static IResult NotConnected() => EndpointHelpers.NotFound("WhatsApp is not connected.");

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

    private static Task<WhatsAppConnection?> LoadByOrganizationAsync(NpgsqlDataSource dataSource, Guid organizationId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "organization_id = @key", organizationId, cancellationToken);

    private static Task<WhatsAppConnection?> LoadByIdAsync(NpgsqlDataSource dataSource, Guid connectionId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "id = @key", connectionId, cancellationToken);

    private static async Task<WhatsAppConnection?> LoadAsync(NpgsqlDataSource dataSource, string where, Guid key, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            select id, organization_id, facility_id, phone_number_id, business_account_id, display_phone, verified_name,
                   access_token_ciphertext, app_secret_ciphertext, verify_token, acknowledge_orders, last_message_at, last_error
            from public.whatsapp_connections
            where {where}
            """;
        cmd.Parameters.AddWithValue("key", key);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new WhatsAppConnection(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetFieldValue<byte[]>(7),
            reader.GetFieldValue<byte[]>(8),
            reader.GetString(9),
            reader.GetBoolean(10),
            reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
            reader.IsDBNull(12) ? null : reader.GetString(12));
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

    [GeneratedRegex("^[0-9]{5,32}$")]
    private static partial Regex MetaIdPattern();

    [GeneratedRegex("^[0-9]{6,20}$")]
    private static partial Regex WaIdPattern();
}
