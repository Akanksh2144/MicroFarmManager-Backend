using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Zoho Books for one farm: connect through Zoho (any data centre), choose the Zoho
/// organization, and for GST organizations the farm's state, a default HSN/SAC code and
/// the CGST+SGST group and IGST tax for each tax rate. Delivered orders are then sent as
/// invoices by <see cref="ZohoBooksSyncWorker"/> or "Sync now".
/// </summary>
public static class ZohoBooksEndpoints
{
    public sealed record OAuthCompleteRequest(string? Code, string? State, string? AccountsServer, string? Location);

    public sealed record TaxMappingInput(string? Tax, string? Igst);

    public sealed record UpdateRequest(
        string? ZohoOrganizationId,
        string? FarmStateCode,
        string? DefaultHsnCode,
        Dictionary<string, TaxMappingInput?>? TaxMappings,
        bool? AutoSync,
        DateOnly? SyncFrom,
        ClearableString? DeliveryFeeSacCode = null);

    /// <summary>
    /// A PATCH field that tells "left out" (null) apart from JSON null, which clears it.
    /// A class, not a struct: the OpenAPI schema exporter serializes an optional parameter's
    /// default, and a struct default arrives as a null it cannot unbox.
    /// </summary>
    [JsonConverter(typeof(ClearableStringConverter))]
    public sealed record ClearableString(bool IsSet, string? Value);

    internal sealed class ClearableStringConverter : JsonConverter<ClearableString>
    {
        public override bool HandleNull => true;

        public override ClearableString Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
        {
            JsonTokenType.Null => new(true, null),
            JsonTokenType.String => new(true, reader.GetString()),
            _ => throw new JsonException("Expected a string or null."),
        };

        public override void Write(Utf8JsonWriter writer, ClearableString value, JsonSerializerOptions options)
        {
            if (value is null || value.Value is null)
            {
                writer.WriteNullValue();
                return;
            }

            writer.WriteStringValue(value.Value);
        }
    }

