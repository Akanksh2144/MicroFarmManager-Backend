using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Pushes a farm's delivered orders to its QuickBooks Online company as invoices,
/// creating the customers and items they need first, then records each payment
/// against its invoice. What was created is kept in quickbooks_sync_records, so a
/// run only sends what is new; a failed record is retried on later runs until
/// <see cref="MaxAttempts"/>, or straight away after "Retry" in Settings.
/// </summary>
public sealed class QuickBooksSync(
    NpgsqlDataSource dataSource,
    SecretBox secrets,
    IQuickBooksClient client,
    ILogger<QuickBooksSync> logger)
{
    public const int MaxAttempts = 5;
    public const int BatchSize = 50;
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private IQuickBooksClient Client => client;

    public sealed record Connection(
        Guid Id,
        Guid OrganizationId,
        string Environment,
        string RealmId,
        string? CompanyName,
        string? Country,
        string? HomeCurrency,
        byte[] AccessToken,
        DateTimeOffset AccessTokenExpiresAt,
        byte[] RefreshToken,
        string? IncomeAccountId,
        string? IncomeAccountName,
        IReadOnlyDictionary<string, string> TaxCodes,
        DateOnly SyncFrom,
        bool AutoSync,
        bool NeedsReconnect,
        DateTimeOffset? LastSyncedAt,
        string? LastError)
    {
        public bool IsUs => string.Equals(Country, "US", StringComparison.OrdinalIgnoreCase);
    }

    public sealed record Result(int Invoices, int Payments, int Failed, bool Skipped, string? Error);

    public static string AccessContext(Guid orgId) => $"quickbooks:{orgId}:access";

    public static string RefreshContext(Guid orgId) => $"quickbooks:{orgId}:refresh";

    /// <summary>How a tax rate is keyed in tax_code_map: "5", "12.5", "0".</summary>
    public static string RateKey(decimal rate) => decimal.Round(rate, 3).ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Escapes a value for a QuickBooks query string literal.</summary>
    public static string QueryLiteral(string value) =>
        value.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("'", @"\'", StringComparison.Ordinal);

    /// <summary>QuickBooks names can't contain colons (they separate sub-customers and sub-items) or line breaks.</summary>
    public static string SafeName(string value, int maxLength)
    {
        var cleaned = string.Join(' ', value.Replace(':', '-').Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
        return cleaned.Length > maxLength ? cleaned[..maxLength].TrimEnd() : cleaned;
    }

    public async Task<Connection?> LoadAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select id, organization_id, environment, realm_id, company_name, country, home_currency,
                   access_token_ciphertext, access_token_expires_at, refresh_token_ciphertext,
                   income_account_id, income_account_name, tax_code_map::text, sync_from, auto_sync, needs_reconnect,
                   last_synced_at, last_error
            from public.quickbooks_connections where organization_id = @org
            """;
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var map = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(12)) ?? [];
        return new Connection(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetFieldValue<byte[]>(7), reader.GetFieldValue<DateTimeOffset>(8), reader.GetFieldValue<byte[]>(9),
            reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetString(11),
            map, reader.GetFieldValue<DateOnly>(13), reader.GetBoolean(14), reader.GetBoolean(15),
            reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16), reader.IsDBNull(17) ? null : reader.GetString(17));
    }

    /// <summary>
    /// A session with a working access token, refreshing it when it is about to expire.
    /// Intuit rotates the refresh token on every refresh, so the row is locked while it
    /// happens and a second caller reuses the new tokens instead of refreshing again.
    /// </summary>
    public async Task<QuickBooksSession> SessionAsync(Connection connection, CancellationToken cancellationToken)
    {
        if (connection.NeedsReconnect)
        {
            throw new QuickBooksApiException("QuickBooks access has expired or was revoked. Connect QuickBooks again.", code: "invalid_grant");
        }

        if (connection.AccessTokenExpiresAt > DateTimeOffset.UtcNow.Add(RefreshMargin))
        {
            return new QuickBooksSession(connection.Environment, connection.RealmId, secrets.Open(connection.AccessToken, AccessContext(connection.OrganizationId)));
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
                from public.quickbooks_connections where id = @id for update
                """;
            select.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new QuickBooksApiException("QuickBooks is no longer connected.");
            }

            (access, refresh, expiresAt) = (reader.GetFieldValue<byte[]>(0), reader.GetFieldValue<byte[]>(1), reader.GetFieldValue<DateTimeOffset>(2));
        }

        if (expiresAt > DateTimeOffset.UtcNow.Add(RefreshMargin))
        {
            await tx.CommitAsync(cancellationToken);
            return new QuickBooksSession(connection.Environment, connection.RealmId, secrets.Open(access, AccessContext(connection.OrganizationId)));
        }

        QuickBooksTokens tokens;
        try
        {
            tokens = await client.RefreshAsync(secrets.Open(refresh, RefreshContext(connection.OrganizationId)), cancellationToken);
        }
        catch (QuickBooksApiException ex) when (ex.IsAuthError)
        {
            await using var flag = conn.CreateCommand();
            flag.Transaction = tx;
            flag.CommandText = "update public.quickbooks_connections set needs_reconnect = true, last_error = @error, updated_at = now() where id = @id";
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
                update public.quickbooks_connections
                set access_token_ciphertext = @access, access_token_expires_at = @access_expires,
                    refresh_token_ciphertext = @refresh, refresh_token_expires_at = coalesce(@refresh_expires, refresh_token_expires_at),
                    updated_at = now()
                where id = @id
                """;
            update.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
            update.Parameters.AddWithValue("access", NpgsqlDbType.Bytea, secrets.Seal(tokens.AccessToken, AccessContext(connection.OrganizationId)));
            update.Parameters.AddWithValue("access_expires", NpgsqlDbType.TimestampTz, tokens.AccessTokenExpiresAt);
            update.Parameters.AddWithValue("refresh", NpgsqlDbType.Bytea, secrets.Seal(tokens.RefreshToken, RefreshContext(connection.OrganizationId)));
            update.Parameters.AddWithValue("refresh_expires", NpgsqlDbType.TimestampTz, (object?)tokens.RefreshTokenExpiresAt ?? DBNull.Value);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return new QuickBooksSession(connection.Environment, connection.RealmId, tokens.AccessToken);
    }

    /// <summary>Runs one sync for the farm. Returns Skipped when another run holds the farm's lock.</summary>
    public async Task<Result> SyncAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var connection = await LoadAsync(organizationId, cancellationToken);
        if (connection is null)
        {
            return new Result(0, 0, 0, true, "QuickBooks is not connected.");
        }

        await using var lockConn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using (var take = lockConn.CreateCommand())
        {
            take.CommandText = "select pg_try_advisory_lock(hashtextextended('quickbooks:' || @id::text, 0))";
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
            release.CommandText = "select pg_advisory_unlock(hashtextextended('quickbooks:' || @id::text, 0))";
            release.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
            await release.ExecuteScalarAsync(CancellationToken.None);
        }
    }

    private async Task<Result> RunAsync(Connection connection, CancellationToken cancellationToken)
    {
        string? error = null;
        int invoices = 0, payments = 0, failed = 0;
        try
        {
            if (connection.IncomeAccountId is null)
            {
                throw new QuickBooksApiException("Choose the income account for MicroFarm Manager sales in Settings > Integrations > QuickBooks.");
            }

            var session = await SessionAsync(connection, cancellationToken);
            var run = new Run(this, connection, session);

            foreach (var order in await OrdersToInvoiceAsync(connection, cancellationToken))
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

            foreach (var payment in await PaymentsToRecordAsync(connection, cancellationToken))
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

            if (failed > 0)
            {
                error = failed == 1
                    ? "1 record couldn't be sent to QuickBooks. See the details in Settings."
                    : $"{failed} records couldn't be sent to QuickBooks. See the details in Settings.";
            }
        }
        catch (QuickBooksApiException ex)
        {
            error = ex.Message;
            if (ex.IsAuthError)
            {
                await SetReconnectAsync(connection.Id, ex.Message, cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "QuickBooks sync for farm {FarmId} failed.", connection.OrganizationId);
            error = ex is CryptographicException
                ? "The saved QuickBooks sign-in can't be read on the server any more. Connect QuickBooks again."
                : "The QuickBooks sync stopped because of a server error. It will be tried again on the next sync.";
        }

        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "update public.quickbooks_connections set last_synced_at = now(), last_error = @error, updated_at = now() where id = @id";
            cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
            cmd.Parameters.AddWithValue("error", NpgsqlDbType.Text, (object?)error ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (error is not null)
        {
            logger.LogInformation("QuickBooks sync for farm {FarmId}: {Error}", connection.OrganizationId, error);
        }

        return new Result(invoices, payments, failed, false, error);
    }

    private async Task SetReconnectAsync(Guid connectionId, string message, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "update public.quickbooks_connections set needs_reconnect = true, last_error = @error, updated_at = now() where id = @id";
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connectionId);
        cmd.Parameters.AddWithValue("error", NpgsqlDbType.Text, message);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record OrderRow(
        Guid Id, string Number, DateOnly TxnDate, string Currency, Guid CustomerId, int? TermsDays, string? Email, Address? ShipTo);

    private sealed record LineRow(Guid? ProductId, string Name, decimal Quantity, decimal UnitPrice, decimal DiscountPercent, decimal TaxRate, decimal Subtotal, bool IsDeliveryFee);

    /// <summary>
    /// The local id a farm's "Delivery fee" QuickBooks item is recorded under: stable per farm
    /// and never a product's id or the farm's own (which stands for lines with no product).
    /// </summary>
    public static Guid DeliveryFeeItemKey(Guid organizationId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"quickbooks-item:delivery_fee:{organizationId:N}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    private sealed record PaymentRow(Guid LocalId, string EntityType, string Reference, decimal Amount, DateOnly Date, string? Note, string InvoiceId, Guid CustomerId);

    private sealed record Address(string? Line1, string? Line2, string? City, string? Region, string? PostalCode, string? Country)
    {
        public Dictionary<string, object>? ToBody()
        {
            var body = new Dictionary<string, object>();
            Put(body, "Line1", Line1);
            Put(body, "Line2", Line2);
            Put(body, "City", City);
            Put(body, "CountrySubDivisionCode", Region);
            Put(body, "PostalCode", PostalCode);
            Put(body, "Country", Country);
            return body.Count == 0 ? null : body;
        }
    }

    private async Task<List<OrderRow>> OrdersToInvoiceAsync(Connection connection, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select o.id, upper(o.order_number), coalesce(o.actual_delivery_date, o.target_delivery_date), o.currency, o.customer_id,
                   c.payment_terms_days, coalesce(nullif(btrim(o.delivery_email), ''), nullif(btrim(c.billing_email), ''), nullif(btrim(c.email), '')),
                   o.delivery_address_line1, o.delivery_address_line2, o.delivery_city, o.delivery_state_province,
                   o.delivery_postal_code, o.delivery_country
            from public.sales_orders o
            join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            left join public.quickbooks_sync_records r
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
            var ship = new Address(Str(reader, 7), Str(reader, 8), Str(reader, 9), Str(reader, 10), Str(reader, 11), Str(reader, 12));
            rows.Add(new OrderRow(
                reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateOnly>(2), reader.GetString(3).Trim(), reader.GetGuid(4),
                reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture), Str(reader, 6), ship));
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
                   inv.remote_id, o.customer_id
            from public.payments p
            join public.sales_orders o on o.organization_id = p.organization_id and o.order_number = p.reference_number
            join public.quickbooks_sync_records inv
                 on inv.connection_id = @conn and inv.entity_type = 'invoice' and inv.local_id = o.id and inv.status = 'synced'
            left join public.quickbooks_sync_records r
                 on r.connection_id = @conn and r.entity_type = 'payment' and r.local_id = p.id
            where p.organization_id = @org
              and p.status = 'succeeded'
              and p.amount > 0
              and (p.gateway_live is true or p.gateway_provider is null)
              and (r.id is null or (r.status = 'failed' and r.attempts < @max))
            union all
            select o.id, 'order_payment', upper(o.order_number), o.total_amount, coalesce(o.actual_delivery_date, o.target_delivery_date),
                   'Order ' || upper(o.order_number) || ' marked paid in MicroFarm Manager',
                   inv.remote_id, o.customer_id
            from public.sales_orders o
            join public.organizations org on org.id = o.organization_id
            join public.quickbooks_sync_records inv
                 on inv.connection_id = @conn and inv.entity_type = 'invoice' and inv.local_id = o.id and inv.status = 'synced'
            left join public.quickbooks_sync_records r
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
                Str(reader, 5), reader.GetString(6), reader.GetGuid(7)));
        }

        return rows;
    }

    private async Task<string?> RemoteIdAsync(Guid connectionId, string entityType, Guid localId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select remote_id from public.quickbooks_sync_records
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
            insert into public.quickbooks_sync_records
                (organization_id, connection_id, entity_type, local_id, remote_id, status, attempts, last_error, synced_at)
            values (@org, @conn, @type, @local, @remote, @status, case when @remote::text is null then 1 else 0 end, @error,
                    case when @remote::text is null then null else now() end)
            on conflict (connection_id, entity_type, local_id) do update
            set remote_id = excluded.remote_id,
                status = excluded.status,
                attempts = case when excluded.remote_id is null then quickbooks_sync_records.attempts + 1 else quickbooks_sync_records.attempts end,
                last_error = excluded.last_error,
                synced_at = coalesce(excluded.synced_at, quickbooks_sync_records.synced_at),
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

    /// <summary>One sync run's calls, with the customers and items it already resolved.</summary>
    private sealed class Run(QuickBooksSync sync, Connection connection, QuickBooksSession session)
    {
        private readonly Dictionary<(string, Guid), string> _resolved = [];

        public async Task<bool> InvoiceAsync(OrderRow order, CancellationToken cancellationToken)
        {
            try
            {
                if (connection.HomeCurrency is { Length: 3 } home && !string.Equals(home, order.Currency, StringComparison.OrdinalIgnoreCase))
                {
                    throw new QuickBooksApiException($"Order {order.Number} is in {order.Currency}, but the QuickBooks company uses {home}.");
                }

                var customerId = await CustomerAsync(order.CustomerId, cancellationToken);
                var lines = new List<object>();
                foreach (var line in await sync.LinesAsync(connection.OrganizationId, order.Id, cancellationToken))
                {
                    if (line.Quantity <= 0)
                    {
                        continue;
                    }

                    var itemId = await ItemAsync(line, cancellationToken);
                    var unitPrice = line.UnitPrice * line.Quantity == line.Subtotal ? line.UnitPrice : decimal.Round(line.Subtotal / line.Quantity, 5);
                    var detail = new Dictionary<string, object>
                    {
                        ["ItemRef"] = new { value = itemId },
                        ["Qty"] = line.Quantity,
                        ["UnitPrice"] = unitPrice,
                        ["TaxCodeRef"] = new { value = TaxCode(line.TaxRate, order.Number) },
                    };
                    lines.Add(new Dictionary<string, object>
                    {
                        ["DetailType"] = "SalesItemLineDetail",
                        ["Amount"] = decimal.Round(line.Subtotal, 2),
                        ["Description"] = line.DiscountPercent == 0 ? line.Name : $"{line.Name} ({RateKey(OrderAmounts.Money(line.DiscountPercent))}% off)",
                        ["SalesItemLineDetail"] = detail,
                    });
                }

                if (lines.Count == 0)
                {
                    throw new QuickBooksApiException($"Order {order.Number} has no lines to invoice.");
                }

                var docNumber = order.Number.Length > 21 ? order.Number[..21] : order.Number;
                var invoiceId = await sync.Client.FindIdAsync(session, "Invoice", "DocNumber", docNumber, cancellationToken);
                if (invoiceId is null)
                {
                    var body = new Dictionary<string, object>
                    {
                        ["CustomerRef"] = new { value = customerId },
                        ["DocNumber"] = docNumber,
                        ["TxnDate"] = order.TxnDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["PrivateNote"] = $"MicroFarm Manager order {order.Number}",
                        ["Line"] = lines,
                    };
                    if (order.TermsDays is > 0 and var days)
                    {
                        body["DueDate"] = order.TxnDate.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    }

                    if (!connection.IsUs)
                    {
                        body["GlobalTaxCalculation"] = "TaxExcluded";
                    }

                    Put(body, "BillEmail", order.Email is null ? null : new { Address = order.Email });
                    Put(body, "ShipAddr", order.ShipTo?.ToBody());
                    invoiceId = await sync.Client.CreateAsync(session, "Invoice", body, cancellationToken);
                }

                await sync.RecordAsync(connection, "invoice", order.Id, invoiceId, null, cancellationToken);
                return true;
            }
            catch (QuickBooksApiException ex) when (!ex.IsAuthError)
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
                var reference = payment.Reference.Length > 21 ? payment.Reference[..21] : payment.Reference;

                // A run that timed out after QuickBooks saved the payment finds it here instead of recording it twice.
                var id = await sync.Client.FindPaymentIdAsync(session, customerId, reference, cancellationToken);
                if (id is null)
                {
                    var body = new Dictionary<string, object>
                    {
                        ["CustomerRef"] = new { value = customerId },
                        ["TotalAmt"] = decimal.Round(payment.Amount, 2),
                        ["TxnDate"] = payment.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["PaymentRefNum"] = reference,
                        ["Line"] = new[]
                        {
                            new { Amount = decimal.Round(payment.Amount, 2), LinkedTxn = new[] { new { TxnId = payment.InvoiceId, TxnType = "Invoice" } } },
                        },
                    };
                    Put(body, "PrivateNote", payment.Note);
                    id = await sync.Client.CreateAsync(session, "Payment", body, cancellationToken);
                }

                await sync.RecordAsync(connection, payment.EntityType, payment.LocalId, id, null, cancellationToken);
                return true;
            }
            catch (QuickBooksApiException ex) when (!ex.IsAuthError)
            {
                await sync.RecordAsync(connection, payment.EntityType, payment.LocalId, null, ex.Message, cancellationToken);
                return false;
            }
        }

        private string TaxCode(decimal rate, string orderNumber)
        {
            if (connection.IsUs)
            {
                return rate > 0 ? "TAX" : "NON";
            }

            return connection.TaxCodes.TryGetValue(RateKey(rate), out var code)
                ? code
                : throw new QuickBooksApiException(
                    $"Order {orderNumber} uses a {RateKey(rate)}% tax rate with no QuickBooks tax code. Choose one in Settings > Integrations > QuickBooks.");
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
                var customer = await sync.CustomerBodyAsync(connection, customerId, cancellationToken);
                var name = (string)customer["DisplayName"];
                var id = await sync.Client.FindIdAsync(session, "Customer", "DisplayName", name, cancellationToken);
                if (id is null)
                {
                    try
                    {
                        id = await sync.Client.CreateAsync(session, "Customer", customer, cancellationToken);
                    }
                    catch (QuickBooksApiException ex) when (ex.IsDuplicateName)
                    {
                        customer["DisplayName"] = SafeName($"{name} (customer)", 500);
                        id = await sync.Client.CreateAsync(session, "Customer", customer, cancellationToken);
                    }
                }

                await sync.RecordAsync(connection, "customer", customerId, id, null, cancellationToken);
                return _resolved[("customer", customerId)] = id;
            }
            catch (QuickBooksApiException ex) when (!ex.IsAuthError)
            {
                await sync.RecordAsync(connection, "customer", customerId, null, ex.Message, cancellationToken);
                throw new QuickBooksApiException($"The customer couldn't be created in QuickBooks: {ex.Message}");
            }
        }

        private async Task<string> ItemAsync(LineRow line, CancellationToken cancellationToken)
        {
            var key = line.IsDeliveryFee ? DeliveryFeeItemKey(connection.OrganizationId) : line.ProductId ?? connection.OrganizationId;
            if (_resolved.TryGetValue(("item", key), out var known)
                || (known = await sync.RemoteIdAsync(connection.Id, "item", key, cancellationToken)) is not null)
            {
                return _resolved[("item", key)] = known;
            }

            try
            {
                var item = await sync.ItemBodyAsync(connection, line, cancellationToken);
                var name = (string)item["Name"];
                var id = await sync.Client.FindIdAsync(session, "Item", "Name", name, cancellationToken);
                if (id is null)
                {
                    try
                    {
                        id = await sync.Client.CreateAsync(session, "Item", item, cancellationToken);
                    }
                    catch (QuickBooksApiException ex) when (ex.IsDuplicateName)
                    {
                        item["Name"] = SafeName($"{name} (MFM)", 100);
                        id = await sync.Client.CreateAsync(session, "Item", item, cancellationToken);
                    }
                }

                await sync.RecordAsync(connection, "item", key, id, null, cancellationToken);
                return _resolved[("item", key)] = id;
            }
            catch (QuickBooksApiException ex) when (!ex.IsAuthError)
            {
                await sync.RecordAsync(connection, "item", key, null, ex.Message, cancellationToken);
                throw new QuickBooksApiException($"The item for {line.Name} couldn't be created in QuickBooks: {ex.Message}");
            }
        }
    }

    private async Task<List<LineRow>> LinesAsync(Guid organizationId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select product_id, product_name, quantity_ordered,
                   -- QuickBooks adds the tax itself, so it gets the price without it.
                   case when price_includes_tax then round(one.price * 100 / (100 + tax_rate_percent), 5) else one.price end,
                   coalesce(discount_percent, 0),
                   coalesce(tax_rate_percent, 0), line_subtotal, line_kind = 'delivery_fee', unit
            from public.sales_order_lines
            -- What was weighed goes as kilograms or litres, at the price of one of those.
            cross join lateral (select case when unit is null then unit_price else unit_price * 1000 end as price) one
            where sales_order_id = @order and organization_id = @org
            order by line_number
            """;
        cmd.Parameters.AddWithValue("order", NpgsqlDbType.Uuid, orderId);
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, organizationId);
        var rows = new List<LineRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new LineRow(
                reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(8) ? reader.GetInt32(2) : reader.GetInt32(2) / 1000m,
                reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5), reader.GetDecimal(6), reader.GetBoolean(7)));
        }

        return rows;
    }

    private async Task<Dictionary<string, object>> CustomerBodyAsync(Connection connection, Guid customerId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select name, company_name, coalesce(nullif(btrim(billing_email), ''), email), phone, is_tax_exempt,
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
            throw new QuickBooksApiException("The order's customer no longer exists.");
        }

        var body = new Dictionary<string, object> { ["DisplayName"] = SafeName(reader.GetString(0), 500) };
        Put(body, "CompanyName", Str(reader, 1) is { } company ? SafeName(company, 100) : null);
        Put(body, "PrimaryEmailAddr", Str(reader, 2) is { } email ? new { Address = email } : null);
        Put(body, "PrimaryPhone", Str(reader, 3) is { } phone ? new { FreeFormNumber = phone } : null);
        Put(body, "BillAddr", new Address(Str(reader, 5), Str(reader, 6), Str(reader, 7), Str(reader, 8), Str(reader, 9), Str(reader, 10)).ToBody());
        Put(body, "ShipAddr", new Address(Str(reader, 11), Str(reader, 12), Str(reader, 13), Str(reader, 14), Str(reader, 15), Str(reader, 16)).ToBody());
        if (connection.IsUs)
        {
            body["Taxable"] = !reader.GetBoolean(4);
        }

        body["Notes"] = "Created by MicroFarm Manager";
        return body;
    }

    private async Task<Dictionary<string, object>> ItemBodyAsync(Connection connection, LineRow line, CancellationToken cancellationToken)
    {
        string name = line.Name;
        string? description = null;
        decimal price = line.UnitPrice;
        decimal rate = line.TaxRate;
        var type = "NonInventory";
        if (line.IsDeliveryFee)
        {
            name = "Delivery fee";
            type = "Service";
        }
        else if (line.ProductId is { } productId)
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                select name, description,
                       case when price_includes_tax then round(unit_price * 100 / (100 + tax_rate_percent), 2) else unit_price end,
                       coalesce(tax_rate_percent, 0)
                from public.products where id = @id and organization_id = @org
                """;
            cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, productId);
            cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, connection.OrganizationId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                (name, description, price, rate) = (reader.GetString(0), Str(reader, 1), reader.GetDecimal(2), reader.GetDecimal(3));
            }
        }
        else
        {
            name = "MicroFarm Manager sale";
        }

        var body = new Dictionary<string, object>
        {
            ["Name"] = SafeName(name, 100),
            ["Type"] = type,
            ["IncomeAccountRef"] = new { value = connection.IncomeAccountId! },
            ["UnitPrice"] = price,
        };
        Put(body, "Description", description is null ? null : description.Length > 4000 ? description[..4000] : description);
        if (connection.IsUs)
        {
            body["Taxable"] = rate > 0;
        }

        return body;
    }

    private static void Put(Dictionary<string, object> body, string key, object? value)
    {
        if (value is not null && value is not string { Length: 0 })
        {
            body[key] = value is string text ? text.Trim() : value;
        }
    }

    private static string? Str(NpgsqlDataReader reader, int i) =>
        reader.IsDBNull(i) ? null : reader.GetString(i).Trim() is { Length: > 0 } text ? text : null;
}
