using System.Globalization;
using System.Security.Claims;
using System.Text;
using MicroFarmManager.Api.Messaging;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Branded-app customer list, segments, export, and consent edits for farms
/// with branded_app_status = active.
/// </summary>
public static class MessagingCustomerEndpoints
{
    private static readonly HashSet<string> Segments =
        ["all", "no_order", "unreachable", "marketing_opted_in"];

    public static IEndpointRouteBuilder MapMessagingCustomerEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/messaging/customers")
            .RequireAuthorization()
            .RequireActiveMember();

        group.MapGet("/segments", ListSegments).RequirePermission("customers:view");
        group.MapGet("/", ListCustomers).RequirePermission("customers:view");
        group.MapGet("/export.csv", ExportCsv).RequirePermission("customers:export");
        group.MapGet("/{userId:guid}", GetCustomer).RequirePermission("customers:view");
        group.MapPatch("/{userId:guid}", PatchCustomer).RequirePermission("customers:manage", "organization:manage");

        // App reach for the unified Customers table. Not gated on branded_app_status so Shiso
        // customers still show their source and WhatsApp reach; messagingEnabled means the
        // branded app is active (push allowed). WhatsApp campaigns do not need that flag.
        var reach = app.MapGroup("/api/v1/customers/reach")
            .RequireAuthorization()
            .RequireActiveMember();
        reach.MapGet("/", ListCustomerReach).RequirePermission("customers:view");

