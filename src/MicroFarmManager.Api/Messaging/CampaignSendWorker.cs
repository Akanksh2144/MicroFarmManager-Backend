using System.Security.Cryptography;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Infrastructure.Operations;
using MicroFarmManager.Infrastructure.Push;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Messaging;

/// <summary>
/// Drains messaging_campaign_recipients: commit sending before provider call,
/// never auto-retry stuck sending (15m sweep to failed/unknown_outcome),
/// re-check token ownership and consent at claim time.
/// </summary>
public sealed class CampaignSendWorker(
    NpgsqlDataSource dataSource,
    IPushSender push,
    IWhatsAppClient whatsApp,
    SecretBox secrets,
    ILogger<CampaignSendWorker> logger,
    WorkerHeartbeats? heartbeats = null) : BackgroundService
{
    private const string Name = "CampaignSend";

    private const int AtATime = 5;

    /// <summary>How often a customer is tried when something goes wrong here, before Meta was asked.</summary>
    private const int MaxTries = 4;

    private readonly WorkerHeartbeats _heartbeats = heartbeats ?? new WorkerHeartbeats(TimeProvider.System);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepStaleSendingAsync(stoppingToken).ConfigureAwait(false);
                var didWork = await DrainBatchAsync(stoppingToken).ConfigureAwait(false);
                _heartbeats.Succeeded(Name);
                await Task.Delay(didWork ? 250 : 2000, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
            {
                // Messaging migrations not applied yet (e.g. CI against main schema).
                _heartbeats.Succeeded(Name);
                await Task.Delay(30_000, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWorkerFailure(_heartbeats, Name, ex, "Campaign send worker failed.");
                await Task.Delay(5000, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task SweepStaleSendingAsync(CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand("""
            update public.messaging_campaign_recipients
            set state = 'failed',
                skip_reason = 'unknown_outcome',
                error_message = 'Stuck in sending longer than 15 minutes',
                claimed_until = null
            where state = 'sending'
              and sending_at < now() - make_interval(mins => @mins)
            returning campaign_id
            """);
        cmd.Parameters.AddWithValue("mins", BrandedMessaging.StaleSendingMinutes);
        var changed = new HashSet<Guid>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                changed.Add(reader.GetGuid(0));
            }
        }

        // And offers where nobody is waiting, which happens when somebody's record went away or the server stopped in between.
        await using (var idle = dataSource.CreateCommand("""
            select g.id from public.messaging_campaigns g
            where g.status = 'sending'
              and not exists (
                select 1 from public.messaging_campaign_recipients r where r.campaign_id = g.id and r.state in ('queued', 'sending'))
            """))
        await using (var reader = await idle.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                changed.Add(reader.GetGuid(0));
            }
        }

        // Without this, a campaign whose last message got stuck would say it's still sending for good.
        await RefreshCampaignCountsAsync(changed, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> DrainBatchAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using var claim = new NpgsqlCommand("""
            with due as (
                -- Every campaign gets a turn, so one to thousands doesn't hold up everybody else's.
                select r.id, row_number() over (partition by g.id order by r.queued_at, r.id) as turn
                from public.messaging_campaigns g
                cross join lateral (
                    select q.id, q.queued_at
                    from public.messaging_campaign_recipients q
                    where q.campaign_id = g.id and q.state = 'queued'
                      and (q.claimed_until is null or q.claimed_until < now())
                    order by q.queued_at, q.id
                    limit 25
                ) r
                where g.status in ('sending', 'cancelled')
            ),
            next as (
                select r.id
                from public.messaging_campaign_recipients r
                join due on due.id = r.id
                where r.state = 'queued'
                order by due.turn, r.queued_at
                for update of r skip locked
                limit 25
            )
            update public.messaging_campaign_recipients r
            set state = 'sending',
                sending_at = now(),
                claimed_until = now() + interval '5 minutes',
                attempts = attempts + 1
            from next
            where r.id = next.id
            returning r.id, r.campaign_id, r.organization_id, r.user_id, r.channel,
                      r.resolved_address, r.attempts, r.customer_id
            """, connection, tx);

        var batch = new List<ClaimedRow>();
        await using (var reader = await claim.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                batch.Add(new ClaimedRow(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetGuid(2),
                    reader.IsDBNull(3) ? Guid.Empty : reader.GetGuid(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetInt32(6),
                    reader.IsDBNull(7) ? null : reader.GetGuid(7)));
            }
        }

        if (batch.Count == 0)
        {
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        // A few at a time, so an offer to thousands takes minutes and not hours. Messages to app users go one after another,
        // because each holds on to its database connection and there are only a few of those.
        IEnumerable<ClaimedRow[]> lanes = batch.Where(row => row.CustomerId is not null).Select(row => new[] { row });
        if (batch.Where(row => row.CustomerId is null).ToArray() is { Length: > 0 } appUsers)
        {
            lanes = lanes.Prepend(appUsers);
        }

        try
        {
            await Parallel.ForEachAsync(
                lanes,
                new ParallelOptions { MaxDegreeOfParallelism = AtATime, CancellationToken = cancellationToken },
                async (lane, cancel) =>
                {
                    foreach (var row in lane)
                    {
                        cancel.ThrowIfCancellationRequested();
                        row.Started = true;
                        await TryProcessAsync(row, cancel).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
        }
        finally
        {
            // The server can stop half way, for an update. Whoever wasn't started waits for the next one.
            var waiting = batch.Where(row => !row.Started).Select(row => row.Id).ToArray();
            if (waiting.Length > 0)
            {
                await SeveralTriesAsync(() => PutBackAsync(waiting)).ConfigureAwait(false);
            }

            await RefreshCampaignCountsAsync(batch.Select(b => b.CampaignId).Distinct(), CancellationToken.None)
                .ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// An offer that was started is finished, also when the server is stopping: it takes seconds, and half way nobody would
    /// know whether they got it.
    /// </summary>
    private async Task TryProcessAsync(ClaimedRow row, CancellationToken cancellationToken)
    {
        var isOffer = row.CustomerId is not null;
        try
        {
            await ProcessAsync(row, isOffer ? CancellationToken.None : cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (isOffer || ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Campaign recipient {RecipientId} send failed.", row.Id);
            if (isOffer && !row.Asked && row.Attempts < MaxTries)
            {
                await RequeueAsync(row.Id, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            // Once Meta was asked they may have it, so it isn't sent again.
            await MarkFailedAsync(row.Id, row.Asked ? "unknown_outcome" : "exception", ex.Message, isOffer ? CancellationToken.None : cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>For what can't be lost when the database is away for a moment.</summary>
    private static async Task SeveralTriesAsync(Func<Task> work)
    {
        for (var turn = 1; ; turn++)
        {
            try
            {
                await work().ConfigureAwait(false);
                return;
            }
            catch (NpgsqlException) when (turn < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(turn)).ConfigureAwait(false);
            }
        }
    }

    private async Task ProcessAsync(ClaimedRow row, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(row.Address))
        {
            await MarkSkippedAsync(row.Id, "no_token", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (row.Channel == "push")
        {
            await SendPushAsync(row, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (row.CustomerId is not null)
        {
            await SendOfferAsync(row, cancellationToken).ConfigureAwait(false);
            return;
        }

        await SendWhatsAppAsync(row, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The same person may be getting it on another number right now, so this one waits to hear how that went.</summary>
    private const string Later = "later";

    /// <summary>
    /// An offer to one of the brand's own customers. Whether they still want it is looked up now, because someone can say
    /// STOP while an offer is on its way to others.
    /// </summary>
    private async Task SendOfferAsync(ClaimedRow row, CancellationToken cancellationToken)
    {
        string? skip = null, phoneNumberId = null, template = null, language = null, name = null;
        byte[]? token = null;
        var usesName = false;
        await using (var load = dataSource.CreateCommand("""
            select case
                       when g.status = 'cancelled' then 'stopped'
                       when twin.got_it then 'already_sent'
                       when twin.maybe then 'unknown_outcome'
                       when not c.is_active then 'inactive'
                       when private.offers_number(c.phone, c.delivery_country) is distinct from r.resolved_address then 'number_changed'
                       when o.agreed is null then 'no_consent'
                       when not o.agreed then 'opted_out'
                       when w.id is null then 'no_whatsapp_connection'
                       when twin.sending then @later
                   end,
                   w.phone_number_id, w.access_token_ciphertext, t.name, t.language, c.name, position(@slot in g.message_text) > 0
            from public.messaging_campaign_recipients r
            join public.messaging_campaigns g on g.id = r.campaign_id
            join public.customers c on c.id = r.customer_id and c.organization_id = r.organization_id
            -- From the row and not from when it was claimed, because two records can be joined in between.
            left join private.customer_offers(@org_id, array[r.customer_id]) o on o.customer_id = c.id
            -- The same person on another number, when two records that both get it were joined.
            cross join lateral (
                select coalesce(bool_or(t.state in ('sent', 'delivered', 'read')), false) as got_it,
                       coalesce(bool_or(t.state = 'failed' and coalesce(t.error_code, t.skip_reason) in ('no_answer', 'unknown_outcome')), false) as maybe,
                       coalesce(bool_or(t.state = 'sending'), false) as sending
                from public.messaging_campaign_recipients t
                where t.campaign_id = r.campaign_id and t.customer_id = r.customer_id and t.id <> r.id
            ) twin
            left join public.whatsapp_connections w on w.organization_id = r.organization_id
            left join public.whatsapp_templates t on t.id = g.template_id
            where r.id = @id
            """))
        {
            load.Parameters.AddTyped("id", NpgsqlDbType.Uuid, row.Id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, row.OrganizationId)
                .AddTyped("later", NpgsqlDbType.Text, Later)
                .AddTyped("slot", NpgsqlDbType.Text, WhatsAppOffers.FirstNameSlot);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            skip = reader.IsDBNull(0) ? null : reader.GetString(0);
            if (skip is null)
            {
                phoneNumberId = reader.GetString(1);
                token = reader.GetFieldValue<byte[]>(2);
                template = reader.IsDBNull(3) ? null : reader.GetString(3);
                language = reader.IsDBNull(4) ? null : reader.GetString(4);
                name = reader.GetString(5);
                usesName = reader.GetBoolean(6);
            }
        }

        if (skip == Later)
        {
            await RequeueAsync(row.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (skip is not null)
        {
            await MarkSkippedAsync(row.Id, skip, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            if (template is null || language is null)
            {
                throw new WhatsAppApiException("The message isn't there any more.", 132001);
            }

            string accessToken;
            try
            {
                accessToken = secrets.Open(token!, WhatsAppInbox.TokenContext(row.OrganizationId));
            }
            catch (CryptographicException)
            {
                throw new WhatsAppApiException("The stored WhatsApp access token could not be read.", 190);
            }

            row.Asked = true;
            var wamid = await whatsApp.SendMarketingTemplateAsync(
                phoneNumberId!,
                accessToken,
                row.Address!.TrimStart('+'),
                template,
                language,
                usesName ? [new { type = "text", text = WhatsAppOffers.FirstName(name) }] : [],
                cancellationToken).ConfigureAwait(false);
            // Without its id, no news about it would ever arrive.
            await SeveralTriesAsync(() => MarkSentAsync(row, wamid, cancellationToken)).ConfigureAwait(false);
        }
        catch (WhatsAppApiException ex) when (WhatsAppOffers.WaitFor(ex.ErrorCode, row.Attempts) is { } wait)
        {
            await RequeueAsync(row.Id, cancellationToken, wait).ConfigureAwait(false);
        }
        catch (WhatsAppApiException ex)
        {
            // No answer, or trouble at Meta without a reason, can mean they have it. So it isn't sent again.
            var code = ex.ErrorCode?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ?? (ex.Status is null or >= System.Net.HttpStatusCode.InternalServerError ? "no_answer" : "wa_error");
            await MarkFailedAsync(row.Id, code, ex.Message, cancellationToken).ConfigureAwait(false);
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await OfferDelivery.LearnFromFailureAsync(
                connection, row.OrganizationId, row.CampaignId, row.Address, code, ex.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SendPushAsync(ClaimedRow row, CancellationToken cancellationToken)
    {
        var scope = BrandedMessaging.AppScope(row.OrganizationId);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using (var active = new NpgsqlCommand("""
            select exists (
                select 1
                from public.app_customer_farm_links l
                join public.customers cu on cu.id = l.customer_id and cu.organization_id = l.organization_id
                where l.organization_id = @org and l.user_id = @user and cu.is_active
            )
            """, connection))
        {
            active.Parameters.AddWithValue("org", row.OrganizationId);
            active.Parameters.AddWithValue("user", row.UserId);
            if (await active.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                await MarkSkippedAsync(row.Id, "inactive", cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        if (!await HasMarketingConsentAsync(connection, row.OrganizationId, row.UserId, "push", cancellationToken)
            .ConfigureAwait(false))
        {
            await MarkSkippedAsync(row.Id, "no_consent", cancellationToken).ConfigureAwait(false);
            return;
        }

        var tokens = new List<string>();
        await using (var list = new NpgsqlCommand("""
            select token
            from public.app_device_tokens
            where user_id = @user
              and app_scope = @scope
              and platform = any(@platforms)
              and invalidated_at is null
              and permission = 'granted'
              and last_seen_at >= now() - make_interval(days => @stale_days)
            """, connection))
        {
            list.Parameters.AddWithValue("user", row.UserId);
            list.Parameters.AddWithValue("scope", scope);
            list.Parameters.AddWithValue("platforms", BrandedMessaging.PushPlatforms);
            list.Parameters.AddWithValue("stale_days", BrandedMessaging.TokenStaleDays);
            await using var reader = await list.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                tokens.Add(reader.GetString(0));
            }
        }

        if (tokens.Count == 0)
        {
            await MarkSkippedAsync(row.Id, "token_rebound", cancellationToken).ConfigureAwait(false);
            return;
        }

        string? title;
        string? body;
        string? deeplink;
        string? imageUrl;
        await using (var camp = new NpgsqlCommand("""
            select push_title, push_body, push_deeplink, push_image_url
            from public.messaging_campaigns where id = @id
            """, connection))
        {
            camp.Parameters.AddWithValue("id", row.CampaignId);
            await using var reader = await camp.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                await MarkFailedAsync(row.Id, "missing_campaign", "Campaign missing", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            title = reader.IsDBNull(0) ? null : reader.GetString(0);
            body = reader.IsDBNull(1) ? null : reader.GetString(1);
            deeplink = reader.IsDBNull(2) ? null : reader.GetString(2);
            imageUrl = reader.IsDBNull(3) ? null : reader.GetString(3);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            await MarkFailedAsync(row.Id, "missing_body", "Push body is required", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var data = new Dictionary<string, string>
        {
            ["campaignId"] = row.CampaignId.ToString("D"),
        };
        if (!string.IsNullOrWhiteSpace(deeplink))
        {
            data["route"] = deeplink;
        }

        var sent = 0;
        var invalid = 0;
        var failed = 0;
        foreach (var token in tokens)
        {
            PushResult result;
            if (push is FcmSender fcm)
            {
                result = await fcm.SendAsync(
                    token,
                    title ?? "",
                    body,
                    data,
                    collapseKey: $"campaign_{row.CampaignId:N}",
                    imageUrl,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                result = await push.SendAsync(token, title ?? "", body, data, cancellationToken)
                    .ConfigureAwait(false);
            }

            switch (result)
            {
                case PushResult.Sent:
                    sent++;
                    break;
                case PushResult.InvalidToken:
                    invalid++;
                    await InvalidateTokenAsync(token, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    failed++;
                    break;
            }
        }

        if (sent > 0)
        {
            await MarkSentAsync(row, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (invalid == tokens.Count)
        {
            await MarkFailedAsync(row.Id, "token_invalid", "FCM unregistered token", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (row.Attempts >= 3 || failed == 0)
        {
            await MarkFailedAsync(row.Id, "fcm_failed", "FCM send failed", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await RequeueAsync(row.Id, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendWhatsAppAsync(ClaimedRow row, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        if (!await HasMarketingConsentAsync(connection, row.OrganizationId, row.UserId, "whatsapp", cancellationToken)
            .ConfigureAwait(false))
        {
            await MarkSkippedAsync(row.Id, "no_consent", cancellationToken).ConfigureAwait(false);
            return;
        }

        await using (var suppressed = new NpgsqlCommand("""
            select 1 from public.messaging_suppressions
            where organization_id = @org and phone_e164 = @phone
            """, connection))
        {
            suppressed.Parameters.AddWithValue("org", row.OrganizationId);
            suppressed.Parameters.AddWithValue("phone", row.Address!);
            if (await suppressed.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                await MarkSkippedAsync(row.Id, "opted_out", cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        string? phoneNumberId;
        string? accessToken;
        string? templateName;
        string? language;
        string? varsJson;
        await using (var load = new NpgsqlCommand("""
            select wc.phone_number_id, wc.access_token_ciphertext,
                   t.name, t.language, c.template_variables_json::text
            from public.messaging_campaigns c
            join public.whatsapp_connections wc on wc.organization_id = c.organization_id
            left join public.whatsapp_templates t on t.id = c.template_id
            where c.id = @id
            """, connection))
        {
            load.Parameters.AddWithValue("id", row.CampaignId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.IsDBNull(0))
            {
                await MarkSkippedAsync(row.Id, "no_whatsapp_connection", cancellationToken).ConfigureAwait(false);
                return;
            }

            phoneNumberId = reader.GetString(0);
            var cipher = (byte[])reader[1];
            accessToken = secrets.Open(cipher, WhatsAppInbox.TokenContext(row.OrganizationId));
            if (reader.IsDBNull(2) || reader.IsDBNull(3))
            {
                await MarkFailedAsync(row.Id, "no_template", "Template missing", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            templateName = reader.GetString(2);
            language = reader.GetString(3);
            varsJson = reader.IsDBNull(4) ? null : reader.GetString(4);
        }

        var parameters = new List<object>();
        if (!string.IsNullOrWhiteSpace(varsJson))
        {
            using var doc = JsonDocument.Parse(varsJson);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                parameters.Add(new { type = "text", text = prop.Value.GetString() ?? "" });
            }
        }

        try
        {
            var wamid = await whatsApp.SendTemplateAsync(
                phoneNumberId!,
                accessToken!,
                row.Address!.TrimStart('+'),
                templateName!,
                language!,
                parameters,
                cancellationToken).ConfigureAwait(false);
            await MarkSentAsync(row, wamid, cancellationToken).ConfigureAwait(false);
        }
        catch (WhatsAppApiException ex) when (ex.ErrorCode is 130429)
        {
            await RequeueAsync(row.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (WhatsAppApiException ex)
        {
            await MarkFailedAsync(row.Id, ex.ErrorCode?.ToString() ?? "wa_error", ex.Message, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Push: consent on the farm's branded app account. WhatsApp: consent on the branded app or
    /// Shiso account (Shiso customers of this farm can be reached on WhatsApp, never push),
    /// with no opt-out on either.
    /// </summary>
    private static async Task<bool> HasMarketingConsentAsync(
        NpgsqlConnection connection,
        Guid orgId,
        Guid userId,
        string channel,
        CancellationToken cancellationToken)
    {
        var scope = BrandedMessaging.AppScope(orgId);
        var sql = channel == "whatsapp"
            ? $"select {BrandedMessaging.WhatsAppConsentSql("@user")}"
            : """
                select coalesce((
                    select marketing_consent_at is not null and marketing_opted_out_at is null
                    from public.app_accounts
                    where user_id = @user and app_id = @scope
                ), false)
                """;
        await using var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("scope", scope);
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is true;
    }

    private async Task InvalidateTokenAsync(string token, CancellationToken cancellationToken)
    {
        await using var inv = dataSource.CreateCommand("""
            update public.app_device_tokens
            set invalidated_at = now(), invalid_reason = 'unregistered'
            where token = @token
            """);
        inv.Parameters.AddWithValue("token", token);
        await inv.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task MarkSentAsync(ClaimedRow row, string? providerId, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand("""
            update public.messaging_campaign_recipients
            set state = 'sent', sent_at = now(), provider_message_id = @pmid, claimed_until = null
            where id = @id and state = 'sending';

            insert into public.messaging_send_audit (
                organization_id, campaign_id, recipient_id, channel, provider_message_id)
            values (@org, @campaign, @id, @channel, @pmid)
            """);
        cmd.Parameters.AddWithValue("id", row.Id);
        cmd.Parameters.AddWithValue("pmid", (object?)providerId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("org", row.OrganizationId);
        cmd.Parameters.AddWithValue("campaign", row.CampaignId);
        cmd.Parameters.AddWithValue("channel", row.Channel);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task MarkFailedAsync(Guid id, string code, string message, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand("""
            update public.messaging_campaign_recipients
            set state = 'failed', error_code = @code, error_message = left(@message, 1000), claimed_until = null
            where id = @id and state = 'sending'
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("code", code);
        cmd.Parameters.AddWithValue("message", message);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task MarkSkippedAsync(Guid id, string reason, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand("""
            update public.messaging_campaign_recipients
            set state = 'skipped', skip_reason = @reason, claimed_until = null
            where id = @id and state = 'sending'
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("reason", reason);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RequeueAsync(Guid id, CancellationToken cancellationToken, TimeSpan? wait = null)
    {
        await using var cmd = dataSource.CreateCommand("""
            update public.messaging_campaign_recipients
            set state = 'queued',
                claimed_until = now() + coalesce(@wait, make_interval(secs => 30 * attempts)),
                sending_at = null
            where id = @id and state = 'sending'
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddTyped("wait", NpgsqlDbType.Interval, wait);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task PutBackAsync(Guid[] ids)
    {
        await using var cmd = dataSource.CreateCommand("""
            update public.messaging_campaign_recipients
            set state = 'queued', claimed_until = null, sending_at = null, attempts = attempts - 1
            where id = any(@ids) and state = 'sending'
            """);
        cmd.Parameters.AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
        await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RefreshCampaignCountsAsync(IEnumerable<Guid> campaignIds, CancellationToken cancellationToken)
    {
        foreach (var campaignId in campaignIds)
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await OfferDelivery.RefreshCountsAsync(connection, campaignId, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record ClaimedRow(
        Guid Id,
        Guid CampaignId,
        Guid OrganizationId,
        Guid UserId,
        string Channel,
        string? Address,
        int Attempts,
        Guid? CustomerId)
    {
        /// <summary>Whether its turn came. Otherwise it can go back in the queue.</summary>
        public bool Started { get; set; }

        /// <summary>Whether Meta was asked to send it. From then on they may have it.</summary>
        public bool Asked { get; set; }
    }
}
