using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// QuickBooks Online for one farm: connect with Intuit, choose the income account
/// and (outside the US) the tax code for each tax rate, then delivered orders are
/// sent as invoices by <see cref="QuickBooksSyncWorker"/> or "Sync now".
/// </summary>
public static class QuickBooksEndpoints
{
    public sealed record OAuthCompleteRequest(string? Code, string? State, string? RealmId);

    public sealed record UpdateRequest(
        string? IncomeAccountId,
        Dictionary<string, string?>? TaxMappings,
        bool? AutoSync,
        DateOnly? SyncFrom);

    public static IEndpointRouteBuilder MapQuickBooksEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/integrations/quickbooks").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] QuickBooksSync sync,
            [FromServices] QuickBooksOAuth oauth,
            CancellationToken cancellationToken) =>
            Results.Ok(await StatusAsync(dataSource, sync, oauth, tenant.FarmId.Value, cancellationToken)))
            .RequirePermission("organization:manage");

        group.MapPost("/oauth/start", (
            ClaimsPrincipal user,
            [FromServices] ITenantContext tenant,
            [FromServices] SecretBox secrets,
            [FromServices] QuickBooksOAuth oauth) =>
        {
            if (!secrets.IsConfigured || !oauth.IsConfigured)
            {
                return NotConfigured();
            }

            var callerId = OrganizationAuthorization.CallerId(user);
            if (callerId is null)
            {
                return Results.Unauthorized();
            }

            var state = oauth.SignState(tenant.FarmId.Value, callerId.Value, DateTimeOffset.UtcNow);
            return Results.Ok(new { authorizeUrl = oauth.AuthorizeUrl(state) });
        }).RequirePermission("organization:manage");

        group.MapPost("/oauth/complete", async (
            ClaimsPrincipal user,
            [FromBody] OAuthCompleteRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] QuickBooksOAuth oauth,
            [FromServices] IQuickBooksClient client,
            [FromServices] QuickBooksSync sync,
            CancellationToken cancellationToken) =>
        {
            if (!secrets.IsConfigured || !oauth.IsConfigured)
            {
                return NotConfigured();
            }

            var state = oauth.ReadState(request.State, DateTimeOffset.UtcNow);
            if (state is null)
            {
                return Results.Problem(
                    "This QuickBooks sign-in has expired. Start connecting again from Settings.",
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "QuickBooks sign-in expired");
            }

            var orgId = tenant.FarmId.Value;
            var callerId = OrganizationAuthorization.CallerId(user);
            if (state.OrganizationId != orgId || state.UserId != callerId)
            {
                return Results.Problem(
                    "This QuickBooks sign-in was started by someone else or for another farm. Start connecting again.",
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "QuickBooks sign-in belongs to someone else");
            }

            var code = EndpointHelpers.TrimOrNull(request.Code);
            var realmId = EndpointHelpers.TrimOrNull(request.RealmId);
            if (code is null || code.Length > 512 || realmId is null || realmId.Length > 32 || !realmId.All(char.IsAsciiDigit))
            {
                return Results.Problem(
                    "QuickBooks didn't send back a company. Start connecting again and choose the company to connect.",
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "QuickBooks sign-in incomplete");
            }

            QuickBooksTokens tokens;
            QuickBooksCompany company;
            IReadOnlyList<QuickBooksRef> incomeAccounts;
            try
            {
                tokens = await client.ExchangeCodeAsync(code, cancellationToken);
                var session = new QuickBooksSession(oauth.Environment, realmId, tokens.AccessToken);
                company = await client.GetCompanyAsync(session, cancellationToken);
                incomeAccounts = await client.ListIncomeAccountsAsync(session, cancellationToken);
            }
            catch (QuickBooksApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest, title: "QuickBooks rejected the connection");
            }

            var defaultAccount = incomeAccounts.FirstOrDefault(a => a.Name.Equals("Sales of Product Income", StringComparison.OrdinalIgnoreCase))
                ?? incomeAccounts.FirstOrDefault(a => a.Name.Equals("Sales", StringComparison.OrdinalIgnoreCase))
                ?? incomeAccounts.FirstOrDefault(a => a.Name.StartsWith("Sales", StringComparison.OrdinalIgnoreCase));

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);
            await using (var clear = conn.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = """
                    delete from public.quickbooks_connections
                    where organization_id = @org and (realm_id <> @realm or environment <> @env)
                    """;
                clear.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
                clear.Parameters.AddWithValue("realm", NpgsqlDbType.Varchar, realmId);
                clear.Parameters.AddWithValue("env", NpgsqlDbType.Text, oauth.Environment);
                await clear.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var upsert = conn.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText = """
                    insert into public.quickbooks_connections (
                        organization_id, environment, realm_id, company_name, country, home_currency,
                        access_token_ciphertext, access_token_expires_at, refresh_token_ciphertext, refresh_token_expires_at,
                        income_account_id, income_account_name, sync_from, created_by)
                    values (@org, @env, @realm, @company, @country, @currency, @access, @access_expires, @refresh, @refresh_expires,
                            @account_id, @account_name,
                            (select (now() at time zone coalesce(o.timezone, 'UTC'))::date from public.organizations o where o.id = @org),
                            @user)
                    on conflict (organization_id) do update
                    set company_name = excluded.company_name,
                        country = excluded.country,
                        home_currency = excluded.home_currency,
                        access_token_ciphertext = excluded.access_token_ciphertext,
                        access_token_expires_at = excluded.access_token_expires_at,
                        refresh_token_ciphertext = excluded.refresh_token_ciphertext,
                        refresh_token_expires_at = excluded.refresh_token_expires_at,
                        income_account_id = coalesce(quickbooks_connections.income_account_id, excluded.income_account_id),
                        income_account_name = coalesce(quickbooks_connections.income_account_name, excluded.income_account_name),
                        needs_reconnect = false,
                        last_error = null,
                        updated_at = now()
                    """;
                upsert.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
                upsert.Parameters.AddWithValue("env", NpgsqlDbType.Text, oauth.Environment);
                upsert.Parameters.AddWithValue("realm", NpgsqlDbType.Varchar, realmId);
                upsert.Parameters.AddWithValue("company", NpgsqlDbType.Varchar, (object?)Clip(company.Name, 255) ?? DBNull.Value);
                upsert.Parameters.AddWithValue("country", NpgsqlDbType.Varchar, (object?)Clip(company.Country, 8) ?? DBNull.Value);
                upsert.Parameters.AddWithValue("currency", NpgsqlDbType.Varchar, (object?)Clip(company.HomeCurrency, 3) ?? DBNull.Value);
                upsert.Parameters.AddWithValue("access", NpgsqlDbType.Bytea, secrets.Seal(tokens.AccessToken, QuickBooksSync.AccessContext(orgId)));
                upsert.Parameters.AddWithValue("access_expires", NpgsqlDbType.TimestampTz, tokens.AccessTokenExpiresAt);
                upsert.Parameters.AddWithValue("refresh", NpgsqlDbType.Bytea, secrets.Seal(tokens.RefreshToken, QuickBooksSync.RefreshContext(orgId)));
                upsert.Parameters.AddWithValue("refresh_expires", NpgsqlDbType.TimestampTz, (object?)tokens.RefreshTokenExpiresAt ?? DBNull.Value);
                upsert.Parameters.AddWithValue("account_id", NpgsqlDbType.Varchar, (object?)defaultAccount?.Id ?? DBNull.Value);
                upsert.Parameters.AddWithValue("account_name", NpgsqlDbType.Varchar, (object?)Clip(defaultAccount?.Name, 255) ?? DBNull.Value);
                upsert.Parameters.AddWithValue("user", NpgsqlDbType.Uuid, (object?)callerId ?? DBNull.Value);
                try
                {
                    await upsert.ExecuteNonQueryAsync(cancellationToken);
                }
                catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
                {
                    return Results.Problem(
                        "This QuickBooks company is already connected to another farm. Disconnect it there first.",
                        statusCode: StatusCodes.Status409Conflict,
                        title: "QuickBooks company already connected");
                }
            }

            await tx.CommitAsync(cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, sync, oauth, orgId, cancellationToken));
        }).RequirePermission("organization:manage");

        group.MapGet("/options", async (
            [FromServices] ITenantContext tenant,
            [FromServices] QuickBooksSync sync,
            [FromServices] IQuickBooksClient client,
            CancellationToken cancellationToken) =>
        {
            var connection = await sync.LoadAsync(tenant.FarmId.Value, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            try
            {
                var session = await sync.SessionAsync(connection, cancellationToken);
                var accounts = await client.ListIncomeAccountsAsync(session, cancellationToken);
                var taxCodes = connection.IsUs ? [] : await client.ListTaxCodesAsync(session, cancellationToken);
                return Results.Ok(new
                {
                    incomeAccounts = accounts.Select(a => new { id = a.Id, name = a.Name }),
                    taxCodes = taxCodes.Select(t => new { id = t.Id, name = t.Name }),
                });
            }
            catch (QuickBooksApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "QuickBooks is unavailable");
            }
        }).RequirePermission("organization:manage");

        group.MapPatch("/", async (
            [FromBody] UpdateRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] QuickBooksSync sync,
            [FromServices] QuickBooksOAuth oauth,
            [FromServices] IQuickBooksClient client,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var connection = await sync.LoadAsync(orgId, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            string? accountId = connection.IncomeAccountId, accountName = connection.IncomeAccountName;
            var newAccountId = EndpointHelpers.TrimOrNull(request.IncomeAccountId);
            if (newAccountId is not null && newAccountId != connection.IncomeAccountId)
            {
                try
                {
                    var session = await sync.SessionAsync(connection, cancellationToken);
                    var account = (await client.ListIncomeAccountsAsync(session, cancellationToken)).FirstOrDefault(a => a.Id == newAccountId);
                    if (account is null)
                    {
                        return EndpointHelpers.Invalid("incomeAccountId", "Choose one of your QuickBooks income accounts.");
                    }

                    (accountId, accountName) = (account.Id, Clip(account.Name, 255));
                }
                catch (QuickBooksApiException exception)
                {
                    return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "QuickBooks is unavailable");
                }
            }

            var taxMap = new Dictionary<string, string>(connection.TaxCodes);
            foreach (var (rate, code) in request.TaxMappings ?? [])
            {
                if (!decimal.TryParse(rate, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) || parsed is < 0 or > 100)
                {
                    return EndpointHelpers.Invalid("taxMappings", $"\"{rate}\" isn't a tax rate.");
                }

                var key = QuickBooksSync.RateKey(parsed);
                var trimmed = EndpointHelpers.TrimOrNull(code);
                if (trimmed is null)
                {
                    taxMap.Remove(key);
                }
                else if (trimmed.Length > 32)
                {
                    return EndpointHelpers.Invalid("taxMappings", "That isn't a QuickBooks tax code.");
                }
                else
                {
                    taxMap[key] = trimmed;
                }
            }

            if (taxMap.Count > 50)
            {
                return EndpointHelpers.Invalid("taxMappings", "Map at most 50 tax rates.");
            }

            if (request.SyncFrom is { } from && (from.Year < 2000 || from > DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1)))
            {
                return EndpointHelpers.Invalid("syncFrom", "Choose a start date that isn't in the future.");
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);
            await using (var update = conn.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    update public.quickbooks_connections
                    set income_account_id = @account_id, income_account_name = @account_name, tax_code_map = @map::jsonb,
                        auto_sync = coalesce(@auto, auto_sync), sync_from = coalesce(@from, sync_from), updated_at = now()
                    where id = @id
                    """;
                update.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
                update.Parameters.AddWithValue("account_id", NpgsqlDbType.Varchar, (object?)accountId ?? DBNull.Value);
                update.Parameters.AddWithValue("account_name", NpgsqlDbType.Varchar, (object?)accountName ?? DBNull.Value);
                update.Parameters.AddWithValue("map", NpgsqlDbType.Text, JsonSerializer.Serialize(taxMap));
                update.Parameters.AddWithValue("auto", NpgsqlDbType.Boolean, (object?)request.AutoSync ?? DBNull.Value);
                update.Parameters.AddWithValue("from", NpgsqlDbType.Date, (object?)request.SyncFrom ?? DBNull.Value);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            // New settings may fix what failed before, so failed records get a fresh set of attempts.
            await ResetFailuresAsync(conn, tx, connection.Id, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, sync, oauth, orgId, cancellationToken));
        }).RequirePermission("organization:manage");

        group.MapPost("/sync", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] QuickBooksSync sync,
            [FromServices] QuickBooksOAuth oauth,
            CancellationToken cancellationToken) =>
            await SyncNowAsync(dataSource, sync, oauth, tenant.FarmId.Value, cancellationToken))
            .RequirePermission("organization:manage");

        group.MapGet("/failures", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                select r.entity_type, r.local_id, r.last_error, r.attempts, r.updated_at,
                       case r.entity_type
                           when 'invoice' then (select upper(o.order_number) from public.sales_orders o where o.id = r.local_id)
                           when 'order_payment' then (select upper(o.order_number) from public.sales_orders o where o.id = r.local_id)
                           when 'payment' then (select p.payment_number from public.payments p where p.id = r.local_id)
                           when 'customer' then (select c.name from public.customers c where c.id = r.local_id)
                           when 'item' then coalesce((select p.name from public.products p where p.id = r.local_id), 'MicroFarm Manager sale')
                       end
                from public.quickbooks_sync_records r
                join public.quickbooks_connections c on c.id = r.connection_id
                where c.organization_id = @org and r.status = 'failed'
                order by r.updated_at desc
                limit 100
                """;
            cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, tenant.FarmId.Value);
            var rows = new List<object>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new
                {
                    entityType = reader.GetString(0),
                    localId = reader.GetGuid(1),
                    error = reader.IsDBNull(2) ? null : reader.GetString(2),
                    attempts = reader.GetInt32(3),
                    gaveUp = reader.GetInt32(3) >= QuickBooksSync.MaxAttempts,
                    updatedAt = reader.GetFieldValue<DateTimeOffset>(4),
                    label = reader.IsDBNull(5) ? null : reader.GetString(5),
                });
            }

            return Results.Ok(new { failures = rows });
        }).RequirePermission("organization:manage");

        group.MapPost("/failures/retry", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] QuickBooksSync sync,
            [FromServices] QuickBooksOAuth oauth,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var connection = await sync.LoadAsync(orgId, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
            await using (var tx = await conn.BeginTransactionAsync(cancellationToken))
            {
                await ResetFailuresAsync(conn, tx, connection.Id, cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }

            return await SyncNowAsync(dataSource, sync, oauth, orgId, cancellationToken);
        }).RequirePermission("organization:manage");

        group.MapDelete("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IQuickBooksClient client,
            [FromServices] QuickBooksSync sync,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var connection = await sync.LoadAsync(orgId, cancellationToken);
            if (connection is null)
            {
                return Results.NoContent();
            }

            try
            {
                await client.RevokeAsync(secrets.Open(connection.RefreshToken, QuickBooksSync.RefreshContext(orgId)), cancellationToken);
            }
            catch (Exception exception) when (exception is QuickBooksApiException or System.Security.Cryptography.CryptographicException)
            {
                loggerFactory.CreateLogger("QuickBooks").LogInformation(exception, "QuickBooks token revoke failed for farm {FarmId}; disconnecting anyway.", orgId);
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "delete from public.quickbooks_connections where id = @id and organization_id = @org";
            cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
            cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return Results.NoContent();
        }).RequirePermission("organization:manage");

        return app;
    }

    private static async Task<IResult> SyncNowAsync(
        NpgsqlDataSource dataSource, QuickBooksSync sync, QuickBooksOAuth oauth, Guid orgId, CancellationToken cancellationToken)
    {
        var result = await sync.SyncAsync(orgId, cancellationToken);
        if (result.Skipped)
        {
            return result.Error is null
                ? Results.Problem("A QuickBooks sync is already running. Try again in a minute.", statusCode: StatusCodes.Status409Conflict, title: "Sync already running")
                : NotConnected();
        }

        return Results.Ok(new
        {
            invoices = result.Invoices,
            payments = result.Payments,
            failed = result.Failed,
            error = result.Error,
            status = await StatusAsync(dataSource, sync, oauth, orgId, cancellationToken),
        });
    }

    private static async Task ResetFailuresAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid connectionId, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            update public.quickbooks_sync_records set attempts = 0, updated_at = now()
            where connection_id = @id and status = 'failed' and attempts > 0
            """;
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connectionId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object> StatusAsync(
        NpgsqlDataSource dataSource, QuickBooksSync sync, QuickBooksOAuth oauth, Guid orgId, CancellationToken cancellationToken)
    {
        var connection = await sync.LoadAsync(orgId, cancellationToken);
        if (connection is null)
        {
            return new { configured = oauth.IsConfigured, connected = false, environment = oauth.Environment };
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        int invoices = 0, payments = 0, failed = 0, waiting = 0;
        await using (var counts = conn.CreateCommand())
        {
            counts.CommandText = """
                select
                    count(*) filter (where status = 'synced' and entity_type = 'invoice'),
                    count(*) filter (where status = 'synced' and entity_type in ('payment', 'order_payment')),
                    count(*) filter (where status = 'failed'),
                    (select count(*) from public.sales_orders o
                     where o.organization_id = @org and o.status = 'delivered'
                       and coalesce(o.actual_delivery_date, o.target_delivery_date) >= @from
                       and not exists (select 1 from public.quickbooks_sync_records x
                                       where x.connection_id = @conn and x.entity_type = 'invoice' and x.local_id = o.id))
                from public.quickbooks_sync_records where connection_id = @conn
                """;
            counts.Parameters.AddWithValue("conn", NpgsqlDbType.Uuid, connection.Id);
            counts.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
            counts.Parameters.AddWithValue("from", NpgsqlDbType.Date, connection.SyncFrom);
            await using var reader = await counts.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                (invoices, payments, failed, waiting) = ((int)reader.GetInt64(0), (int)reader.GetInt64(1), (int)reader.GetInt64(2), (int)reader.GetInt64(3));
            }
        }

        var rates = new List<decimal>();
        await using (var rateCmd = conn.CreateCommand())
        {
            rateCmd.CommandText = """
                select distinct rate from (
                    select coalesce(p.tax_rate_percent, 0) as rate from public.products p
                    where p.organization_id = @org and p.is_active
                    union
                    select coalesce(l.tax_rate_percent, 0) from public.sales_order_lines l
                    join public.sales_orders o on o.id = l.sales_order_id and o.organization_id = l.organization_id
                    where l.organization_id = @org and o.status = 'delivered'
                      and coalesce(o.actual_delivery_date, o.target_delivery_date) >= @from
                ) rates order by rate
                limit 50
                """;
            rateCmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
            rateCmd.Parameters.AddWithValue("from", NpgsqlDbType.Date, connection.SyncFrom);
            await using var reader = await rateCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rates.Add(reader.GetDecimal(0));
            }
        }

        var rateKeys = rates.Select(QuickBooksSync.RateKey).Distinct().ToList();
        return new
        {
            configured = oauth.IsConfigured,
            connected = true,
            environment = connection.Environment,
            companyName = connection.CompanyName,
            country = connection.Country,
            homeCurrency = connection.HomeCurrency,
            usesAutomatedSalesTax = connection.IsUs,
            incomeAccountId = connection.IncomeAccountId,
            incomeAccountName = connection.IncomeAccountName,
            taxRates = rateKeys,
            taxMappings = connection.TaxCodes,
            unmappedTaxRates = connection.IsUs ? [] : rateKeys.Where(rate => !connection.TaxCodes.ContainsKey(rate)).ToList(),
            syncFrom = connection.SyncFrom,
            autoSync = connection.AutoSync,
            needsReconnect = connection.NeedsReconnect,
            lastSyncedAt = connection.LastSyncedAt,
            lastError = connection.LastError,
            invoicesSynced = invoices,
            paymentsSynced = payments,
            failedCount = failed,
            waitingCount = waiting,
        };
    }

    private static IResult NotConfigured() => Results.Problem(
        "QuickBooks is not set up on this server yet.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "QuickBooks unavailable");

    private static IResult NotConnected() => Results.Problem(
        "Connect QuickBooks first.",
        statusCode: StatusCodes.Status404NotFound,
        title: "QuickBooks not connected");

    private static string? Clip(string? value, int max) =>
        value is null ? null : value.Length > max ? value[..max] : value;
}