        return app;
    }

    private static async Task<IResult> ListCustomerReach(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var messagingEnabled = await BrandedMessaging.IsActiveAsync(connection, orgId, cancellationToken)
            .ConfigureAwait(false);
        var scope = BrandedMessaging.AppScope(orgId);
        var pushEligible = BrandedMessaging.PushTokenEligibleSql("l.user_id");

        await using var cmd = new NpgsqlCommand($"""
            select l.customer_id,
                   l.user_id,
                   ba.user_id is not null as in_branded_app,
                   (
                       exists (
                           select 1 from public.app_customer_memberships m
                           where m.user_id = l.user_id and m.organization_id = @org and m.scope = 'shiso'
                       )
                       or exists (
                           select 1 from public.sales_orders o
                           where o.consumer_user_id = l.user_id and o.organization_id = @org
                             and o.app_scope = 'shiso'
                       )
                   ) as in_shiso,
                   least(
                       ba.created_at,
                       (select min(m.first_opened_at) from public.app_customer_memberships m
                        where m.user_id = l.user_id and m.organization_id = @org),
                       l.created_at
                   ) as joined_at,
                   greatest(ba.last_seen_at, sa.last_seen_at) as last_seen_at,
                   (cu.is_active and {pushEligible}) as push_reachable,
                   (
                       c.phone is not null
                       and {BrandedMessaging.WhatsAppConsentSql("l.user_id")}
                       and not exists (
                           select 1 from public.messaging_suppressions s
                           where s.organization_id = @org and s.phone_e164 = c.phone
                       )
                   ) as whatsapp_reachable,
                   ({BrandedMessaging.WhatsAppConsentSql("l.user_id")}) as marketing_opted_in,
                   case
                       when not cu.is_active then 'inactive'
                       when {pushEligible} then null
                       when exists (
                           select 1 from public.app_device_tokens t
                           where t.user_id = l.user_id and t.app_scope = @scope
                             and t.invalidated_at is not null and t.invalid_reason = 'account_deleted'
                       ) and not exists (
                           select 1 from public.app_device_tokens t
                           where t.user_id = l.user_id and t.app_scope = @scope
                             and t.invalidated_at is null and t.permission = 'granted'
                       ) then 'account_deleted'
                       when not exists (
                           select 1 from public.app_device_tokens t
                           where t.user_id = l.user_id and t.app_scope = @scope
                             and t.invalidated_at is null
                       ) then 'no_token'
                       when exists (
                           select 1 from public.app_device_tokens t
                           where t.user_id = l.user_id and t.app_scope = @scope
                             and t.invalidated_at is not null and t.invalid_reason = 'logged_out'
                       ) and not exists (
                           select 1 from public.app_device_tokens t
                           where t.user_id = l.user_id and t.app_scope = @scope
                             and t.invalidated_at is null and t.permission = 'granted'
                       ) then 'logged_out'
                       when exists (
                           select 1 from public.app_device_tokens t
                           where t.user_id = l.user_id and t.app_scope = @scope
                             and t.invalidated_at is null and t.permission = 'granted'
                             and t.last_seen_at < now() - make_interval(days => @stale_days)
                       ) then 'stale'
                       when not exists (
                           select 1 from public.app_accounts a
                           where a.user_id = l.user_id and a.app_id = @scope
                             and a.marketing_consent_at is not null
                             and a.marketing_opted_out_at is null
                       ) then 'no_consent'
                       else 'push_off'
                   end as push_reason
            from public.app_customer_farm_links l
            join public.customers cu on cu.id = l.customer_id and cu.organization_id = l.organization_id
            join public.shiso_customers c on c.user_id = l.user_id
            left join public.app_accounts ba on ba.user_id = l.user_id and ba.app_id = @scope
            left join public.app_accounts sa on sa.user_id = l.user_id and sa.app_id = 'shiso'
            where l.organization_id = @org
            """, connection);
        cmd.Parameters.AddWithValue("org", orgId);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("platforms", BrandedMessaging.PushPlatforms);
        cmd.Parameters.AddWithValue("stale_days", BrandedMessaging.TokenStaleDays);

        var items = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(new
            {
                customerId = reader.GetGuid(0),
                userId = reader.GetGuid(1),
                inBrandedApp = reader.GetBoolean(2),
                inShiso = reader.GetBoolean(3),
                joinedAt = reader.IsDBNull(4) ? (DateTime?)null : reader.GetDateTime(4),
                lastSeenAt = reader.IsDBNull(5) ? (DateTime?)null : reader.GetDateTime(5),
                pushReachable = reader.GetBoolean(6),
                whatsappReachable = reader.GetBoolean(7),
                marketingOptedIn = reader.GetBoolean(8),
                pushReason = reader.IsDBNull(9) ? null : reader.GetString(9),
            });
        }

        return Results.Ok(new
        {
            messagingEnabled,
            pushReady = messagingEnabled,
            pushMissing = (string?)null,
            items,
        });
    }

    private static async Task<IResult> RequireActive(
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await BrandedMessaging.IsActiveAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false))
        {
            return BrandedMessaging.NotActive();
        }

        return Results.Empty;
    }

    private static async Task<IResult> ListSegments(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await BrandedMessaging.IsActiveAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false))
        {
            return BrandedMessaging.NotActive();
        }

        var scope = BrandedMessaging.AppScope(tenant.FarmId.Value);
        await using var cmd = new NpgsqlCommand($"""
            with base as (
                select a.user_id,
                       a.orders_count,
                       a.marketing_consent_at,
                       a.marketing_opted_out_at,
                       c.phone,
                       {BrandedMessaging.PushTokenEligibleSql("a.user_id")} as push_ok,
                       c.phone is not null
                         and a.marketing_opted_out_at is null
                         and not exists (
                             select 1 from public.messaging_suppressions s
                             where s.organization_id = @org
                               and s.phone_e164 = c.phone
                         ) as wa_ok
                from public.app_accounts a
                join public.shiso_customers c on c.user_id = a.user_id
                where a.app_id = @scope
            )
            select
                count(*)::int as all_count,
                count(*) filter (where orders_count = 0)::int as no_order,
                count(*) filter (where not push_ok and not wa_ok)::int as unreachable,
                count(*) filter (
                    where marketing_consent_at is not null and marketing_opted_out_at is null
                )::int as marketing_opted_in
            from base
            """, connection);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        cmd.Parameters.AddWithValue("stale_days", BrandedMessaging.TokenStaleDays);
        cmd.Parameters.AddWithValue("platforms", BrandedMessaging.PushPlatforms);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return Results.Ok(new
        {
            all = reader.GetInt32(0),
            noOrder = reader.GetInt32(1),
            unreachable = reader.GetInt32(2),
            marketingOptedIn = reader.GetInt32(3),
        });
    }

    private static async Task<IResult> ListCustomers(
        [FromQuery] string? segment,
        [FromQuery] string? search,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await BrandedMessaging.IsActiveAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false))
        {
            return BrandedMessaging.NotActive();
        }

        var seg = string.IsNullOrWhiteSpace(segment) ? "all" : segment.Trim();
        if (!Segments.Contains(seg))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["segment"] = ["Must be all, no_order, unreachable, or marketing_opted_in."],
            });
        }

        var take = Math.Clamp(pageSize ?? 50, 1, 200);
        var pageNumber = Math.Max(page ?? 1, 1);
        var offset = (pageNumber - 1) * take;
        var scope = BrandedMessaging.AppScope(tenant.FarmId.Value);
        var filter = SegmentFilterSql(seg);
        var searchSql = string.IsNullOrWhiteSpace(search)
            ? ""
            : " and (c.name ilike @q or c.phone ilike @q or coalesce(c.email, '') ilike @q)";

        await using var cmd = new NpgsqlCommand($"""
            select a.user_id, c.name, c.phone, c.email, a.created_at, a.orders_count,
                   a.marketing_consent_at, a.marketing_opted_out_at, a.status, a.last_seen_at,
                   {BrandedMessaging.PushTokenEligibleSql("a.user_id")} as push_reachable,
                   (c.phone is not null and a.marketing_opted_out_at is null
                     and not exists (
                         select 1 from public.messaging_suppressions s
                         where s.organization_id = @org and s.phone_e164 = c.phone
                     )) as whatsapp_reachable,
                   count(*) over()::int as total
            from public.app_accounts a
            join public.shiso_customers c on c.user_id = a.user_id
            where a.app_id = @scope
            {filter}
            {searchSql}
            order by a.created_at desc
            offset @offset limit @take
            """, connection);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        cmd.Parameters.AddWithValue("stale_days", BrandedMessaging.TokenStaleDays);
        cmd.Parameters.AddWithValue("platforms", BrandedMessaging.PushPlatforms);
        cmd.Parameters.AddWithValue("offset", offset);
        cmd.Parameters.AddWithValue("take", take);
        if (!string.IsNullOrWhiteSpace(search))
        {
            cmd.Parameters.AddWithValue("q", "%" + search.Trim() + "%");
        }

        var rows = new List<object>();
        var total = 0;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            total = reader.GetInt32(reader.GetOrdinal("total"));
            rows.Add(new
            {
                userId = reader.GetGuid(0),
                name = reader.IsDBNull(1) ? null : reader.GetString(1),
                phone = reader.IsDBNull(2) ? null : reader.GetString(2),
                email = reader.IsDBNull(3) ? null : reader.GetString(3),
                joinedAt = reader.GetDateTime(4),
                ordersCount = reader.GetInt32(5),
                marketingConsentAt = reader.IsDBNull(6) ? (DateTime?)null : reader.GetDateTime(6),
                marketingOptedOutAt = reader.IsDBNull(7) ? (DateTime?)null : reader.GetDateTime(7),
                status = reader.GetString(8),
                lastSeenAt = reader.IsDBNull(9) ? (DateTime?)null : reader.GetDateTime(9),
                pushReachable = reader.GetBoolean(10),
                whatsappReachable = reader.GetBoolean(11),
            });
        }

        return Results.Ok(new { items = rows, total, page = (offset / take) + 1, pageSize = take });
    }

    private static async Task<IResult> ExportCsv(
        [FromQuery] string? segment,
        [FromQuery] string? search,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await BrandedMessaging.IsActiveAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false))
        {
            return BrandedMessaging.NotActive();
        }

        var seg = string.IsNullOrWhiteSpace(segment) ? "all" : segment.Trim();
        if (!Segments.Contains(seg))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["segment"] = ["Must be all, no_order, unreachable, or marketing_opted_in."],
            });
        }

        var scope = BrandedMessaging.AppScope(tenant.FarmId.Value);
        var filter = SegmentFilterSql(seg);
        var searchSql = string.IsNullOrWhiteSpace(search)
            ? ""
            : " and (c.name ilike @q or c.phone ilike @q or coalesce(c.email, '') ilike @q)";

        await using var cmd = new NpgsqlCommand($"""
            select c.name, c.phone, c.email, a.created_at, a.orders_count, a.status,
                   a.marketing_consent_at, a.marketing_opted_out_at
            from public.app_accounts a
            join public.shiso_customers c on c.user_id = a.user_id
            where a.app_id = @scope
            {filter}
            {searchSql}
            order by a.created_at desc
            limit {BrandedMessaging.MaxRecipientsPerCampaign}
            """, connection);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        cmd.Parameters.AddWithValue("stale_days", BrandedMessaging.TokenStaleDays);
        cmd.Parameters.AddWithValue("platforms", BrandedMessaging.PushPlatforms);
        if (!string.IsNullOrWhiteSpace(search))
        {
            cmd.Parameters.AddWithValue("q", "%" + search.Trim() + "%");
        }

        var sb = new StringBuilder();
        sb.AppendLine("name,phone,email,joined_at,orders_count,status,marketing_consent_at,marketing_opted_out_at");
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            sb.Append(Csv(reader.IsDBNull(0) ? null : reader.GetString(0))).Append(',');
            sb.Append(Csv(reader.IsDBNull(1) ? null : reader.GetString(1))).Append(',');
            sb.Append(Csv(reader.IsDBNull(2) ? null : reader.GetString(2))).Append(',');
            sb.Append(Csv(reader.GetDateTime(3).ToString("O", CultureInfo.InvariantCulture))).Append(',');
            sb.Append(reader.GetInt32(4)).Append(',');
            sb.Append(Csv(reader.GetString(5))).Append(',');
            sb.Append(Csv(reader.IsDBNull(6) ? null : reader.GetDateTime(6).ToString("O", CultureInfo.InvariantCulture))).Append(',');
            sb.AppendLine(Csv(reader.IsDBNull(7) ? null : reader.GetDateTime(7).ToString("O", CultureInfo.InvariantCulture)));
        }

        return Results.File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", "branded-customers.csv");
    }

    private static async Task<IResult> GetCustomer(
        Guid userId,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await BrandedMessaging.IsActiveAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false))
        {
            return BrandedMessaging.NotActive();
        }

        var scope = BrandedMessaging.AppScope(tenant.FarmId.Value);
        await using var cmd = new NpgsqlCommand("""
            select a.user_id, c.name, c.phone, c.email, a.created_at, a.orders_count,
                   a.marketing_consent_at, a.marketing_consent_source, a.marketing_opted_out_at,
                   a.status, a.last_seen_at, a.source,
                   (select count(*)::int from public.app_device_tokens t
                    where t.user_id = a.user_id and t.app_scope = @scope and t.invalidated_at is null) as token_count
            from public.app_accounts a
            join public.shiso_customers c on c.user_id = a.user_id
            where a.app_id = @scope and a.user_id = @user
            """, connection);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("user", userId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return Results.NotFound();
        }

        return Results.Ok(new
        {
            userId = reader.GetGuid(0),
            name = reader.IsDBNull(1) ? null : reader.GetString(1),
            phone = reader.IsDBNull(2) ? null : reader.GetString(2),
            email = reader.IsDBNull(3) ? null : reader.GetString(3),
            joinedAt = reader.GetDateTime(4),
            ordersCount = reader.GetInt32(5),
            marketingConsentAt = reader.IsDBNull(6) ? (DateTime?)null : reader.GetDateTime(6),
            marketingConsentSource = reader.IsDBNull(7) ? null : reader.GetString(7),
            marketingOptedOutAt = reader.IsDBNull(8) ? (DateTime?)null : reader.GetDateTime(8),
            status = reader.GetString(9),
            lastSeenAt = reader.IsDBNull(10) ? (DateTime?)null : reader.GetDateTime(10),
            source = reader.IsDBNull(11) ? null : reader.GetString(11),
            tokenCount = reader.GetInt32(12),
        });
    }

    private static async Task<IResult> PatchCustomer(
        Guid userId,
        [FromBody] PatchMessagingCustomerRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await BrandedMessaging.IsActiveAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false))
        {
            return BrandedMessaging.NotActive();
        }

        var scope = BrandedMessaging.AppScope(tenant.FarmId.Value);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        if (request.OptOutMarketing == true)
        {
            await using (var opt = new NpgsqlCommand("""
                update public.app_accounts
                set marketing_opted_out_at = coalesce(marketing_opted_out_at, now())
                where app_id = @scope and user_id = @user
                """, connection, tx))
            {
                opt.Parameters.AddWithValue("scope", scope);
                opt.Parameters.AddWithValue("user", userId);
                if (await opt.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                {
                    return Results.NotFound();
                }
            }

            await using var phoneCmd = new NpgsqlCommand(
                "select phone from public.shiso_customers where user_id = @user", connection, tx);
            phoneCmd.Parameters.AddWithValue("user", userId);
            var phone = await phoneCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            if (!string.IsNullOrWhiteSpace(phone))
            {
                await using var suppress = new NpgsqlCommand("""
                    insert into public.messaging_suppressions (organization_id, phone_e164, reason)
                    values (@org, @phone, 'panel')
                    on conflict (organization_id, phone_e164) do nothing
                    """, connection, tx);
                suppress.Parameters.AddWithValue("org", tenant.FarmId.Value);
                suppress.Parameters.AddWithValue("phone", phone);
                await suppress.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (request.GrantMarketingConsent == true)
        {
            await using var grant = new NpgsqlCommand("""
                update public.app_accounts
                set marketing_consent_at = coalesce(marketing_consent_at, now()),
                    marketing_consent_source = coalesce(marketing_consent_source, 'manual'),
                    marketing_opted_out_at = null
                where app_id = @scope and user_id = @user
                """, connection, tx);
            grant.Parameters.AddWithValue("scope", scope);
            grant.Parameters.AddWithValue("user", userId);
            if (await grant.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return Results.NotFound();
            }
        }

        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            var status = request.Status.Trim();
            if (status is not ("prospect" or "active" or "lapsed" or "blocked"))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["status"] = ["Must be prospect, active, lapsed, or blocked."],
                });
            }

            await using var st = new NpgsqlCommand("""
                update public.app_accounts set status = @status
                where app_id = @scope and user_id = @user
                """, connection, tx);
            st.Parameters.AddWithValue("status", status);
            st.Parameters.AddWithValue("scope", scope);
            st.Parameters.AddWithValue("user", userId);
            if (await st.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return Results.NotFound();
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static string SegmentFilterSql(string segment) => segment switch
    {
        "no_order" => " and a.orders_count = 0",
        "unreachable" => $"""
             and not {BrandedMessaging.PushTokenEligibleSql("a.user_id")}
             and (
                 c.phone is null
                 or a.marketing_opted_out_at is not null
                 or exists (
                     select 1 from public.messaging_suppressions s
                     where s.organization_id = @org and s.phone_e164 = c.phone
                 )
             )
            """,
        "marketing_opted_in" => " and a.marketing_consent_at is not null and a.marketing_opted_out_at is null",
        _ => "",
    };

    private static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        if (value.Contains('"') || value.Contains(',') || value.Contains('\n'))
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        return value;
    }
}

public sealed record PatchMessagingCustomerRequest(
    bool? OptOutMarketing,
    bool? GrantMarketingConsent,
    string? Status);
