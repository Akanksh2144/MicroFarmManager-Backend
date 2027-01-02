using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Messaging;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Create, preview, send, and report branded-app messaging campaigns.</summary>
public static class MessagingCampaignEndpoints
{
    private static readonly HashSet<string> Segments =
        ["all", "no_order", "unreachable", "marketing_opted_in"];

    public static IEndpointRouteBuilder MapMessagingCampaignEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/messaging/campaigns")
            .RequireAuthorization()
            .RequireActiveMember();

        group.MapGet("/", List).RequirePermission("customers:view");
        group.MapPost("/", Create).RequirePermission("customers:message", "organization:manage");
        group.MapGet("/{id:guid}", Get).RequirePermission("customers:view");
        group.MapPost("/{id:guid}/preview", Preview).RequirePermission("customers:view");
        group.MapPost("/{id:guid}/send", Send).RequirePermission("customers:message", "organization:manage");
        group.MapGet("/{id:guid}/recipients", Recipients).RequirePermission("customers:view");
        group.MapPost("/{id:guid}/retry-failed", RetryFailed).RequirePermission("customers:message", "organization:manage");

        return app;
    }

    private static async Task<bool> ActiveAsync(NpgsqlConnection connection, Guid orgId, CancellationToken ct) =>
        await BrandedMessaging.IsActiveAsync(connection, orgId, ct).ConfigureAwait(false);

    /// <summary>403 when the channel needs an approved branded app and the farm does not have one.</summary>
    private static async Task<IResult?> RequireBrandedForChannelAsync(
        NpgsqlConnection connection,
        Guid orgId,
        string? channelMode,
        CancellationToken ct)
    {
        if (!BrandedMessaging.ChannelRequiresBrandedApp(channelMode))
        {
            return null;
        }

        return await ActiveAsync(connection, orgId, ct).ConfigureAwait(false)
            ? null
            : BrandedMessaging.NotActive();
    }

    private static async Task<IResult> List(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var brandedActive = await ActiveAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false);
        // Without a live branded app, only WhatsApp campaign history is available.
        var channelFilter = brandedActive ? "" : "and c.channel_mode = 'whatsapp'";

        await using var cmd = new NpgsqlCommand(
            $$"""
            select c.id, c.name, c.channel_mode, c.status, c.total_recipients, c.sent_count, c.delivered_count,
                   c.failed_count, c.skipped_count, c.created_at, c.started_at, c.completed_at,
                   c.push_title, c.push_body,
                   coalesce((
                       select jsonb_object_agg(s.skip_reason, s.n)
                       from (
                           select r.skip_reason, count(*)::int as n
                           from public.messaging_campaign_recipients r
                           where r.campaign_id = c.id
                             and r.state = 'skipped'
                             and r.skip_reason is not null
                           group by r.skip_reason
                       ) s
                   ), '{}'::jsonb)::text
            from public.messaging_campaigns c
            where c.organization_id = @org and c.reaches = 'app_users'
            {{channelFilter}}
            order by c.created_at desc
            limit 100
            """,
            connection);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        var rows = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new
            {
                id = reader.GetGuid(0),
                name = reader.GetString(1),
                channelMode = reader.GetString(2),
                status = reader.GetString(3),
                totalRecipients = reader.GetInt32(4),
                sentCount = reader.GetInt32(5),
                deliveredCount = reader.GetInt32(6),
                failedCount = reader.GetInt32(7),
                skippedCount = reader.GetInt32(8),
                createdAt = reader.GetDateTime(9),
                startedAt = reader.IsDBNull(10) ? (DateTime?)null : reader.GetDateTime(10),
                completedAt = reader.IsDBNull(11) ? (DateTime?)null : reader.GetDateTime(11),
                pushTitle = reader.IsDBNull(12) ? null : reader.GetString(12),
                pushBody = reader.IsDBNull(13) ? null : reader.GetString(13),
                skipReasons = reader.IsDBNull(14)
                    ? new Dictionary<string, int>()
                    : JsonSerializer.Deserialize<Dictionary<string, int>>(reader.GetString(14))
                      ?? new Dictionary<string, int>(),
            });
        }

        return Results.Ok(rows);
    }

    private static async Task<IResult> Create(
        [FromBody] CreateMessagingCampaignRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var channel = request.ChannelMode?.Trim().ToLowerInvariant() ?? "";
        if (channel is not ("push" or "whatsapp" or "both"))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["channelMode"] = ["Must be push, whatsapp, or both."],
            });
        }

        if (await RequireBrandedForChannelAsync(connection, tenant.FarmId.Value, channel, cancellationToken)
                .ConfigureAwait(false) is { } blocked)
        {
            return blocked;
        }

        var name = string.IsNullOrWhiteSpace(request.Name)
            ? $"Campaign {DateTime.UtcNow:yyyy-MM-dd HH:mm}"
            : request.Name.Trim();
        var segment = string.IsNullOrWhiteSpace(request.Segment) ? "all" : request.Segment.Trim();
        if (!Segments.Contains(segment))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["segment"] = ["Must be all, no_order, unreachable, or marketing_opted_in."],
            });
        }

        Guid[]? customerIds = null;
        if (request.CustomerIds is not null)
        {
            customerIds = request.CustomerIds.Where(x => x != Guid.Empty).Distinct().ToArray();
            if (customerIds.Length == 0 || customerIds.Length > BrandedMessaging.MaxRecipientsPerCampaign)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["customerIds"] = [$"Select between 1 and {BrandedMessaging.MaxRecipientsPerCampaign} customers."],
                });
            }
        }

        if (channel is "push" or "both" && string.IsNullOrWhiteSpace(request.PushBody))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["pushBody"] = ["Push body is required."],
            });
        }

        Guid? actor = OrganizationAuthorization.CallerId(user);
        // Customer selection from the Customers table wins over segment/search.
        var filterJson = customerIds is not null
            ? JsonSerializer.Serialize(new { customerIds })
            : JsonSerializer.Serialize(new { segment, search = request.Search });
        await using var cmd = new NpgsqlCommand("""
            insert into public.messaging_campaigns (
                organization_id, name, created_by, channel_mode, audience_filter_json,
                push_title, push_body, push_image_url, push_deeplink,
                template_id, template_variables_json, quiet_hours_override)
            values (
                @org, @name, @actor, @channel, @filter::jsonb,
                @push_title, @push_body, @push_image, @push_deeplink,
                @template_id, @template_vars::jsonb, @quiet_override)
            returning id
            """, connection);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("actor", (object?)actor ?? DBNull.Value);
        cmd.Parameters.AddWithValue("channel", channel);
        cmd.Parameters.AddWithValue("filter", filterJson);
        cmd.Parameters.AddWithValue("push_title", (object?)request.PushTitle?.Trim() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("push_body", (object?)request.PushBody?.Trim() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("push_image", (object?)request.PushImageUrl?.Trim() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("push_deeplink", (object?)request.PushDeeplink?.Trim() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("template_id", (object?)request.TemplateId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(
            "template_vars",
            request.TemplateVariables is null
                ? DBNull.Value
                : JsonSerializer.Serialize(request.TemplateVariables));
        cmd.Parameters.AddWithValue("quiet_override", request.QuietHoursOverride == true);
        var id = (Guid)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        return Results.Created($"/api/v1/messaging/campaigns/{id}", new { id });
    }

    private static async Task<IResult> Get(
        Guid id,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = new NpgsqlCommand("""
            select id, name, channel_mode, status, audience_filter_json::text,
                   push_title, push_body, push_deeplink, template_id,
                   total_recipients, sent_count, delivered_count, failed_count, skipped_count,
                   created_at, started_at, completed_at, quiet_hours_override
            from public.messaging_campaigns
            where id = @id and organization_id = @org and reaches = 'app_users'
            """, connection);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        Guid campaignId;
        string name;
        string channelMode;
        string status;
        string audienceFilterJson;
        string? pushTitle;
        string? pushBody;
        string? pushDeeplink;
        Guid? templateId;
        int totalRecipients;
        int sentCount;
        int deliveredCount;
        int failedCount;
        int skippedCount;
        DateTime createdAt;
        DateTime? startedAt;
        DateTime? completedAt;
        bool quietHoursOverride;
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Results.NotFound();
            }

            campaignId = reader.GetGuid(0);
            name = reader.GetString(1);
            channelMode = reader.GetString(2);
            status = reader.GetString(3);
            audienceFilterJson = reader.GetString(4);
            pushTitle = reader.IsDBNull(5) ? null : reader.GetString(5);
            pushBody = reader.IsDBNull(6) ? null : reader.GetString(6);
            pushDeeplink = reader.IsDBNull(7) ? null : reader.GetString(7);
            templateId = reader.IsDBNull(8) ? null : reader.GetGuid(8);
            totalRecipients = reader.GetInt32(9);
            sentCount = reader.GetInt32(10);
            deliveredCount = reader.GetInt32(11);
            failedCount = reader.GetInt32(12);
            skippedCount = reader.GetInt32(13);
            createdAt = reader.GetDateTime(14);
            startedAt = reader.IsDBNull(15) ? null : reader.GetDateTime(15);
            completedAt = reader.IsDBNull(16) ? null : reader.GetDateTime(16);
            quietHoursOverride = reader.GetBoolean(17);
        }

        if (await RequireBrandedForChannelAsync(connection, tenant.FarmId.Value, channelMode, cancellationToken)
                .ConfigureAwait(false) is { } blocked)
        {
            return blocked;
        }

        return Results.Ok(new
        {
            id = campaignId,
            name,
            channelMode,
            status,
            audienceFilterJson,
            pushTitle,
            pushBody,
            pushDeeplink,
            templateId,
            totalRecipients,
            sentCount,
            deliveredCount,
            failedCount,
            skippedCount,
            createdAt,
            startedAt,
            completedAt,
            quietHoursOverride,
        });
    }

    private static async Task<IResult> Preview(
        Guid id,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var campaign = await LoadCampaignAsync(connection, tenant.FarmId.Value, id, cancellationToken).ConfigureAwait(false);
        if (campaign is null)
        {
            return Results.NotFound();
        }

        if (await RequireBrandedForChannelAsync(connection, tenant.FarmId.Value, campaign.ChannelMode, cancellationToken)
                .ConfigureAwait(false) is { } blocked)
        {
            return blocked;
        }

        var counts = await CountAudienceAsync(
                connection,
                tenant.FarmId.Value,
                campaign,
                BrandedMessaging.PushPlatforms,
                cancellationToken)
            .ConfigureAwait(false);
        var tier = await LoadWhatsAppTierAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false);
        var used = await CountWhatsAppUniqueLast24hAsync(connection, tenant.FarmId.Value, cancellationToken)
            .ConfigureAwait(false);
        var tierLimit = BrandedMessaging.ParseTierLimit(tier);
        var remaining = Math.Max(0, tierLimit == int.MaxValue ? int.MaxValue : tierLimit - used);
        var wouldExceed = campaign.ChannelMode is "whatsapp" or "both"
            && counts.WhatsApp > remaining;

        // quietHoursBlocked / farmLocalHour kept on the payload for older clients; no send window.
        return Results.Ok(new
        {
            total = counts.Total,
            push = counts.Push,
            whatsapp = counts.WhatsApp,
            unreachable = counts.Unreachable,
            exceedsRecipientCap = counts.Total > BrandedMessaging.MaxRecipientsPerCampaign,
            recipientCap = BrandedMessaging.MaxRecipientsPerCampaign,
            whatsappTier = tier,
            whatsappTierLimit = tierLimit == int.MaxValue ? null : (int?)tierLimit,
            whatsappUsedLast24h = used,
            whatsappRemaining = remaining == int.MaxValue ? null : (int?)remaining,
            whatsappWouldExceedTier = wouldExceed,
            quietHoursBlocked = false,
            farmLocalHour = 0,
        });
    }

    private static async Task<IResult> Send(
        Guid id,
        [FromBody] SendMessagingCampaignRequest? request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var campaign = await LoadCampaignAsync(connection, tenant.FarmId.Value, id, cancellationToken, tx)
            .ConfigureAwait(false);
        if (campaign is null)
        {
            return Results.NotFound();
        }

        if (await RequireBrandedForChannelAsync(connection, tenant.FarmId.Value, campaign.ChannelMode, cancellationToken)
                .ConfigureAwait(false) is { } blocked)
        {
            return blocked;
        }

        if (campaign.Status is not "draft" and not "failed")
        {
            return Results.Conflict(new { error = "Only draft or failed campaigns can be sent." });
        }

        var counts = await CountAudienceAsync(
                connection,
                tenant.FarmId.Value,
                campaign,
                BrandedMessaging.PushPlatforms,
                cancellationToken,
                tx)
            .ConfigureAwait(false);
        if (counts.Total > BrandedMessaging.MaxRecipientsPerCampaign)
        {
            return Results.Json(
                new
                {
                    error = $"Campaign exceeds the {BrandedMessaging.MaxRecipientsPerCampaign} recipient cap.",
                    total = counts.Total,
                },
                statusCode: StatusCodes.Status409Conflict);
        }

        if (campaign.ChannelMode is "whatsapp" or "both")
        {
            var tier = await LoadWhatsAppTierAsync(connection, tenant.FarmId.Value, cancellationToken, tx)
                .ConfigureAwait(false);
            var used = await CountWhatsAppUniqueLast24hAsync(connection, tenant.FarmId.Value, cancellationToken, tx)
                .ConfigureAwait(false);
            var limit = BrandedMessaging.ParseTierLimit(tier);
            var remaining = limit == int.MaxValue ? int.MaxValue : Math.Max(0, limit - used);
            if (counts.WhatsApp > remaining)
            {
                return Results.Json(
                    new
                    {
                        error = $"Your WhatsApp tier allows {limit} unique customers per 24h. This campaign has {counts.WhatsApp}.",
                        tierLimit = limit,
                        usedLast24h = used,
                        campaignWhatsApp = counts.WhatsApp,
                    },
                    statusCode: StatusCodes.Status409Conflict);
            }
        }

        var scope = BrandedMessaging.AppScope(tenant.FarmId.Value);
        var users = await ListAudienceUserIdsAsync(connection, tenant.FarmId.Value, campaign, cancellationToken, tx)
            .ConfigureAwait(false);

        foreach (var userId in users)
        {
            if (campaign.ChannelMode is "push" or "both")
            {
                await InsertRecipientAsync(connection, tx, id, tenant.FarmId.Value, userId, "push", cancellationToken)
                    .ConfigureAwait(false);
            }

            if (campaign.ChannelMode is "whatsapp" or "both")
            {
                await InsertRecipientAsync(connection, tx, id, tenant.FarmId.Value, userId, "whatsapp", cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await using var upd = new NpgsqlCommand("""
            update public.messaging_campaigns
            set status = 'sending',
                started_at = now(),
                total_recipients = (select count(*)::int from public.messaging_campaign_recipients where campaign_id = @id)
            where id = @id and organization_id = @org
            """, connection, tx);
        upd.Parameters.AddWithValue("id", id);
        upd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        await upd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Materialise addresses and skip ineligible at send time.
        await ApplySendTimeGuardsAsync(
                connection,
                tx,
                id,
                tenant.FarmId.Value,
                scope,
                BrandedMessaging.PushPlatforms,
                cancellationToken)
            .ConfigureAwait(false);

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return Results.Accepted($"/api/v1/messaging/campaigns/{id}", new { id, status = "sending" });
    }

    private static async Task<IResult> Recipients(
        Guid id,
        [FromQuery] string? state,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var campaign = await LoadCampaignAsync(connection, tenant.FarmId.Value, id, cancellationToken)
            .ConfigureAwait(false);
        if (campaign is null)
        {
            return Results.NotFound();
        }

        if (await RequireBrandedForChannelAsync(connection, tenant.FarmId.Value, campaign.ChannelMode, cancellationToken)
                .ConfigureAwait(false) is { } blocked)
        {
            return blocked;
        }

        var stateFilter = string.IsNullOrWhiteSpace(state) ? "" : " and r.state = @state";
        await using var cmd = new NpgsqlCommand($"""
            select r.id, r.user_id, c.name, c.phone, r.channel, r.state, r.skip_reason,
                   r.error_code, r.error_message, r.sent_at, r.delivered_at
            from public.messaging_campaign_recipients r
            join public.shiso_customers c on c.user_id = r.user_id
            where r.campaign_id = @id and r.organization_id = @org
            {stateFilter}
            order by r.queued_at
            limit 500
            """, connection);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        if (!string.IsNullOrWhiteSpace(state))
        {
            cmd.Parameters.AddWithValue("state", state.Trim());
        }

        var rows = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new
            {
                id = reader.GetGuid(0),
                userId = reader.GetGuid(1),
                name = reader.IsDBNull(2) ? null : reader.GetString(2),
                phone = reader.IsDBNull(3) ? null : reader.GetString(3),
                channel = reader.GetString(4),
                state = reader.GetString(5),
                skipReason = reader.IsDBNull(6) ? null : reader.GetString(6),
                errorCode = reader.IsDBNull(7) ? null : reader.GetString(7),
                errorMessage = reader.IsDBNull(8) ? null : reader.GetString(8),
                sentAt = reader.IsDBNull(9) ? (DateTime?)null : reader.GetDateTime(9),
                deliveredAt = reader.IsDBNull(10) ? (DateTime?)null : reader.GetDateTime(10),
            });
        }

        return Results.Ok(rows);
    }

    private static async Task<IResult> RetryFailed(
        Guid id,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var campaign = await LoadCampaignAsync(connection, tenant.FarmId.Value, id, cancellationToken)
            .ConfigureAwait(false);
        if (campaign is null)
        {
            return Results.NotFound();
        }

        if (await RequireBrandedForChannelAsync(connection, tenant.FarmId.Value, campaign.ChannelMode, cancellationToken)
                .ConfigureAwait(false) is { } blocked)
        {
            return blocked;
        }

        await using var cmd = new NpgsqlCommand("""
            update public.messaging_campaign_recipients
            set state = 'queued',
                skip_reason = null,
                error_code = null,
                error_message = null,
                claimed_until = null,
                sending_at = null
            where campaign_id = @id
              and organization_id = @org
              and state = 'failed';

            update public.messaging_campaigns
            set status = 'sending', completed_at = null
            where id = @id and organization_id = @org
              and exists (
                  select 1 from public.messaging_campaign_recipients
                  where campaign_id = @id and state = 'queued'
              )
            """, connection);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return Results.Accepted($"/api/v1/messaging/campaigns/{id}", new { id });
    }

    private static async Task InsertRecipientAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        Guid campaignId,
        Guid orgId,
        Guid userId,
        string channel,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            insert into public.messaging_campaign_recipients (
                campaign_id, organization_id, user_id, channel, state)
            values (@campaign, @org, @user, @channel, 'queued')
            on conflict (campaign_id, user_id, channel) do nothing
            """, connection, tx);
        cmd.Parameters.AddWithValue("campaign", campaignId);
        cmd.Parameters.AddWithValue("org", orgId);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("channel", channel);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySendTimeGuardsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        Guid campaignId,
        Guid orgId,
        string scope,
        string[] pushPlatforms,
        CancellationToken cancellationToken)
    {
        // One address keeps the row queued. The worker sends to every live token.
        await using (var push = new NpgsqlCommand("""
            update public.messaging_campaign_recipients r
            set resolved_address = t.token
            from (
                select distinct on (t.user_id) t.user_id, t.token
                from public.app_device_tokens t
                join public.app_accounts consent
                  on consent.user_id = t.user_id and consent.app_id = t.app_scope
                where t.app_scope = @scope
                  and t.platform = any(@platforms)
                  and t.invalidated_at is null
                  and t.permission = 'granted'
                  and t.last_seen_at >= now() - make_interval(days => @stale_days)
                  and consent.marketing_consent_at is not null
                  and consent.marketing_opted_out_at is null
                order by t.user_id, t.last_seen_at desc
            ) t
            where r.campaign_id = @campaign
              and r.channel = 'push'
              and r.state = 'queued'
              and t.user_id = r.user_id
            """, connection, tx))
        {
            push.Parameters.AddWithValue("campaign", campaignId);
            push.Parameters.AddWithValue("scope", scope);
            push.Parameters.AddWithValue("platforms", pushPlatforms);
            push.Parameters.AddWithValue("stale_days", BrandedMessaging.TokenStaleDays);
            await push.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var skipPush = new NpgsqlCommand("""
            update public.messaging_campaign_recipients r
            set state = 'skipped',
                skip_reason = case
                    when exists (
                        select 1 from public.app_device_tokens t
                        where t.user_id = r.user_id and t.app_scope = @scope
                          and t.invalidated_at is not null and t.invalid_reason = 'account_deleted'
                    ) and not exists (
                        select 1 from public.app_device_tokens t
                        where t.user_id = r.user_id and t.app_scope = @scope
                          and t.invalidated_at is null and t.permission = 'granted'
                    ) then 'account_deleted'
                    when not exists (
                        select 1 from public.app_accounts a
                        where a.user_id = r.user_id and a.app_id = @scope
                          and a.marketing_consent_at is not null
                          and a.marketing_opted_out_at is null
                    ) then 'no_consent'
                    when exists (
                        select 1 from public.app_device_tokens t
                        where t.user_id = r.user_id and t.app_scope = @scope
                          and t.invalidated_at is not null and t.invalid_reason = 'logged_out'
                    ) and not exists (
                        select 1 from public.app_device_tokens t
                        where t.user_id = r.user_id and t.app_scope = @scope
                          and t.invalidated_at is null and t.permission = 'granted'
                    ) then 'logged_out'
                    when exists (
                        select 1 from public.app_device_tokens t
                        where t.user_id = r.user_id and t.app_scope = @scope
                          and t.invalidated_at is null and t.permission = 'denied'
                    ) then 'permission_denied'
                    when exists (
                        select 1 from public.app_device_tokens t
                        where t.user_id = r.user_id and t.app_scope = @scope
                          and t.invalidated_at is null and t.permission = 'granted'
                          and t.last_seen_at < now() - make_interval(days => @stale_days)
                    ) then 'stale'
                    else 'no_token'
                end
            where r.campaign_id = @campaign and r.channel = 'push' and r.state = 'queued'
              and r.resolved_address is null
            """, connection, tx))
        {
            skipPush.Parameters.AddWithValue("campaign", campaignId);
            skipPush.Parameters.AddWithValue("scope", scope);
            skipPush.Parameters.AddWithValue("stale_days", BrandedMessaging.TokenStaleDays);
            await skipPush.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // WhatsApp: phone + consent + suppression.
        // Consent may come from the branded app or Shiso (Shiso customers: WhatsApp yes, push no).
        await using (var wa = new NpgsqlCommand($"""
            update public.messaging_campaign_recipients r
            set resolved_address = c.phone
            from public.shiso_customers c
            where r.campaign_id = @campaign
              and r.channel = 'whatsapp'
              and r.state = 'queued'
              and c.user_id = r.user_id
              and c.phone is not null
              and {BrandedMessaging.WhatsAppConsentSql("c.user_id")}
              and not exists (
                  select 1 from public.messaging_suppressions s
                  where s.organization_id = @org and s.phone_e164 = c.phone
              )
            """, connection, tx))
        {
            wa.Parameters.AddWithValue("campaign", campaignId);
            wa.Parameters.AddWithValue("scope", scope);
            wa.Parameters.AddWithValue("org", orgId);
            await wa.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var skipWa = new NpgsqlCommand("""
            update public.messaging_campaign_recipients r
            set state = 'skipped',
                skip_reason = case
                    when exists (
                        select 1 from public.shiso_customers c
                        join public.messaging_suppressions s
                          on s.organization_id = @org and s.phone_e164 = c.phone
                        where c.user_id = r.user_id
                    ) or exists (
                        select 1 from public.app_accounts a
                        where a.user_id = r.user_id and a.app_id in (@scope, 'shiso')
                          and a.marketing_opted_out_at is not null
                    ) then 'opted_out'
                    when not exists (
                        select 1 from public.app_accounts a
                        where a.user_id = r.user_id and a.app_id in (@scope, 'shiso')
                          and a.marketing_consent_at is not null
                    ) then 'no_consent'
                    when not exists (
                        select 1 from public.shiso_customers c
                        where c.user_id = r.user_id and c.phone is not null
                    ) then 'invalid_phone'
                    else 'no_whatsapp_connection'
                end
            where r.campaign_id = @campaign and r.channel = 'whatsapp' and r.state = 'queued'
              and r.resolved_address is null
            """, connection, tx))
        {
            skipWa.Parameters.AddWithValue("campaign", campaignId);
            skipWa.Parameters.AddWithValue("scope", scope);
            skipWa.Parameters.AddWithValue("org", orgId);
            await skipWa.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var counts = new NpgsqlCommand("""
            update public.messaging_campaigns c
            set skipped_count = (
                    select count(*)::int from public.messaging_campaign_recipients
                    where campaign_id = c.id and state = 'skipped'),
                total_recipients = (
                    select count(*)::int from public.messaging_campaign_recipients
                    where campaign_id = c.id)
            where c.id = @campaign
            """, connection, tx);
        counts.Parameters.AddWithValue("campaign", campaignId);
        await counts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<CampaignRow?> LoadCampaignAsync(
        NpgsqlConnection connection,
        Guid orgId,
        Guid id,
        CancellationToken cancellationToken,
        NpgsqlTransaction? tx = null)
    {
        await using var cmd = new NpgsqlCommand("""
            select id, channel_mode, status, audience_filter_json::text, quiet_hours_override,
                   push_title, push_body, push_deeplink, template_id, template_variables_json::text
            from public.messaging_campaigns
            where id = @id and organization_id = @org and reaches = 'app_users'
            """, connection, tx);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org", orgId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var filter = JsonDocument.Parse(reader.GetString(3));
        var segment = filter.RootElement.TryGetProperty("segment", out var seg)
            ? seg.GetString() ?? "all"
            : "all";
        var search = filter.RootElement.TryGetProperty("search", out var s) ? s.GetString() : null;
        Guid[]? customerIds = null;
        if (filter.RootElement.TryGetProperty("customerIds", out var ids) && ids.ValueKind == JsonValueKind.Array)
        {
            customerIds = ids.EnumerateArray()
                .Select(x => x.TryGetGuid(out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty)
                .ToArray();
        }

        return new CampaignRow(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            segment,
            search,
            reader.GetBoolean(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetGuid(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            customerIds);
    }

    private static async Task<(int Total, int Push, int WhatsApp, int Unreachable)> CountAudienceAsync(
        NpgsqlConnection connection,
        Guid orgId,
        CampaignRow campaign,
        string[] pushPlatforms,
        CancellationToken cancellationToken,
        NpgsqlTransaction? tx = null)
    {
        var users = await ListAudienceUserIdsAsync(connection, orgId, campaign, cancellationToken, tx)
            .ConfigureAwait(false);
        var scope = BrandedMessaging.AppScope(orgId);
        var push = 0;
        var wa = 0;
        foreach (var userId in users)
        {
            await using var p = new NpgsqlCommand($"""
                select {BrandedMessaging.PushTokenEligibleSql("@user")},
                exists (
                    select 1
                    from public.shiso_customers c
                    where c.user_id = @user
                      and c.phone is not null
                      and {BrandedMessaging.WhatsAppConsentSql("c.user_id")}
                      and not exists (
                          select 1 from public.messaging_suppressions s
                          where s.organization_id = @org and s.phone_e164 = c.phone
                      )
                )
                """, connection, tx);
            p.Parameters.AddWithValue("user", userId);
            p.Parameters.AddWithValue("scope", scope);
            p.Parameters.AddWithValue("org", orgId);
            p.Parameters.AddWithValue("platforms", pushPlatforms);
            p.Parameters.AddWithValue("stale_days", BrandedMessaging.TokenStaleDays);
            await using var reader = await p.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var hasPush = reader.GetBoolean(0);
            var hasWa = reader.GetBoolean(1);
            if (hasPush)
            {
                push++;
            }

            if (hasWa)
            {
                wa++;
            }
        }

        var unreachable = campaign.ChannelMode switch
        {
            "push" => Math.Max(0, users.Count - push),
            "whatsapp" => Math.Max(0, users.Count - wa),
            _ => Math.Max(0, users.Count - Math.Max(push, wa)),
        };

        return (users.Count, push, wa, unreachable);
    }

    private static async Task<List<Guid>> ListAudienceUserIdsAsync(
        NpgsqlConnection connection,
        Guid orgId,
        CampaignRow campaign,
        CancellationToken cancellationToken,
        NpgsqlTransaction? tx = null)
    {
        var scope = BrandedMessaging.AppScope(orgId);
        if (campaign.CustomerIds is not null)
        {
            // Selected rows of the unified Customers table: every app user linked to one of
            // these farm customers (branded app or Shiso).
            await using var byCustomer = new NpgsqlCommand($"""
                select distinct l.user_id
                from public.app_customer_farm_links l
                join public.customers cu on cu.id = l.customer_id and cu.organization_id = l.organization_id
                where l.organization_id = @org
                  and l.customer_id = any(@customer_ids)
                  and cu.is_active
                limit {BrandedMessaging.MaxRecipientsPerCampaign + 1}
                """, connection, tx);
            byCustomer.Parameters.AddWithValue("org", orgId);
            byCustomer.Parameters.AddWithValue("customer_ids", campaign.CustomerIds);
            var selected = new List<Guid>();
            await using (var r = await byCustomer.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    selected.Add(r.GetGuid(0));
                }
            }

            return selected;
        }

        var filter = campaign.Segment switch
        {
            "no_order" => " and a.orders_count = 0",
            "marketing_opted_in" => " and a.marketing_consent_at is not null and a.marketing_opted_out_at is null",
            "unreachable" => $"""
                 and not {BrandedMessaging.PushTokenEligibleSql("a.user_id")}
                 and (
                     c.phone is null or a.marketing_opted_out_at is not null
                     or exists (
                         select 1 from public.messaging_suppressions s
                         where s.organization_id = @org and s.phone_e164 = c.phone
                     )
                 )
                """,
            _ => "",
        };
        var searchSql = string.IsNullOrWhiteSpace(campaign.Search)
            ? ""
            : " and (c.name ilike @q or c.phone ilike @q)";
        await using var cmd = new NpgsqlCommand($"""
            select a.user_id
            from public.app_accounts a
            join public.shiso_customers c on c.user_id = a.user_id
            where a.app_id = @scope
            {filter}
            {searchSql}
            order by a.created_at desc
            limit {BrandedMessaging.MaxRecipientsPerCampaign + 1}
            """, connection, tx);
        cmd.Parameters.AddWithValue("scope", scope);
        cmd.Parameters.AddWithValue("org", orgId);
        cmd.Parameters.AddWithValue("stale_days", BrandedMessaging.TokenStaleDays);
        cmd.Parameters.AddWithValue("platforms", BrandedMessaging.PushPlatforms);
        if (!string.IsNullOrWhiteSpace(campaign.Search))
        {
            cmd.Parameters.AddWithValue("q", "%" + campaign.Search.Trim() + "%");
        }

        var ids = new List<Guid>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private static async Task<string?> LoadWhatsAppTierAsync(
        NpgsqlConnection connection,
        Guid orgId,
        CancellationToken cancellationToken,
        NpgsqlTransaction? tx = null)
    {
        await using var cmd = new NpgsqlCommand("""
            select messaging_limit_tier from public.whatsapp_connections
            where organization_id = @org
            """, connection, tx);
        cmd.Parameters.AddWithValue("org", orgId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    private static async Task<int> CountWhatsAppUniqueLast24hAsync(
        NpgsqlConnection connection,
        Guid orgId,
        CancellationToken cancellationToken,
        NpgsqlTransaction? tx = null)
    {
        await using var cmd = new NpgsqlCommand("""
            select count(distinct coalesce(resolved_address, user_id::text))::int
            from public.messaging_campaign_recipients
            where organization_id = @org
              and channel = 'whatsapp'
              and state in ('sent', 'delivered', 'read', 'sending')
              and coalesce(sent_at, sending_at, queued_at) >= now() - interval '24 hours'
            """, connection, tx);
        cmd.Parameters.AddWithValue("org", orgId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private sealed record CampaignRow(
        Guid Id,
        string ChannelMode,
        string Status,
        string Segment,
        string? Search,
        bool QuietHoursOverride,
        string? PushTitle,
        string? PushBody,
        string? PushDeeplink,
        Guid? TemplateId,
        string? TemplateVariablesJson,
        Guid[]? CustomerIds = null);
}

public sealed record CreateMessagingCampaignRequest(
    string? Name,
    string? ChannelMode,
    string? Segment,
    string? Search,
    string? PushTitle,
    string? PushBody,
    string? PushImageUrl,
    string? PushDeeplink,
    Guid? TemplateId,
    IReadOnlyDictionary<string, string>? TemplateVariables,
    bool? QuietHoursOverride,
    IReadOnlyList<Guid>? CustomerIds = null);

public sealed record SendMessagingCampaignRequest(bool? QuietHoursOverride);
