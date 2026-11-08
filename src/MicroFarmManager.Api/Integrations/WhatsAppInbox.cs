using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Application.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

public sealed record WhatsAppConnection(
    Guid Id,
    Guid OrganizationId,
    Guid FacilityId,
    string PhoneNumberId,
    string? BusinessAccountId,
    string? DisplayPhone,
    string? VerifiedName,
    byte[] AccessToken,
    byte[] AppSecret,
    string VerifyToken,
    bool AcknowledgeOrders,
    DateTimeOffset? LastMessageAt,
    string? LastError);

/// <param name="Body">Text the customer sent; other message types arrive as a bracketed placeholder such as "[Voice message]".</param>
public sealed record WhatsAppInboundMessage(string WaId, string? ProfileName, string Wamid, string Body);

public static class WhatsAppRequestStatuses
{
    public const string NeedsReview = "needs_review";
    public const string Confirmed = "confirmed";
    public const string Skipped = "skipped";

    public static readonly string[] All = [NeedsReview, Confirmed, Skipped];
}

/// <summary>
/// Turns inbound WhatsApp messages into order requests for the farm to review,
/// and sends (and records) the farm's replies.
/// </summary>
public sealed partial class WhatsAppInbox(
    NpgsqlDataSource dataSource,
    SecretBox secrets,
    IWhatsAppClient whatsApp,
    IRealtimeEventService realtime,
    ILogger<WhatsAppInbox> logger)
{
    public const string RequestEvent = "whatsapp.order_request";
    public const string AcknowledgementText = "Thanks! We've received your order and will confirm it shortly.";

    /// <summary>Messages a customer sends within this window extend the order they are still writing.</summary>
    private static readonly TimeSpan FollowUpWindow = TimeSpan.FromMinutes(30);

    private const int MaxRequestText = 8000;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string TokenContext(Guid organizationId) => $"{organizationId}:whatsapp:access_token";

    public static string SecretContext(Guid organizationId) => $"{organizationId}:whatsapp:app_secret";

    public async Task ReceiveAsync(WhatsAppConnection connection, WhatsAppInboundMessage message, CancellationToken cancellationToken)
    {
        if (IsMarketingStop(message.Body))
        {
            await ApplyMarketingStopAsync(connection.OrganizationId, message.WaId, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        Guid requestId;
        bool created;
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var tx = await conn.BeginTransactionAsync(cancellationToken))
        {
            await using (var lockCmd = EndpointHelpers.Sql(conn, tx, "select pg_advisory_xact_lock(hashtext(@key))"))
            {
                lockCmd.Parameters.AddWithValue("key", $"whatsapp:{connection.Id}:{message.WaId}");
                await lockCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            Guid messageId;
            await using (var insert = EndpointHelpers.Sql(conn, tx, """
                insert into public.whatsapp_messages (organization_id, connection_id, direction, wamid, wa_id, body, status)
                values (@org_id, @connection_id, 'in', @wamid, @wa_id, @body, 'received')
                on conflict (connection_id, wamid) do nothing
                returning id
                """))
            {
                insert.Parameters.AddWithValue("org_id", connection.OrganizationId);
                insert.Parameters.AddWithValue("connection_id", connection.Id);
                insert.Parameters.AddWithValue("wamid", message.Wamid);
                insert.Parameters.AddWithValue("wa_id", message.WaId);
                insert.Parameters.AddWithValue("body", Clip(message.Body, MaxRequestText)!);
                if (await insert.ExecuteScalarAsync(cancellationToken) is not Guid inserted)
                {
                    return;
                }

                messageId = inserted;
            }

            string? existingText = null;
            Guid? existingId = null, customerId = null;
            await using (var open = EndpointHelpers.Sql(conn, tx, """
                select id, message_text, customer_id from public.whatsapp_order_requests
                where connection_id = @connection_id and wa_id = @wa_id and status = 'needs_review'
                  and last_message_at > now() - @window
                order by last_message_at desc
                limit 1
                for update
                """))
            {
                open.Parameters.AddWithValue("connection_id", connection.Id);
                open.Parameters.AddWithValue("wa_id", message.WaId);
                open.Parameters.AddWithValue("window", FollowUpWindow);
                await using var reader = await open.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    existingId = reader.GetGuid(0);
                    existingText = reader.GetString(1);
                    customerId = reader.IsDBNull(2) ? null : reader.GetGuid(2);
                }
            }

            var text = Clip(existingText is null ? message.Body : $"{existingText}\n{message.Body}", MaxRequestText)!;
            customerId ??= await MatchCustomerAsync(conn, tx, connection.OrganizationId, message.WaId, cancellationToken);
            var parsed = await ParseAsync(conn, tx, connection, text, cancellationToken);

            await using (var upsert = EndpointHelpers.Sql(conn, tx, existingId is null
                ? """
                    insert into public.whatsapp_order_requests
                        (organization_id, connection_id, wa_id, profile_name, customer_id, message_text, parsed_lines, requested_date)
                    values (@org_id, @connection_id, @wa_id, @profile_name, @customer_id, @text, @lines, @requested_date)
                    returning id
                    """
                : """
                    update public.whatsapp_order_requests
                    set message_text = @text, parsed_lines = @lines, requested_date = coalesce(@requested_date, requested_date),
                        customer_id = @customer_id, profile_name = coalesce(@profile_name, profile_name), last_message_at = now()
                    where id = @id
                    returning id
                    """))
            {
                upsert.Parameters.AddWithValue("org_id", connection.OrganizationId);
                upsert.Parameters.AddWithValue("connection_id", connection.Id);
                upsert.Parameters.AddWithValue("wa_id", message.WaId);
                upsert.Parameters.AddTyped("profile_name", NpgsqlDbType.Varchar, Clip(message.ProfileName, 150));
                upsert.Parameters.AddTyped("customer_id", NpgsqlDbType.Uuid, customerId);
                upsert.Parameters.AddWithValue("text", text);
                upsert.Parameters.AddTyped("lines", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(parsed.Lines, Json));
                upsert.Parameters.AddTyped("requested_date", NpgsqlDbType.Date, parsed.RequestedDate);
                upsert.Parameters.AddTyped("id", NpgsqlDbType.Uuid, existingId);
                requestId = (Guid)(await upsert.ExecuteScalarAsync(cancellationToken))!;
            }

            await using (var link = EndpointHelpers.Sql(conn, tx, """
                update public.whatsapp_messages set request_id = @request_id where id = @message_id;
                update public.whatsapp_connections set last_message_at = now() where id = @connection_id;
                """))
            {
                link.Parameters.AddWithValue("request_id", requestId);
                link.Parameters.AddWithValue("message_id", messageId);
                link.Parameters.AddWithValue("connection_id", connection.Id);
                await link.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            created = existingId is null;
        }

        realtime.Publish(connection.OrganizationId, RequestEvent, new { requestId, status = WhatsAppRequestStatuses.NeedsReview, created });

        if (created && connection.AcknowledgeOrders)
        {
            await SendAsync(connection, message.WaId, AcknowledgementText, requestId, cancellationToken);
        }
    }

    /// <summary>Sends a text reply and records it; returns the error to show the farm, or null when sent.</summary>
    public async Task<string?> SendAsync(
        WhatsAppConnection connection,
        string waId,
        string body,
        Guid? requestId,
        CancellationToken cancellationToken)
    {
        string? wamid = null, error = null;
        var tokenRejected = false;
        try
        {
            var token = secrets.Open(connection.AccessToken, TokenContext(connection.OrganizationId));
            wamid = await whatsApp.SendTextAsync(connection.PhoneNumberId, token, waId, body, cancellationToken);
        }
        catch (WhatsAppApiException exception)
        {
            error = exception.Message;
            tokenRejected = exception.ErrorCode is 190 or 10 or 200 || exception.Status == System.Net.HttpStatusCode.Unauthorized;
            logger.LogWarning("WhatsApp reply for connection {ConnectionId} failed: {Error}", connection.Id, exception.Message);
        }
        catch (CryptographicException)
        {
            error = "The stored WhatsApp access token could not be read. Reconnect WhatsApp in Settings.";
            tokenRejected = true;
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            insert into public.whatsapp_messages (organization_id, connection_id, request_id, direction, wamid, wa_id, body, status, error)
            values (@org_id, @connection_id, @request_id, 'out', @wamid, @wa_id, @body, @status, @error)
            on conflict (connection_id, wamid) do nothing;
            update public.whatsapp_connections
            set last_error = case when @token_rejected then @error when @error is null then null else last_error end
            where id = @connection_id;
            """;
        cmd.Parameters.AddWithValue("org_id", connection.OrganizationId);
        cmd.Parameters.AddWithValue("connection_id", connection.Id);
        cmd.Parameters.AddTyped("request_id", NpgsqlDbType.Uuid, requestId);
        cmd.Parameters.AddTyped("wamid", NpgsqlDbType.Varchar, wamid);
        cmd.Parameters.AddWithValue("wa_id", waId);
        cmd.Parameters.AddWithValue("body", Clip(body, MaxRequestText)!);
        cmd.Parameters.AddWithValue("status", error is null ? "sent" : "failed");
        cmd.Parameters.AddTyped("error", NpgsqlDbType.Text, Clip(error, 1000));
        cmd.Parameters.AddWithValue("token_rejected", tokenRejected);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return error;
    }

    /// <summary>Applies a delivery status callback to a reply the farm sent; statuses only move forward.</summary>
    public async Task UpdateStatusAsync(WhatsAppConnection connection, string wamid, string status, string? error, CancellationToken cancellationToken)
    {
        if (status is not ("sent" or "delivered" or "read" or "failed"))
        {
            return;
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            update public.whatsapp_messages
            set status = @status, error = coalesce(@error, error)
            where connection_id = @connection_id and wamid = @wamid and direction = 'out'
              and (@status = 'failed'
                or array_position(array['sent', 'delivered', 'read'], status) < array_position(array['sent', 'delivered', 'read'], @status))
            """;
        cmd.Parameters.AddWithValue("connection_id", connection.Id);
        cmd.Parameters.AddWithValue("wamid", wamid);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddTyped("error", NpgsqlDbType.Text, Clip(error, 1000));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<Guid?> MatchCustomerAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        string waId,
        CancellationToken cancellationToken)
    {
        if (waId.Length < 10)
        {
            return null;
        }

        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select id from public.customers
            where organization_id = @org_id and is_active and phone is not null
              and length(regexp_replace(phone, '\D', '', 'g')) >= 10
              and right(regexp_replace(phone, '\D', '', 'g'), 10) = right(@wa_id, 10)
            order by updated_at desc
            limit 1
            """);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("wa_id", waId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private static async Task<ParsedOrder> ParseAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        WhatsAppConnection connection,
        string text,
        CancellationToken cancellationToken)
    {
        var catalog = new List<CatalogProduct>();
        var mappings = new Dictionary<string, Guid>(StringComparer.Ordinal);
        string? zone = null;
        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            select id, name, sku from public.products where organization_id = @org_id and is_active;
            select phrase, product_id from public.whatsapp_phrase_mappings where connection_id = @connection_id;
            select coalesce(nullif(f.timezone, ''), o.timezone)
            from public.organizations o
            left join public.facilities f on f.id = @facility_id and f.organization_id = o.id
            where o.id = @org_id;
            """))
        {
            cmd.Parameters.AddWithValue("org_id", connection.OrganizationId);
            cmd.Parameters.AddWithValue("connection_id", connection.Id);
            cmd.Parameters.AddWithValue("facility_id", connection.FacilityId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                catalog.Add(new CatalogProduct(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                mappings[reader.GetString(0)] = reader.GetGuid(1);
            }

            await reader.NextResultAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0))
            {
                zone = reader.GetString(0);
            }
        }

        var orderText = string.Join('\n', text.Split('\n').Where(line => !PlaceholderLine().IsMatch(line)));
        return WhatsAppOrderParser.Parse(orderText, catalog, mappings, FarmCalendar.Today(zone));
    }

    internal static string? Clip(string? value, int max)
    {
        var trimmed = EndpointHelpers.TrimOrNull(value);
        return trimmed is not null && trimmed.Length > max ? trimmed[..max] : trimmed;
    }

    private static bool IsMarketingStop(string? body)
    {
        var text = body?.Trim() ?? "";
        return text.Equals("STOP", StringComparison.OrdinalIgnoreCase)
            || text.Equals("UNSUBSCRIBE", StringComparison.OrdinalIgnoreCase)
            || text.Equals("CANCEL", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ApplyMarketingStopAsync(Guid organizationId, string waId, CancellationToken cancellationToken)
    {
        var phone = waId.StartsWith('+', StringComparison.Ordinal) ? waId : "+" + waId;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var suppress = new NpgsqlCommand("""
            insert into public.messaging_suppressions (organization_id, phone_e164, reason)
            values (@org, @phone, 'stop')
            on conflict (organization_id, phone_e164) do nothing
            """, conn);
        suppress.Parameters.AddWithValue("org", organizationId);
        suppress.Parameters.AddWithValue("phone", phone);
        try
        {
            await suppress.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException)
        {
            // Phone may not match E.164 check; still try opt-out by digits.
        }

        var scope = $"branded:{organizationId:D}";
        await using var optOut = new NpgsqlCommand("""
            update public.app_accounts a
            set marketing_opted_out_at = coalesce(a.marketing_opted_out_at, now())
            from public.shiso_customers c
            where a.user_id = c.user_id
              and a.app_id = @scope
              and (c.phone = @phone or c.phone = @wa or right(regexp_replace(coalesce(c.phone, ''), '\D', '', 'g'), 10)
                   = right(regexp_replace(@wa, '\D', '', 'g'), 10))
            """, conn);
        optOut.Parameters.AddWithValue("scope", scope);
        optOut.Parameters.AddWithValue("phone", phone);
        optOut.Parameters.AddWithValue("wa", waId);
        await optOut.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    [GeneratedRegex(@"^\s*\[[^\]]*\]\s*$")]
    private static partial Regex PlaceholderLine();
}
