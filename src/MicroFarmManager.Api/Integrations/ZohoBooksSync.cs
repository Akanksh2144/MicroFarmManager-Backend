using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Pushes a farm's delivered orders to its Zoho Books organization as invoices (marked
/// sent), creating the contacts and items they need first, then records each payment
/// against its invoice. In Indian GST organizations each line gets the CGST+SGST group
/// when the place of supply is the farm's own state and the IGST tax otherwise, plus its
/// HSN/SAC code. An invoice is only marked sent once Zoho's total equals the order's (with
/// a rounding adjustment when Zoho's per-tax rounding leaves a few paise between them), and
/// payments are capped at what the invoice still owes. What was created is kept in
/// zoho_books_sync_records, so a run only sends
/// what is new; a failed record is retried on later runs until <see cref="MaxAttempts"/>,
/// or straight away after "Retry" in Settings.
/// </summary>
public sealed class ZohoBooksSync(
    NpgsqlDataSource dataSource,
    SecretBox secrets,
    IZohoBooksClient client,
    ILogger<ZohoBooksSync> logger)
{
    public const int MaxAttempts = 5;

    /// <summary>Zoho allows about 100 calls a minute per organization; an order takes up to about eight.</summary>
    public const int BatchSize = 20;

    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private IZohoBooksClient Client => client;

    /// <summary>The Zoho tax ids for one tax rate: Tax for the farm's own state (or everywhere outside GST), Igst for other states.</summary>
    public sealed record TaxPair(string? Tax, string? Igst);

    public sealed record Connection(
        Guid Id,
        Guid OrganizationId,
        string AccountsServer,
        string ApiDomain,
        string ZohoOrganizationId,
        string? OrganizationName,
        string? CurrencyCode,
        bool GstEnabled,
        string? FarmStateCode,
        byte[] AccessToken,
        DateTimeOffset AccessTokenExpiresAt,
        byte[] RefreshToken,
        IReadOnlyDictionary<string, TaxPair> TaxMap,
        string? DefaultHsnCode,
        string? DeliveryFeeSacCode,
        DateOnly SyncFrom,
        bool AutoSync,
        bool NeedsReconnect,
        DateTimeOffset? LastSyncedAt,
        string? LastError);

    public sealed record Result(int Invoices, int Payments, int Failed, bool Skipped, string? Error);

    public static string AccessContext(Guid orgId) => $"zoho-books:{orgId}:access";

    public static string RefreshContext(Guid orgId) => $"zoho-books:{orgId}:refresh";

    public static string SerializeTaxMap(IReadOnlyDictionary<string, TaxPair> map) => JsonSerializer.Serialize(map, Json);

    /// <summary>The local id a farm's "Delivery fee" Zoho item is recorded under; never a product's id or the farm's.</summary>
    public static Guid DeliveryFeeItemKey(Guid organizationId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"zoho-books-item:delivery_fee:{organizationId:N}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>
    /// Reads an HSN/SAC code as farms type it ("0709", "0709.99", "0709 99 90"). Blank is
    /// valid and means none; anything that isn't 4 to 8 digits is not.
    /// </summary>
    public static bool TryHsn(string? input, out string? code)
    {
        code = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return true;
        }

        var digits = input.Trim().Replace(" ", "", StringComparison.Ordinal).Replace(".", "", StringComparison.Ordinal);
        if (digits.Length is < 4 or > 8 || !digits.All(char.IsAsciiDigit))
        {
            return false;
        }

        code = digits;
        return true;
    }

    /// <summary>Reads a SAC code for a service: an HSN/SAC code (see <see cref="TryHsn"/>) that starts with 99.</summary>
    public static bool TrySac(string? input, out string? code) =>
        TryHsn(input, out code) && (code is null || code.StartsWith("99", StringComparison.Ordinal));

    /// <summary>Whether a Zoho organization files GST: it has CGST/SGST/IGST taxes.</summary>
    public static bool IsGstOrganization(IEnumerable<ZohoTax> taxes) => taxes.Any(t => t.IsGst);

    /// <summary>
    /// Picks Zoho taxes for each rate by percentage: in GST organizations a tax group for
    /// the farm's own state and an IGST tax for other states, elsewhere any tax.
    /// </summary>
    public static Dictionary<string, TaxPair> SuggestTaxes(IEnumerable<string> rateKeys, IReadOnlyList<ZohoTax> taxes, bool gst)
    {
        var suggestions = new Dictionary<string, TaxPair>();
        foreach (var key in rateKeys)
        {
            var rate = decimal.Parse(key, CultureInfo.InvariantCulture);
            var matching = taxes.Where(t => t.Percentage == rate).ToList();
            TaxPair pair = gst
                ? new(matching.FirstOrDefault(t => t.IsGroup)?.Id, matching.FirstOrDefault(t => t.IsIgst && !t.IsGroup)?.Id)
                : new(matching.FirstOrDefault(t => !t.IsGroup)?.Id ?? matching.FirstOrDefault()?.Id, null);
            if (pair.Tax is not null || pair.Igst is not null)
            {
                suggestions[key] = pair;
            }
        }

        return suggestions;
    }

    /// <summary>
    /// The GST place of supply for goods: where delivery ends, so the order's delivery
    /// state, then the customer's delivery state; failing those, the state of the
    /// customer's GSTIN, then their billing state.
    /// </summary>
    public static string? PlaceOfSupply(string? orderDeliveryState, string? customerDeliveryState, string? gstin, string? billingState) =>
        IndianStates.Code(orderDeliveryState)
        ?? IndianStates.Code(customerDeliveryState)
        ?? IndianStates.FromGstin(gstin)
        ?? IndianStates.Code(billingState);

    /// <summary>Zoho Books' payment modes for MicroFarm Manager's payment methods.</summary>
    public static string PaymentMode(string? method) => method switch
    {
        "cash" => "cash",
        "check" => "check",
        "credit_card" => "creditcard",
        "bank_transfer_ach" => "banktransfer",
        "wire_transfer" => "bankremittance",
        _ => "others",
    };

    public static string Clean(string value, int maxLength)
    {
        var cleaned = string.Join(' ', value.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
        return cleaned.Length > maxLength ? cleaned[..maxLength].TrimEnd() : cleaned;
    }

    public async Task<Connection?> LoadAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select id, organization_id, accounts_server, api_domain, zoho_organization_id, zoho_organization_name, currency_code,
                   gst_enabled, farm_state_code, access_token_ciphertext, access_token_expires_at, refresh_token_ciphertext,
                   tax_map::text, default_hsn_code, sync_from, auto_sync, needs_reconnect, last_synced_at, last_error,
                   delivery_fee_sac_code
            from public.zoho_books_connections where organization_id = @org
            """;
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var map = JsonSerializer.Deserialize<Dictionary<string, TaxPair>>(reader.GetString(12), Json) ?? [];
        return new Connection(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
            Str(reader, 5), Str(reader, 6), reader.GetBoolean(7), Str(reader, 8),
            reader.GetFieldValue<byte[]>(9), reader.GetFieldValue<DateTimeOffset>(10), reader.GetFieldValue<byte[]>(11),
            map, Str(reader, 13), Str(reader, 19), reader.GetFieldValue<DateOnly>(14), reader.GetBoolean(15), reader.GetBoolean(16),
            reader.IsDBNull(17) ? null : reader.GetFieldValue<DateTimeOffset>(17), Str(reader, 18));
    }

    /// <summary>
    /// A session with a working access token, refreshing it when it is about to expire or
    /// when Zoho Books refused <paramref name="rejectedAccessToken"/>. Zoho allows only ten
    /// new access tokens per ten minutes, so the row is locked while refreshing and a second
    /// caller reuses the new token instead of asking again. Only a rejected or revoked
    /// refresh token marks the connection as needing to be connected again.
    /// </summary>
    public async Task<ZohoSession> SessionAsync(Connection connection, CancellationToken cancellationToken, string? rejectedAccessToken = null)
    {
        if (connection.NeedsReconnect)
        {
            throw new ZohoApiException("Zoho Books access has expired or was revoked. Connect Zoho Books again.", code: "invalid_code");
        }

        if (rejectedAccessToken is null && connection.AccessTokenExpiresAt > DateTimeOffset.UtcNow.Add(RefreshMargin))
        {
            return Session(connection, secrets.Open(connection.AccessToken, AccessContext(connection.OrganizationId)));
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        byte[] access, refresh;
        DateTimeOffset expiresAt;
        await using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = """
                select access_token_ciphertext, refresh_token_ciphertext, access_token_expires_at
                from public.zoho_books_connections where id = @id for update
                """;
            select.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new ZohoApiException("Zoho Books is no longer connected.");
            }

            (access, refresh, expiresAt) = (reader.GetFieldValue<byte[]>(0), reader.GetFieldValue<byte[]>(1), reader.GetFieldValue<DateTimeOffset>(2));
        }

        if (expiresAt > DateTimeOffset.UtcNow.Add(RefreshMargin)
            && secrets.Open(access, AccessContext(connection.OrganizationId)) is var stored && stored != rejectedAccessToken)
        {
            await tx.CommitAsync(cancellationToken);
            return Session(connection, stored);
        }

        ZohoTokens tokens;
        try
        {
            tokens = await client.RefreshAsync(connection.AccountsServer, secrets.Open(refresh, RefreshContext(connection.OrganizationId)), cancellationToken);
        }
        catch (ZohoApiException ex) when (ex.NeedsReconnect)
        {
            await using var flag = conn.CreateCommand();
            flag.Transaction = tx;
            flag.CommandText = "update public.zoho_books_connections set needs_reconnect = true, last_error = @error, updated_at = now() where id = @id";
            flag.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
            flag.Parameters.AddWithValue("error", NpgsqlDbType.Text, ex.Message);
            await flag.ExecuteNonQueryAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            throw;
        }

        await using (var update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = """
                update public.zoho_books_connections
                set access_token_ciphertext = @access, access_token_expires_at = @access_expires, updated_at = now()
                where id = @id
                """;
            update.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
            update.Parameters.AddWithValue("access", NpgsqlDbType.Bytea, secrets.Seal(tokens.AccessToken, AccessContext(connection.OrganizationId)));
            update.Parameters.AddWithValue("access_expires", NpgsqlDbType.TimestampTz, tokens.AccessTokenExpiresAt);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return Session(connection, tokens.AccessToken);
    }

    private static ZohoSession Session(Connection connection, string accessToken) =>
        new(connection.ApiDomain, accessToken, connection.ZohoOrganizationId);

    /// <summary>Runs one sync for the farm. Returns Skipped when another run holds the farm's lock.</summary>
    public async Task<Result> SyncAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var connection = await LoadAsync(organizationId, cancellationToken);
        if (connection is null)
        {
            return new Result(0, 0, 0, true, "Zoho Books is not connected.");
        }

        await using var lockConn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using (var take = lockConn.CreateCommand())
        {
            take.CommandText = $"select pg_try_advisory_lock({LockKey})";
            take.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
            if (!(bool)(await take.ExecuteScalarAsync(cancellationToken))!)
            {
                return new Result(0, 0, 0, true, null);
            }
        }

        try
        {
            return await RunAsync(connection, cancellationToken);
        }
        finally
        {
            await using var release = lockConn.CreateCommand();
            release.CommandText = $"select pg_advisory_unlock({LockKey})";
            release.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
            await release.ExecuteScalarAsync(CancellationToken.None);
        }
    }

    private const string LockKey = "hashtextextended('zoho-books:' || @id::text, 0)";

    /// <summary>
    /// Takes the connection's sync lock until <paramref name="tx"/> ends, for settings changes
    /// that delete or repoint what a run writes. False while a run holds it.
    /// </summary>
    public static async Task<bool> TryLockForChangeAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid connectionId, CancellationToken cancellationToken)
    {
        await using var take = conn.CreateCommand();
        take.Transaction = tx;
        take.CommandText = $"select pg_try_advisory_xact_lock({LockKey})";
        take.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connectionId);
        return (bool)(await take.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<Result> RunAsync(Connection connection, CancellationToken cancellationToken)
    {
        string? error = null;
        int invoices = 0, payments = 0, failed = 0;
        try
        {
            var orders = await OrdersToInvoiceAsync(connection, cancellationToken);
            var pending = orders.Count == 0 ? await PaymentsToRecordAsync(connection, cancellationToken) : null;
            if (orders.Count > 0 && connection.GstEnabled && connection.FarmStateCode is null)
            {
                throw new ZohoApiException("Choose your farm's GST state in Settings > Integrations > Zoho Books.");
            }

            if (orders.Count > 0 || pending is { Count: > 0 })
            {
                var run = new Run(this, connection, await SessionAsync(connection, cancellationToken));
                foreach (var order in orders)
                {
                    if (await run.InvoiceAsync(order, cancellationToken))
                    {
                        invoices++;
                    }
                    else
                    {
                        failed++;
                    }
                }

                foreach (var payment in pending ?? await PaymentsToRecordAsync(connection, cancellationToken))
                {
                    if (await run.PaymentAsync(payment, cancellationToken))
                    {
                        payments++;
                    }
                    else
                    {
                        failed++;
                    }
                }
            }

            if (failed > 0)
            {
                error = failed == 1
                    ? "1 record couldn't be sent to Zoho Books. See the details in Settings."
                    : $"{failed} records couldn't be sent to Zoho Books. See the details in Settings.";
            }
        }
        catch (ZohoApiException ex)
        {
            error = ex.Message;
            if (ex.NeedsReconnect)
            {
                await SetReconnectAsync(connection.Id, ex.Message, cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Zoho Books sync for farm {FarmId} failed.", connection.OrganizationId);
            error = ex is CryptographicException
                ? "The saved Zoho Books sign-in can't be read on the server any more. Connect Zoho Books again."
                : "The Zoho Books sync stopped because of a server error. It will be tried again on the next sync.";
        }

        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "update public.zoho_books_connections set last_synced_at = now(), last_error = @error, updated_at = now() where id = @id";
            cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
            cmd.Parameters.AddWithValue("error", NpgsqlDbType.Text, (object?)error ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (error is not null)
        {
            logger.LogInformation("Zoho Books sync for farm {FarmId}: {Error}", connection.OrganizationId, error);
        }

        return new Result(invoices, payments, failed, false, error);
    }

    private async Task SetReconnectAsync(Guid connectionId, string message, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "update public.zoho_books_connections set needs_reconnect = true, last_error = @error, updated_at = now() where id = @id";
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connectionId);
        cmd.Parameters.AddWithValue("error", NpgsqlDbType.Text, message);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record OrderRow(
        Guid Id, string Number, DateOnly Date, string Currency, Guid CustomerId, int? TermsDays,
        string? Gstin, bool HasCompany, string? DeliveryState, string? DeliveryCountry,
        string? CustomerDeliveryState, string? BillingState, string? CustomerCountry, decimal Total);

    private sealed record LineRow(
        Guid? ProductId, string Name, decimal Quantity, decimal UnitPrice, decimal DiscountPercent, decimal TaxRate, decimal Subtotal,
        bool IsDeliveryFee, string? Hsn, string? ProductName, string? ProductDescription, decimal? ProductPrice);

    private sealed record PaymentRow(
        Guid LocalId, string EntityType, string Reference, decimal Amount, DateOnly Date, string? Note, string InvoiceId, Guid CustomerId, string? Method);

    private async Task<List<OrderRow>> OrdersToInvoiceAsync(Connection connection, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select o.id, upper(o.order_number), coalesce(o.actual_delivery_date, o.target_delivery_date), o.currency, o.customer_id,
                   c.payment_terms_days, coalesce(nullif(btrim(o.billing_tax_identifier), ''), nullif(btrim(c.tax_identifier), '')),
                   nullif(btrim(c.company_name), '') is not null,
                   o.delivery_state_province, o.delivery_country,
                   c.delivery_state_province,
                   case when c.billing_address_same_as_delivery then c.delivery_state_province else c.billing_state_province end,
                   coalesce(c.delivery_country, c.billing_country), o.total_amount
            from public.sales_orders o
            join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            left join public.zoho_books_sync_records r
                   on r.connection_id = @conn and r.entity_type = 'invoice' and r.local_id = o.id
            where o.organization_id = @org
              and o.status = 'delivered'
              and coalesce(o.actual_delivery_date, o.target_delivery_date) >= @from
              and (o.internal_notes is null or o.internal_notes not like 'spreadsheet:%')
              and (r.id is null or (r.status = 'failed' and r.attempts < @max))
            order by coalesce(o.actual_delivery_date, o.target_delivery_date), o.created_at, o.id
            limit @take
            """;
        cmd.Parameters.AddWithValue("conn", NpgsqlDbType.Uuid, connection.Id);
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, connection.OrganizationId);
        cmd.Parameters.AddWithValue("from", NpgsqlDbType.Date, connection.SyncFrom);
        cmd.Parameters.AddWithValue("max", NpgsqlDbType.Integer, MaxAttempts);
        cmd.Parameters.AddWithValue("take", NpgsqlDbType.Integer, BatchSize);
        var rows = new List<OrderRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new OrderRow(
                reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateOnly>(2), reader.GetString(3).Trim(), reader.GetGuid(4),
                reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture),
                Str(reader, 6), reader.GetBoolean(7), Str(reader, 8), Str(reader, 9), Str(reader, 10), Str(reader, 11), Str(reader, 12),
                reader.GetDecimal(13)));
        }

        return rows;
    }

    private async Task<List<PaymentRow>> PaymentsToRecordAsync(Connection connection, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select p.id, 'payment', p.payment_number, p.amount, p.payment_date,
                   concat_ws(' ', 'MicroFarm Manager payment for order ' || upper(o.order_number),
                             case when p.gateway_provider is not null then 'via ' || p.gateway_provider end),
                   inv.remote_id, o.customer_id, p.payment_method::text
            from public.payments p
            join public.sales_orders o on o.organization_id = p.organization_id and o.order_number = p.reference_number
            join public.zoho_books_sync_records inv
                 on inv.connection_id = @conn and inv.entity_type = 'invoice' and inv.local_id = o.id and inv.status = 'synced'
            left join public.zoho_books_sync_records r
                 on r.connection_id = @conn and r.entity_type = 'payment' and r.local_id = p.id
            where p.organization_id = @org
              and p.status = 'succeeded'
              and p.amount > 0
              and (p.gateway_live is true or p.gateway_provider is null)
              and (r.id is null or (r.status = 'failed' and r.attempts < @max))
            union all
            select o.id, 'order_payment', upper(o.order_number), o.total_amount, coalesce(o.actual_delivery_date, o.target_delivery_date),
                   'Order ' || upper(o.order_number) || ' marked paid in MicroFarm Manager',
                   inv.remote_id, o.customer_id, null
            from public.sales_orders o
            join public.organizations org on org.id = o.organization_id
            join public.zoho_books_sync_records inv
                 on inv.connection_id = @conn and inv.entity_type = 'invoice' and inv.local_id = o.id and inv.status = 'synced'
            left join public.zoho_books_sync_records r
                 on r.connection_id = @conn and r.entity_type = 'order_payment' and r.local_id = o.id
            where o.organization_id = @org
              and org.payments_sandbox = false
              and o.payment_status = 'paid'
              and o.total_amount > 0
              -- Part of it went back, so the total isn't what came in.
              and o.refunded_amount = 0
              and not exists (
                  select 1 from public.payments p
                  where p.organization_id = o.organization_id and p.reference_number = o.order_number and p.status = 'succeeded'
                    and (p.gateway_live is true or p.gateway_provider is null))
              and not exists (
                  select 1 from public.payments p
                  where p.organization_id = o.organization_id and p.reference_number = o.order_number
                    and p.status = 'succeeded' and p.gateway_live is false)
              and (r.id is null or (r.status = 'failed' and r.attempts < @max))
            limit @take
            """;
        cmd.Parameters.AddWithValue("conn", NpgsqlDbType.Uuid, connection.Id);
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, connection.OrganizationId);
        cmd.Parameters.AddWithValue("max", NpgsqlDbType.Integer, MaxAttempts);
        cmd.Parameters.AddWithValue("take", NpgsqlDbType.Integer, BatchSize * 2);
        var rows = new List<PaymentRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new PaymentRow(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetDecimal(3), reader.GetFieldValue<DateOnly>(4),
                Str(reader, 5), reader.GetString(6), reader.GetGuid(7), Str(reader, 8)));
        }

        return rows;
    }

    private async Task<List<LineRow>> LinesAsync(Guid organizationId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select l.product_id, l.product_name, l.quantity_ordered,
                   -- Zoho adds the GST itself, so it gets the price without it. Rounded up, because
                   -- the discount that brings the line to its exact amount can't be negative.
                   case when l.price_includes_tax then ceil(one.price * 10000 / (100 + l.tax_rate_percent)) / 100 else one.price end,
                   coalesce(l.discount_percent, 0),
                   coalesce(l.tax_rate_percent, 0), l.line_subtotal, l.line_kind = 'delivery_fee',
                   p.hsn_sac_code, p.name, p.description,
                   case when p.price_includes_tax then round(p.unit_price * 100 / (100 + p.tax_rate_percent), 2) else p.unit_price end,
                   l.unit
            from public.sales_order_lines l
            -- What was weighed goes as kilograms or litres, at the price of one of those.
            cross join lateral (select case when l.unit is null then l.unit_price else l.unit_price * 1000 end as price) one
            left join public.products p on p.id = l.product_id and p.organization_id = l.organization_id
            where l.sales_order_id = @order and l.organization_id = @org
            order by l.line_number
            """;
        cmd.Parameters.AddWithValue("order", NpgsqlDbType.Uuid, orderId);
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, organizationId);
        var rows = new List<LineRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new LineRow(
                reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(12) ? reader.GetInt32(2) : reader.GetInt32(2) / 1000m,
                reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5), reader.GetDecimal(6), reader.GetBoolean(7),
                Str(reader, 8), Str(reader, 9), Str(reader, 10), reader.IsDBNull(11) ? null : reader.GetDecimal(11)));
        }

        return rows;
    }

    private async Task<string?> RemoteIdAsync(Guid connectionId, string entityType, Guid localId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select remote_id from public.zoho_books_sync_records
            where connection_id = @conn and entity_type = @type and local_id = @local and status = 'synced'
            """;
        cmd.Parameters.AddWithValue("conn", NpgsqlDbType.Uuid, connectionId);
        cmd.Parameters.AddWithValue("type", NpgsqlDbType.Text, entityType);
        cmd.Parameters.AddWithValue("local", NpgsqlDbType.Uuid, localId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string;
    }

    private async Task RecordAsync(Connection connection, string entityType, Guid localId, string? remoteId, string? error, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            insert into public.zoho_books_sync_records
                (organization_id, connection_id, entity_type, local_id, remote_id, status, attempts, last_error, synced_at)
            values (@org, @conn, @type, @local, @remote, @status, case when @remote::text is null then 1 else 0 end, @error,
                    case when @remote::text is null then null else now() end)
            on conflict (connection_id, entity_type, local_id) do update
            set remote_id = excluded.remote_id,
                status = excluded.status,
                attempts = case when excluded.remote_id is null then zoho_books_sync_records.attempts + 1 else zoho_books_sync_records.attempts end,
                last_error = excluded.last_error,
                synced_at = coalesce(excluded.synced_at, zoho_books_sync_records.synced_at),
                updated_at = now()
            """;
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, connection.OrganizationId);
        cmd.Parameters.AddWithValue("conn", NpgsqlDbType.Uuid, connection.Id);
        cmd.Parameters.AddWithValue("type", NpgsqlDbType.Text, entityType);
        cmd.Parameters.AddWithValue("local", NpgsqlDbType.Uuid, localId);
        cmd.Parameters.AddWithValue("remote", NpgsqlDbType.Varchar, (object?)remoteId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("status", NpgsqlDbType.Text, remoteId is null ? "failed" : "synced");
        cmd.Parameters.AddWithValue("error", NpgsqlDbType.Text, error is null ? DBNull.Value : error.Length > 1000 ? error[..1000] : error);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The flat discount that brings a line of <paramref name="quantity"/> at
    /// <paramref name="unitPrice"/> to the farm's rounded <paramref name="lineSubtotal"/>, or
    /// null when there is none. A percentage would leave Zoho to round the discount its own way.
    /// </summary>
    public static decimal? LineDiscount(decimal unitPrice, decimal quantity, decimal lineSubtotal) =>
        unitPrice * quantity - lineSubtotal is var discount && discount != 0 ? discount : null;

    /// <summary>
    /// The adjustment that brings Zoho's invoice total to the order's: 0 when they agree, null
    /// when they are further apart than rounding explains. The farm rounds each line's total
    /// once, while Zoho rounds each line's CGST and SGST separately, so up to two paise a line.
    /// </summary>
    public static decimal? RoundingAdjustment(decimal orderTotal, decimal zohoTotal, int lines) =>
        orderTotal - zohoTotal is var difference && Math.Abs(difference) <= 0.02m * lines ? difference : null;

    /// <summary>One sync run's calls, with its session and the contacts and items it already resolved.</summary>
    private sealed class Run(ZohoBooksSync sync, Connection connection, ZohoSession session)
    {
        private readonly Dictionary<(string, Guid), string> _resolved = [];
        private ZohoSession _session = session;

        /// <summary>
        /// Calls Zoho Books, and when it refuses the access token gets a new one and tries once
        /// more. Refused again means the Zoho user's role lacks the permission rather than the
        /// connection being gone, so the run stops without asking the farm to connect again.
        /// </summary>
        private async Task<T> CallAsync<T>(Func<ZohoSession, Task<T>> call, CancellationToken cancellationToken)
        {
            try
            {
                return await call(_session);
            }
            catch (ZohoApiException ex) when (ex.IsUnauthorized)
            {
                _session = await sync.SessionAsync(connection, cancellationToken, rejectedAccessToken: _session.AccessToken);
            }

            try
            {
                return await call(_session);
            }
            catch (ZohoApiException ex) when (ex.IsUnauthorized)
            {
                throw new ZohoApiException(
                    Clip($"Zoho Books refused access even with a new token ({ex.Message.TrimEnd('.')}). "
                         + "Check that the Zoho user who connected has an admin role in the organization, then sync again."),
                    ex.Status,
                    ex.Code);
            }
        }

        public async Task<bool> InvoiceAsync(OrderRow order, CancellationToken cancellationToken)
        {
            try
            {
                if (connection.CurrencyCode is { Length: 3 } currency && !string.Equals(currency, order.Currency, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ZohoApiException($"Order {order.Number} is in {order.Currency}, but the Zoho Books organization uses {currency}.");
                }

                string? placeOfSupply = null;
                var intra = true;
                var gstin = IndianStates.NormalizeGstin(order.Gstin);
                if (connection.GstEnabled)
                {
                    var country = order.DeliveryCountry ?? order.CustomerCountry;
                    if (country is not null && !string.Equals(country, "IN", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ZohoApiException($"Order {order.Number} was delivered outside India. Create its export invoice in Zoho Books directly.");
                    }

                    placeOfSupply = PlaceOfSupply(order.DeliveryState, order.CustomerDeliveryState, gstin, order.BillingState)
                        ?? throw new ZohoApiException(
                            $"Order {order.Number} has no Indian state in its delivery address, so its GST place of supply is unknown. Add the customer's state and retry.");
                    intra = placeOfSupply == connection.FarmStateCode;
                }

                var lines = new List<Dictionary<string, object>>();
                foreach (var line in await sync.LinesAsync(connection.OrganizationId, order.Id, cancellationToken))
                {
                    if (line.Quantity <= 0)
                    {
                        continue;
                    }

                    var hsn = line.IsDeliveryFee
                        ? connection.DeliveryFeeSacCode ?? line.Hsn ?? connection.DefaultHsnCode
                        : line.Hsn ?? connection.DefaultHsnCode;
                    if (connection.GstEnabled && hsn is null)
                    {
                        throw new ZohoApiException(
                            $"{line.Name} on order {order.Number} has no HSN/SAC code. Add one to the product, or set a default in Settings > Integrations > Zoho Books.");
                    }

                    var taxId = TaxFor(line.TaxRate, intra, order.Number);
                    var itemId = await ItemAsync(line, hsn, cancellationToken);
                    var item = new Dictionary<string, object>
                    {
                        ["item_id"] = itemId,
                        ["description"] = line.DiscountPercent == 0 ? line.Name : $"{line.Name} ({QuickBooksSync.RateKey(OrderAmounts.Money(line.DiscountPercent))}% off)",
                        ["rate"] = line.UnitPrice,
                        ["quantity"] = line.Quantity,
                    };
                    Put(item, "discount", LineDiscount(line.UnitPrice, line.Quantity, line.Subtotal));
                    Put(item, "tax_id", taxId);
                    if (connection.GstEnabled)
                    {
                        item["hsn_or_sac"] = hsn!;
                        item["product_type"] = line.IsDeliveryFee ? "service" : "goods";
                    }

                    lines.Add(item);
                }

                if (lines.Count == 0)
                {
                    throw new ZohoApiException($"Order {order.Number} has no lines to invoice.");
                }

                var customerId = await CustomerAsync(order.CustomerId, cancellationToken);
                var number = order.Number.Length > 100 ? order.Number[..100] : order.Number;
                var existing = await CallAsync(s => sync.Client.FindAsync(s, "invoices", "invoice_number", number, cancellationToken), cancellationToken);
                var draft = existing is null || string.Equals(existing.Status, "draft", StringComparison.OrdinalIgnoreCase);
                var body = new Dictionary<string, object>
                {
                    ["customer_id"] = customerId,
                    ["invoice_number"] = number,
                    ["reference_number"] = number,
                    ["date"] = order.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["is_inclusive_tax"] = false,
                    ["discount_type"] = "item_level",
                    ["is_discount_before_tax"] = true,
                    ["adjustment"] = 0m,
                    ["notes"] = $"MicroFarm Manager order {order.Number}",
                    ["line_items"] = lines,
                };
                if (order.TermsDays is > 0 and var days)
                {
                    body["due_date"] = order.Date.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }

                if (connection.GstEnabled)
                {
                    body["place_of_supply"] = placeOfSupply!;
                    body["gst_treatment"] = GstTreatment(gstin, order.HasCompany);
                    Put(body, "gst_no", gstin);
                }

                ZohoInvoice invoice;
                if (draft)
                {
                    invoice = await CallAsync(s => sync.Client.SaveInvoiceAsync(s, existing?.Id, body, cancellationToken), cancellationToken);
                    if (RoundingAdjustment(order.Total, invoice.Total, lines.Count) is { } adjustment and not 0)
                    {
                        body["adjustment"] = adjustment;
                        body["adjustment_description"] = "Rounding to match the MicroFarm Manager order total";
                        var saved = invoice;
                        invoice = await CallAsync(s => sync.Client.SaveInvoiceAsync(s, saved.Id, body, cancellationToken), cancellationToken);
                    }
                }
                else
                {
                    invoice = await CallAsync(s => sync.Client.GetInvoiceAsync(s, existing!.Id, cancellationToken), cancellationToken);
                }

                if (invoice.Total != order.Total)
                {
                    var zohoTotal = invoice.Total.ToString("0.00", CultureInfo.InvariantCulture);
                    var orderTotal = order.Total.ToString("0.00", CultureInfo.InvariantCulture);
                    throw new ZohoApiException(draft
                        ? $"Zoho Books totals invoice {number} at {zohoTotal} {order.Currency}, but the order comes to {orderTotal}. "
                          + "Check the Zoho Books tax chosen for each rate in Settings > Integrations > Zoho Books, then retry. The invoice was left as a draft."
                        : $"Invoice {number} is already in Zoho Books with a total of {zohoTotal} {order.Currency}, but the order comes to {orderTotal}. "
                          + "Correct or delete it in Zoho Books, then retry.");
                }

                // Zoho takes no payments against drafts. Marking it sent only once its total
                // matches means a later run finds the draft by its number and finishes it.
                if (draft)
                {
                    await CallAsync(async s => { await sync.Client.MarkInvoiceSentAsync(s, invoice.Id, cancellationToken); return true; }, cancellationToken);
                }

                await sync.RecordAsync(connection, "invoice", order.Id, invoice.Id, null, cancellationToken);
                return true;
            }
            catch (ZohoApiException ex) when (!ex.StopsRun)
            {
                await sync.RecordAsync(connection, "invoice", order.Id, null, ex.Message, cancellationToken);
                return false;
            }
        }

        public async Task<bool> PaymentAsync(PaymentRow payment, CancellationToken cancellationToken)
        {
            try
            {
                var customerId = await CustomerAsync(payment.CustomerId, cancellationToken);
                var reference = payment.Reference.Length > 100 ? payment.Reference[..100] : payment.Reference;

                // A run that timed out after Zoho saved the payment finds it here instead of recording it twice.
                var id = await CallAsync(s => sync.Client.FindPaymentAsync(s, customerId, reference, cancellationToken), cancellationToken);
                if (id is null)
                {
                    var invoice = await CallAsync(s => sync.Client.GetInvoiceAsync(s, payment.InvoiceId, cancellationToken), cancellationToken);
                    var amount = Math.Min(decimal.Round(payment.Amount, 2), invoice.Balance);
                    if (amount <= 0)
                    {
                        throw new ZohoApiException($"The invoice for {reference} has nothing left to pay in Zoho Books, so this payment wasn't recorded again.");
                    }

                    var body = new Dictionary<string, object>
                    {
                        ["customer_id"] = customerId,
                        ["payment_mode"] = PaymentMode(payment.Method),
                        ["amount"] = amount,
                        ["date"] = payment.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["reference_number"] = reference,
                        ["invoices"] = new[] { new Dictionary<string, object> { ["invoice_id"] = payment.InvoiceId, ["amount_applied"] = amount } },
                    };
                    Put(body, "description", payment.Note);
                    id = await CallAsync(s => sync.Client.CreateAsync(s, "customerpayments", body, cancellationToken), cancellationToken);
                }

                await sync.RecordAsync(connection, payment.EntityType, payment.LocalId, id, null, cancellationToken);
                return true;
            }
            catch (ZohoApiException ex) when (!ex.StopsRun)
            {
                await sync.RecordAsync(connection, payment.EntityType, payment.LocalId, null, ex.Message, cancellationToken);
                return false;
            }
        }

        private string? TaxFor(decimal rate, bool intra, string orderNumber)
        {
            var key = QuickBooksSync.RateKey(rate);
            connection.TaxMap.TryGetValue(key, out var pair);
            if (connection.GstEnabled)
            {
                return (intra ? pair?.Tax : pair?.Igst)
                    ?? throw new ZohoApiException(intra
                        ? $"Order {orderNumber} uses a {key}% tax rate with no Zoho Books GST (CGST+SGST) tax group for sales in your state. Choose one in Settings > Integrations > Zoho Books."
                        : $"Order {orderNumber} uses a {key}% tax rate with no Zoho Books IGST tax for sales to other states. Choose one in Settings > Integrations > Zoho Books.");
            }

            return pair?.Tax ?? (rate == 0
                ? null
                : throw new ZohoApiException(
                    $"Order {orderNumber} uses a {key}% tax rate with no Zoho Books tax. Choose one in Settings > Integrations > Zoho Books."));
        }

        private async Task<string> CustomerAsync(Guid customerId, CancellationToken cancellationToken)
        {
            if (_resolved.TryGetValue(("customer", customerId), out var known)
                || (known = await sync.RemoteIdAsync(connection.Id, "customer", customerId, cancellationToken)) is not null)
            {
                return _resolved[("customer", customerId)] = known;
            }

            try
            {
                var contact = await sync.ContactBodyAsync(connection, customerId, cancellationToken);
                var name = (string)contact["contact_name"];
                var id = (await CallAsync(s => sync.Client.FindAsync(s, "contacts", "contact_name", name, cancellationToken), cancellationToken))?.Id;
                if (id is null)
                {
                    try
                    {
                        id = await CallAsync(s => sync.Client.CreateAsync(s, "contacts", contact, cancellationToken), cancellationToken);
                    }
                    catch (ZohoApiException ex) when (ex.IsDuplicate)
                    {
                        contact["contact_name"] = Clean($"{name} (customer)", 200);
                        id = await CallAsync(s => sync.Client.CreateAsync(s, "contacts", contact, cancellationToken), cancellationToken);
                    }
                }

                await sync.RecordAsync(connection, "customer", customerId, id, null, cancellationToken);
                return _resolved[("customer", customerId)] = id;
            }
            catch (ZohoApiException ex) when (!ex.StopsRun)
            {
                await sync.RecordAsync(connection, "customer", customerId, null, ex.Message, cancellationToken);
                throw new ZohoApiException($"The customer couldn't be created in Zoho Books: {ex.Message}");
            }
        }

        private async Task<string> ItemAsync(LineRow line, string? hsn, CancellationToken cancellationToken)
        {
            var key = line.IsDeliveryFee ? DeliveryFeeItemKey(connection.OrganizationId) : line.ProductId ?? connection.OrganizationId;
            if (_resolved.TryGetValue(("item", key), out var known)
                || (known = await sync.RemoteIdAsync(connection.Id, "item", key, cancellationToken)) is not null)
            {
                return _resolved[("item", key)] = known;
            }

            try
            {
                var item = ItemBody(line, hsn);
                var name = (string)item["name"];
                var id = (await CallAsync(s => sync.Client.FindAsync(s, "items", "name", name, cancellationToken), cancellationToken))?.Id;
                if (id is null)
                {
                    try
                    {
                        id = await CallAsync(s => sync.Client.CreateAsync(s, "items", item, cancellationToken), cancellationToken);
                    }
                    catch (ZohoApiException ex) when (ex.IsDuplicate)
                    {
                        item["name"] = Clean($"{name} (MFM)", 100);
                        id = await CallAsync(s => sync.Client.CreateAsync(s, "items", item, cancellationToken), cancellationToken);
                    }
                }

                await sync.RecordAsync(connection, "item", key, id, null, cancellationToken);
                return _resolved[("item", key)] = id;
            }
            catch (ZohoApiException ex) when (!ex.StopsRun)
            {
                await sync.RecordAsync(connection, "item", key, null, ex.Message, cancellationToken);
                throw new ZohoApiException($"The item for {line.Name} couldn't be created in Zoho Books: {ex.Message}");
            }
        }

        private Dictionary<string, object> ItemBody(LineRow line, string? hsn)
        {
            var (name, description, price) = line.IsDeliveryFee
                ? ("Delivery fee", (string?)null, line.UnitPrice)
                : line.ProductId is null
                    ? ("MicroFarm Manager sale", null, line.UnitPrice)
                    : (line.ProductName ?? line.Name, line.ProductDescription, line.ProductPrice ?? line.UnitPrice);
            var body = new Dictionary<string, object>
            {
                ["name"] = Clean(name, 100),
                ["rate"] = price,
                ["item_type"] = "sales",
                ["product_type"] = line.IsDeliveryFee ? "service" : "goods",
            };
            Put(body, "description", description is null ? null : description.Length > 2000 ? description[..2000] : description);
            connection.TaxMap.TryGetValue(QuickBooksSync.RateKey(line.TaxRate), out var pair);
            if (connection.GstEnabled)
            {
                Put(body, "hsn_or_sac", hsn);
                var preferences = new List<object>();
                if (pair?.Tax is { } intraTax)
                {
                    preferences.Add(new Dictionary<string, object> { ["tax_id"] = intraTax, ["tax_specification"] = "intra" });
                }

                if (pair?.Igst is { } interTax)
                {
                    preferences.Add(new Dictionary<string, object> { ["tax_id"] = interTax, ["tax_specification"] = "inter" });
                }

                if (preferences.Count > 0)
                {
                    body["item_tax_preferences"] = preferences;
                }
            }
            else
            {
                Put(body, "tax_id", pair?.Tax);
            }

            return body;
        }
    }

    /// <summary>Registered businesses are business_gst with their GSTIN; others are unregistered businesses or consumers.</summary>
    private static string GstTreatment(string? gstin, bool hasCompany) =>
        gstin is not null ? "business_gst" : hasCompany ? "business_none" : "consumer";

    private async Task<Dictionary<string, object>> ContactBodyAsync(Connection connection, Guid customerId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select name, company_name, coalesce(nullif(btrim(billing_email), ''), email), phone, tax_identifier, payment_terms_days,
                   case when billing_address_same_as_delivery then delivery_address_line1 else billing_address_line1 end,
                   case when billing_address_same_as_delivery then delivery_address_line2 else billing_address_line2 end,
                   case when billing_address_same_as_delivery then delivery_city else billing_city end,
                   case when billing_address_same_as_delivery then delivery_state_province else billing_state_province end,
                   case when billing_address_same_as_delivery then delivery_postal_code else billing_postal_code end,
                   case when billing_address_same_as_delivery then delivery_country else billing_country end,
                   delivery_address_line1, delivery_address_line2, delivery_city, delivery_state_province, delivery_postal_code, delivery_country
            from public.customers where id = @id and organization_id = @org
            """;
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, customerId);
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, connection.OrganizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new ZohoApiException("The order's customer no longer exists.");
        }

        var name = Clean(reader.GetString(0), 200);
        var company = Str(reader, 1);
        var email = Str(reader, 2);
        var phone = Str(reader, 3);
        var body = new Dictionary<string, object> { ["contact_name"] = name, ["contact_type"] = "customer" };
        Put(body, "company_name", company is null ? null : Clean(company, 200));
        Put(body, "billing_address", Address(reader, 6));
        Put(body, "shipping_address", Address(reader, 12));
        if (!reader.IsDBNull(5) && Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture) is > 0 and var days)
        {
            body["payment_terms"] = days;
            body["payment_terms_label"] = $"Net {days}";
        }

        if (email is not null || phone is not null)
        {
            var person = new Dictionary<string, object> { ["first_name"] = Clean(name, 100), ["is_primary_contact"] = true };
            Put(person, "email", email);
            Put(person, "phone", phone);
            body["contact_persons"] = new[] { person };
        }

        if (connection.GstEnabled)
        {
            var gstin = IndianStates.NormalizeGstin(Str(reader, 4));
            body["gst_treatment"] = GstTreatment(gstin, company is not null);
            Put(body, "gst_no", gstin);
            Put(body, "place_of_contact", IndianStates.FromGstin(gstin) ?? IndianStates.Code(Str(reader, 15)) ?? IndianStates.Code(Str(reader, 9)));
        }

        body["notes"] = "Created by MicroFarm Manager";
        return body;
    }

    private static Dictionary<string, object>? Address(NpgsqlDataReader reader, int start)
    {
        var body = new Dictionary<string, object>();
        Put(body, "address", Str(reader, start));
        Put(body, "street2", Str(reader, start + 1));
        Put(body, "city", Str(reader, start + 2));
        Put(body, "state", Str(reader, start + 3));
        Put(body, "zip", Str(reader, start + 4));
        Put(body, "country", CountryName(Str(reader, start + 5)));
        return body.Count == 0 ? null : body;
    }

    /// <summary>The API runs with invariant globalization, which has no country names; Zoho's GST checks want "India".</summary>
    private static string? CountryName(string? code) =>
        string.Equals(code, "IN", StringComparison.OrdinalIgnoreCase) ? "India" : code;

    private static void Put(Dictionary<string, object> body, string key, object? value)
    {
        if (value is not null && value is not string { Length: 0 })
        {
            body[key] = value is string text ? text.Trim() : value;
        }
    }

    private static string? Str(NpgsqlDataReader reader, int i) =>
        reader.IsDBNull(i) ? null : reader.GetString(i).Trim() is { Length: > 0 } text ? text : null;

    private static string Clip(string message) => message.Length > 500 ? message[..500] : message;
}