    public static IEndpointRouteBuilder MapZohoBooksEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/integrations/zoho-books").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ZohoBooksSync sync,
            [FromServices] ZohoBooksOAuth oauth,
            CancellationToken cancellationToken) =>
            Results.Ok(await StatusAsync(dataSource, sync, oauth, tenant.FarmId.Value, cancellationToken)))
            .RequirePermission("organization:manage");

        group.MapPost("/oauth/start", (
            ClaimsPrincipal user,
            [FromServices] ITenantContext tenant,
            [FromServices] SecretBox secrets,
            [FromServices] ZohoBooksOAuth oauth) =>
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
            [FromServices] ZohoBooksOAuth oauth,
            [FromServices] IZohoBooksClient client,
            [FromServices] ZohoBooksSync sync,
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
                    "This Zoho sign-in has expired. Start connecting again from Settings.",
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Zoho sign-in expired");
            }

            var orgId = tenant.FarmId.Value;
            var callerId = OrganizationAuthorization.CallerId(user);
            if (state.OrganizationId != orgId || state.UserId != callerId)
            {
                return Results.Problem(
                    "This Zoho sign-in was started by someone else or for another farm. Start connecting again.",
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Zoho sign-in belongs to someone else");
            }

            var code = EndpointHelpers.TrimOrNull(request.Code);
            if (code is null || code.Length > 512)
            {
                return Results.Problem(
                    "Zoho didn't send back a sign-in code. Start connecting again.",
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Zoho sign-in incomplete");
            }

            var accountsServer = ZohoBooksOAuth.AccountsServer(EndpointHelpers.TrimOrNull(request.AccountsServer) ?? ZohoBooksOAuth.DefaultAccountsServer);
            if (accountsServer is null)
            {
                return Results.Problem(
                    "Zoho sent the sign-in from a data centre MicroFarm Manager doesn't know. Start connecting again.",
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Unknown Zoho data centre");
            }

            var existing = await sync.LoadAsync(orgId, cancellationToken);
            string? issued = null;
            var stored = false;
            try
            {
                ZohoTokens tokens;
                string apiDomain;
                ZohoOrganization chosen;
                bool gst;
                Dictionary<string, ZohoBooksSync.TaxPair> suggested;
                try
                {
                    tokens = await client.ExchangeCodeAsync(accountsServer, code, cancellationToken);
                    issued = tokens.RefreshToken;
                    if (tokens.RefreshToken is null)
                    {
                        throw new ZohoApiException("Zoho didn't grant offline access. Start connecting again and accept the access request.");
                    }

                    apiDomain = ZohoBooksOAuth.ApiDomain(tokens.ApiDomain)
                        ?? throw new ZohoApiException("Zoho returned an API address MicroFarm Manager doesn't know. Start connecting again.");
                    var organizations = await client.ListOrganizationsAsync(new ZohoSession(apiDomain, tokens.AccessToken, null), cancellationToken);
                    chosen = organizations.FirstOrDefault(o => o.Id == existing?.ZohoOrganizationId)
                        ?? organizations.FirstOrDefault(o => o.IsDefault)
                        ?? organizations.FirstOrDefault()
                        ?? throw new ZohoApiException("This Zoho account has no Zoho Books organization yet. Set one up in Zoho Books, then connect again.");
                    var taxes = await client.ListTaxesAsync(new ZohoSession(apiDomain, tokens.AccessToken, chosen.Id), cancellationToken);
                    gst = ZohoBooksSync.IsGstOrganization(taxes);
                    await using var rateConn = await dataSource.OpenConnectionAsync(cancellationToken);
                    suggested = ZohoBooksSync.SuggestTaxes(await RateKeysAsync(rateConn, orgId, null, cancellationToken), taxes, gst);
                }
                catch (ZohoApiException exception)
                {
                    return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest, title: "Zoho rejected the connection");
                }

                await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
                await using var tx = await conn.BeginTransactionAsync(cancellationToken);
                if (existing is not null && existing.ZohoOrganizationId != chosen.Id)
                {
                    if (!await ZohoBooksSync.TryLockForChangeAsync(conn, tx, existing.Id, cancellationToken))
                    {
                        return SyncRunning();
                    }

                    await using var clear = conn.CreateCommand();
                    clear.Transaction = tx;
                    clear.CommandText = "delete from public.zoho_books_connections where id = @id";
                    clear.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, existing.Id);
                    await clear.ExecuteNonQueryAsync(cancellationToken);
                }

                await using (var upsert = conn.CreateCommand())
                {
                    upsert.Transaction = tx;
                    upsert.CommandText = """
                        insert into public.zoho_books_connections (
                            organization_id, accounts_server, api_domain, zoho_organization_id, zoho_organization_name, currency_code,
                            gst_enabled, farm_state_code, access_token_ciphertext, access_token_expires_at, refresh_token_ciphertext,
                            tax_map, sync_from, created_by)
                        values (@org, @accounts, @api, @zoho_org, @zoho_name, @currency, @gst, @state, @access, @access_expires, @refresh,
                                @map::jsonb,
                                (select (now() at time zone coalesce(o.timezone, 'UTC'))::date from public.organizations o where o.id = @org),
                                @user)
                        on conflict (organization_id) do update
                        set accounts_server = excluded.accounts_server,
                            api_domain = excluded.api_domain,
                            zoho_organization_name = excluded.zoho_organization_name,
                            currency_code = excluded.currency_code,
                            gst_enabled = excluded.gst_enabled,
                            farm_state_code = coalesce(zoho_books_connections.farm_state_code, excluded.farm_state_code),
                            access_token_ciphertext = excluded.access_token_ciphertext,
                            access_token_expires_at = excluded.access_token_expires_at,
                            refresh_token_ciphertext = excluded.refresh_token_ciphertext,
                            tax_map = case when zoho_books_connections.tax_map = '{}'::jsonb then excluded.tax_map else zoho_books_connections.tax_map end,
                            needs_reconnect = false,
                            last_error = null,
                            updated_at = now()
                        """;
                    upsert.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
                    upsert.Parameters.AddWithValue("accounts", NpgsqlDbType.Text, accountsServer);
                    upsert.Parameters.AddWithValue("api", NpgsqlDbType.Text, apiDomain);
                    upsert.Parameters.AddWithValue("zoho_org", NpgsqlDbType.Varchar, chosen.Id);
                    upsert.Parameters.AddWithValue("zoho_name", NpgsqlDbType.Varchar, (object?)Clip(chosen.Name, 255) ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("currency", NpgsqlDbType.Char, (object?)Currency(chosen.CurrencyCode) ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("gst", NpgsqlDbType.Boolean, gst);
                    upsert.Parameters.AddWithValue("state", NpgsqlDbType.Char, (object?)await FacilityStateAsync(conn, tx, orgId, cancellationToken) ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("access", NpgsqlDbType.Bytea, secrets.Seal(tokens.AccessToken, ZohoBooksSync.AccessContext(orgId)));
                    upsert.Parameters.AddWithValue("access_expires", NpgsqlDbType.TimestampTz, tokens.AccessTokenExpiresAt);
                    upsert.Parameters.AddWithValue("refresh", NpgsqlDbType.Bytea, secrets.Seal(tokens.RefreshToken!, ZohoBooksSync.RefreshContext(orgId)));
                    upsert.Parameters.AddWithValue("map", NpgsqlDbType.Text, ZohoBooksSync.SerializeTaxMap(suggested));
                    upsert.Parameters.AddWithValue("user", NpgsqlDbType.Uuid, (object?)callerId ?? DBNull.Value);
                    try
                    {
                        await upsert.ExecuteNonQueryAsync(cancellationToken);
                    }
                    catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
                    {
                        return AlreadyConnected();
                    }
                }

                await tx.CommitAsync(cancellationToken);
                stored = true;
            }
            finally
            {
                if (!stored)
                {
                    await RevokeQuietlyAsync(client, accountsServer, issued);
                }
            }

            if (existing is not null
                && OpenQuietly(secrets, existing.RefreshToken, ZohoBooksSync.RefreshContext(orgId)) is { } previous && previous != issued)
            {
                await RevokeQuietlyAsync(client, existing.AccountsServer, previous);
            }

            return Results.Ok(await StatusAsync(dataSource, sync, oauth, orgId, cancellationToken));
        }).RequirePermission("organization:manage");

        group.MapGet("/options", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ZohoBooksSync sync,
            [FromServices] IZohoBooksClient client,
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
                var organizations = await client.ListOrganizationsAsync(session with { OrganizationId = null }, cancellationToken);
                var taxes = await client.ListTaxesAsync(session, cancellationToken);
                var gst = ZohoBooksSync.IsGstOrganization(taxes);
                if (gst != connection.GstEnabled)
                {
                    await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
                    await using var update = conn.CreateCommand();
                    update.CommandText = "update public.zoho_books_connections set gst_enabled = @gst, updated_at = now() where id = @id";
                    update.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
                    update.Parameters.AddWithValue("gst", NpgsqlDbType.Boolean, gst);
                    await update.ExecuteNonQueryAsync(cancellationToken);
                }

                return Results.Ok(new
                {
                    gstEnabled = gst,
                    organizations = organizations.Select(o => new { id = o.Id, name = o.Name, currencyCode = o.CurrencyCode, isDefault = o.IsDefault }),
                    taxes = taxes.Select(t => new { id = t.Id, name = t.Name, percentage = t.Percentage, isGroup = t.IsGroup, isIgst = t.IsIgst }),
                    states = IndianStates.All.Select(s => new { code = s.Code, name = s.Name }),
                });
            }
            catch (ZohoApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Zoho Books is unavailable");
            }
        }).RequirePermission("organization:manage");

        group.MapPatch("/", async (
            [FromBody] UpdateRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ZohoBooksSync sync,
            [FromServices] ZohoBooksOAuth oauth,
            [FromServices] IZohoBooksClient client,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var connection = await sync.LoadAsync(orgId, cancellationToken);
            if (connection is null)
            {
                return NotConnected();
            }

            string? stateCode = connection.FarmStateCode;
            if (request.FarmStateCode is { } typedState)
            {
                stateCode = string.IsNullOrWhiteSpace(typedState) ? null : IndianStates.Code(typedState);
                if (!string.IsNullOrWhiteSpace(typedState) && stateCode is null)
                {
                    return EndpointHelpers.Invalid("farmStateCode", "Choose an Indian state or union territory.");
                }
            }

            var hsn = connection.DefaultHsnCode;
            if (request.DefaultHsnCode is not null && !ZohoBooksSync.TryHsn(request.DefaultHsnCode, out hsn))
            {
                return EndpointHelpers.Invalid("defaultHsnCode", "An HSN/SAC code has 4 to 8 digits.");
            }

            var sac = connection.DeliveryFeeSacCode;
            if (request.DeliveryFeeSacCode is { IsSet: true } feeSac && !ZohoBooksSync.TrySac(feeSac.Value, out sac))
            {
                return EndpointHelpers.Invalid("deliveryFeeSacCode", "A SAC code for a service starts with 99 and has 4 to 8 digits.");
            }

            if (request.SyncFrom is { } from && (from.Year < 2000 || from > DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1)))
            {
                return EndpointHelpers.Invalid("syncFrom", "Choose a start date that isn't in the future.");
            }

            ZohoOrganization? switchTo = null;
            var gst = connection.GstEnabled;
            var taxMap = new Dictionary<string, ZohoBooksSync.TaxPair>(connection.TaxMap);
            var newOrgId = EndpointHelpers.TrimOrNull(request.ZohoOrganizationId);
            if (newOrgId is not null && newOrgId != connection.ZohoOrganizationId)
            {
                try
                {
                    var session = await sync.SessionAsync(connection, cancellationToken);
                    switchTo = (await client.ListOrganizationsAsync(session with { OrganizationId = null }, cancellationToken)).FirstOrDefault(o => o.Id == newOrgId);
                    if (switchTo is null)
                    {
                        return EndpointHelpers.Invalid("zohoOrganizationId", "Choose one of your Zoho Books organizations.");
                    }

                    var taxes = await client.ListTaxesAsync(session with { OrganizationId = switchTo.Id }, cancellationToken);
                    gst = ZohoBooksSync.IsGstOrganization(taxes);
                    await using var rateConn = await dataSource.OpenConnectionAsync(cancellationToken);
                    taxMap = ZohoBooksSync.SuggestTaxes(await RateKeysAsync(rateConn, orgId, connection.SyncFrom, cancellationToken), taxes, gst);
                }
                catch (ZohoApiException exception)
                {
                    return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Zoho Books is unavailable");
                }
            }

            foreach (var (rate, mapping) in request.TaxMappings ?? [])
            {
                if (!decimal.TryParse(rate, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) || parsed is < 0 or > 100)
                {
                    return EndpointHelpers.Invalid("taxMappings", $"\"{rate}\" isn't a tax rate.");
                }

                var key = QuickBooksSync.RateKey(parsed);
                var tax = EndpointHelpers.TrimOrNull(mapping?.Tax);
                var igst = EndpointHelpers.TrimOrNull(mapping?.Igst);
                if (!IsZohoId(tax) || !IsZohoId(igst))
                {
                    return EndpointHelpers.Invalid("taxMappings", "That isn't a Zoho Books tax.");
                }

                if (tax is null && igst is null)
                {
                    taxMap.Remove(key);
                }
                else
                {
                    taxMap[key] = new ZohoBooksSync.TaxPair(tax, igst);
                }
            }

            if (taxMap.Count > 50)
            {
                return EndpointHelpers.Invalid("taxMappings", "Map at most 50 tax rates.");
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);
            if (switchTo is not null)
            {
                if (!await ZohoBooksSync.TryLockForChangeAsync(conn, tx, connection.Id, cancellationToken))
                {
                    return SyncRunning();
                }

                // Records point at the old organization's contacts, items and invoices.
                await using var clear = conn.CreateCommand();
                clear.Transaction = tx;
                clear.CommandText = "delete from public.zoho_books_sync_records where connection_id = @id";
                clear.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
                await clear.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var update = conn.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    update public.zoho_books_connections
                    set zoho_organization_id = @zoho_org, zoho_organization_name = @zoho_name, currency_code = @currency, gst_enabled = @gst,
                        farm_state_code = @state, default_hsn_code = @hsn, delivery_fee_sac_code = @sac, tax_map = @map::jsonb,
                        auto_sync = coalesce(@auto, auto_sync), sync_from = coalesce(@from, sync_from),
                        last_error = case when @switched then null else last_error end, updated_at = now()
                    where id = @id
                    """;
                update.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
                update.Parameters.AddWithValue("zoho_org", NpgsqlDbType.Varchar, switchTo?.Id ?? connection.ZohoOrganizationId);
                update.Parameters.AddWithValue("zoho_name", NpgsqlDbType.Varchar, (object?)(switchTo is null ? connection.OrganizationName : Clip(switchTo.Name, 255)) ?? DBNull.Value);
                update.Parameters.AddWithValue("currency", NpgsqlDbType.Char, (object?)(switchTo is null ? connection.CurrencyCode : Currency(switchTo.CurrencyCode)) ?? DBNull.Value);
                update.Parameters.AddWithValue("gst", NpgsqlDbType.Boolean, gst);
                update.Parameters.AddWithValue("state", NpgsqlDbType.Char, (object?)stateCode ?? DBNull.Value);
                update.Parameters.AddWithValue("hsn", NpgsqlDbType.Varchar, (object?)hsn ?? DBNull.Value);
                update.Parameters.AddWithValue("sac", NpgsqlDbType.Varchar, (object?)sac ?? DBNull.Value);
                update.Parameters.AddWithValue("map", NpgsqlDbType.Text, ZohoBooksSync.SerializeTaxMap(taxMap));
                update.Parameters.AddWithValue("auto", NpgsqlDbType.Boolean, (object?)request.AutoSync ?? DBNull.Value);
                update.Parameters.AddWithValue("from", NpgsqlDbType.Date, (object?)request.SyncFrom ?? DBNull.Value);
                update.Parameters.AddWithValue("switched", NpgsqlDbType.Boolean, switchTo is not null);
                try
                {
                    await update.ExecuteNonQueryAsync(cancellationToken);
                }
                catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
                {
                    return AlreadyConnected();
                }
            }

            // New settings may fix what failed before, so failed records get a fresh set of attempts.
            await ResetFailuresAsync(conn, tx, connection.Id, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return Results.Ok(await StatusAsync(dataSource, sync, oauth, orgId, cancellationToken));
        }).RequirePermission("organization:manage");

        group.MapPost("/sync", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ZohoBooksSync sync,
            [FromServices] ZohoBooksOAuth oauth,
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
                           when 'item' then coalesce((select p.name from public.products p where p.id = r.local_id), 'Delivery fee')
                       end
                from public.zoho_books_sync_records r
                join public.zoho_books_connections c on c.id = r.connection_id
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
                    gaveUp = reader.GetInt32(3) >= ZohoBooksSync.MaxAttempts,
                    updatedAt = reader.GetFieldValue<DateTimeOffset>(4),
                    label = reader.IsDBNull(5) ? null : reader.GetString(5),
                });
            }

            return Results.Ok(new { failures = rows });
        }).RequirePermission("organization:manage");

        group.MapPost("/failures/retry", async (
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ZohoBooksSync sync,
            [FromServices] ZohoBooksOAuth oauth,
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
            [FromServices] IZohoBooksClient client,
            [FromServices] ZohoBooksSync sync,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var connection = await sync.LoadAsync(orgId, cancellationToken);
            if (connection is null)
            {
                return Results.NoContent();
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);
            if (!await ZohoBooksSync.TryLockForChangeAsync(conn, tx, connection.Id, cancellationToken))
            {
                return SyncRunning();
            }

            try
            {
                await client.RevokeAsync(connection.AccountsServer, secrets.Open(connection.RefreshToken, ZohoBooksSync.RefreshContext(orgId)), cancellationToken);
            }
            catch (Exception exception) when (exception is ZohoApiException or System.Security.Cryptography.CryptographicException)
            {
                loggerFactory.CreateLogger("ZohoBooks").LogInformation(exception, "Zoho token revoke failed for farm {FarmId}; disconnecting anyway.", orgId);
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "delete from public.zoho_books_connections where id = @id and organization_id = @org";
                cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connection.Id);
                cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            return Results.NoContent();
        }).RequirePermission("organization:manage");

        return app;
    }

    private static async Task<IResult> SyncNowAsync(
        NpgsqlDataSource dataSource, ZohoBooksSync sync, ZohoBooksOAuth oauth, Guid orgId, CancellationToken cancellationToken)
    {
        var result = await sync.SyncAsync(orgId, cancellationToken);
        if (result.Skipped)
        {
            return result.Error is null ? SyncRunning() : NotConnected();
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
            update public.zoho_books_sync_records set attempts = 0, updated_at = now()
            where connection_id = @id and status = 'failed' and attempts > 0
            """;
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, connectionId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The tax rates the farm's active products and delivered orders (from <paramref name="from"/>) use.</summary>
    private static async Task<List<string>> RateKeysAsync(NpgsqlConnection conn, Guid orgId, DateOnly? from, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select distinct rate from (
                select coalesce(p.tax_rate_percent, 0) as rate from public.products p
                where p.organization_id = @org and p.is_active
                union
                select coalesce(l.tax_rate_percent, 0) from public.sales_order_lines l
                join public.sales_orders o on o.id = l.sales_order_id and o.organization_id = l.organization_id
                where l.organization_id = @org and o.status = 'delivered' and @from::date is not null
                  and coalesce(o.actual_delivery_date, o.target_delivery_date) >= @from
                union
                select 0
            ) rates order by rate
            limit 50
            """;
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
        cmd.Parameters.AddWithValue("from", NpgsqlDbType.Date, (object?)from ?? DBNull.Value);
        var rates = new List<decimal>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rates.Add(reader.GetDecimal(0));
        }

        return rates.Select(QuickBooksSync.RateKey).Distinct().ToList();
    }

    /// <summary>The farm's GST state from its facilities' addresses, when one names an Indian state.</summary>
    private static async Task<string?> FacilityStateAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            select state_province from public.facilities
            where organization_id = @org and nullif(btrim(state_province), '') is not null
            order by created_at
            """;
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (IndianStates.Code(reader.GetString(0)) is { } code)
            {
                return code;
            }
        }

        return null;
    }

    private static async Task<object> StatusAsync(
        NpgsqlDataSource dataSource, ZohoBooksSync sync, ZohoBooksOAuth oauth, Guid orgId, CancellationToken cancellationToken)
    {
        var connection = await sync.LoadAsync(orgId, cancellationToken);
        if (connection is null)
        {
            return new { configured = oauth.IsConfigured, connected = false };
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        int invoices = 0, payments = 0, failed = 0, waiting = 0, withoutHsn = 0;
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
                       and not exists (select 1 from public.zoho_books_sync_records x
                                       where x.connection_id = @conn and x.entity_type = 'invoice' and x.local_id = o.id)),
                    (select count(*) from public.products p where p.organization_id = @org and p.is_active and p.hsn_sac_code is null)
                from public.zoho_books_sync_records where connection_id = @conn
                """;
            counts.Parameters.AddWithValue("conn", NpgsqlDbType.Uuid, connection.Id);
            counts.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, orgId);
            counts.Parameters.AddWithValue("from", NpgsqlDbType.Date, connection.SyncFrom);
            await using var reader = await counts.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                (invoices, payments, failed, waiting, withoutHsn) = (
                    (int)reader.GetInt64(0), (int)reader.GetInt64(1), (int)reader.GetInt64(2), (int)reader.GetInt64(3), (int)reader.GetInt64(4));
            }
        }

        var rateKeys = await RateKeysAsync(conn, orgId, connection.SyncFrom, cancellationToken);
        var unmapped = rateKeys.Where(rate =>
        {
            connection.TaxMap.TryGetValue(rate, out var pair);
            return connection.GstEnabled
                ? pair?.Tax is null || pair.Igst is null
                : pair?.Tax is null && rate != "0";
        }).ToList();
        return new
        {
            configured = oauth.IsConfigured,
            connected = true,
            organizationId = connection.ZohoOrganizationId,
            organizationName = connection.OrganizationName,
            currencyCode = connection.CurrencyCode,
            gstEnabled = connection.GstEnabled,
            farmStateCode = connection.FarmStateCode,
            defaultHsnCode = connection.DefaultHsnCode,
            deliveryFeeSacCode = connection.DeliveryFeeSacCode,
            productsWithoutHsn = withoutHsn,
            taxRates = rateKeys,
            taxMappings = connection.TaxMap.ToDictionary(p => p.Key, p => new { tax = p.Value.Tax, igst = p.Value.Igst }),
            unmappedTaxRates = unmapped,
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

    private static bool IsZohoId(string? id) => id is null || (id.Length <= 32 && id.All(char.IsAsciiDigit));

    private static string? Currency(string? code) =>
        code is { Length: 3 } && code.All(char.IsAsciiLetter) ? code.ToUpperInvariant() : null;

    private static IResult NotConfigured() => Results.Problem(
        "Zoho Books is not set up on this server yet.",
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Zoho Books unavailable");

    private static IResult NotConnected() => Results.Problem(
        "Connect Zoho Books first.",
        statusCode: StatusCodes.Status404NotFound,
        title: "Zoho Books not connected");

    private static IResult SyncRunning() => Results.Problem(
        "A Zoho Books sync is already running. Try again in a minute.",
        statusCode: StatusCodes.Status409Conflict,
        title: "Sync already running");

    /// <summary>Best effort: a token Zoho won't revoke now is no reason to fail what the farm asked for.</summary>
    private static async Task RevokeQuietlyAsync(IZohoBooksClient client, string accountsServer, string? refreshToken)
    {
        if (refreshToken is null)
        {
            return;
        }

        try
        {
            await client.RevokeAsync(accountsServer, refreshToken, CancellationToken.None);
        }
        catch (ZohoApiException)
        {
        }
    }

    private static string? OpenQuietly(SecretBox secrets, byte[] ciphertext, string context)
    {
        try
        {
            return secrets.Open(ciphertext, context);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private static IResult AlreadyConnected() => Results.Problem(
        "This Zoho Books organization is already connected to another farm. Disconnect it there first.",
        statusCode: StatusCodes.Status409Conflict,
        title: "Zoho Books organization already connected");

    private static string? Clip(string? value, int max) =>
        value is null ? null : value.Length > max ? value[..max] : value;
}
