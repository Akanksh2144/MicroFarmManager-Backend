using Npgsql;
using NpgsqlTypes;
using MicroFarmManager.Api.Endpoints;

namespace MicroFarmManager.Api.Messaging;

/// <summary>What became of messages that were sent to many people: what Meta tells us later, and the totals.</summary>
public static class OfferDelivery
{
    /// <summary>
    /// Meta's news about one message. It can come twice, late or out of order, so a message only ever moves forward.
    /// False when it isn't one of ours, or not yet.
    /// </summary>
    public static async Task<bool> ApplyAsync(
        NpgsqlConnection connection,
        Guid organizationId,
        string providerMessageId,
        string status,
        string? errorCode,
        string? error,
        CancellationToken cancellationToken)
    {
        if (status is not ("sent" or "delivered" or "read" or "failed"))
        {
            return true;
        }

        Guid? campaignId = null;
        string? phone = null;
        var toCustomer = false;
        await using (var command = new NpgsqlCommand("""
            with mine as (
                select r.id, r.campaign_id, r.resolved_address, r.customer_id is not null as to_customer, r.state
                from public.messaging_campaign_recipients r
                where r.provider_message_id = @wamid and r.organization_id = @org_id
                for update
            ),
            moving as (
                select * from mine
                where case @status when 'failed' then mine.state = 'sent'
                      else array_position(array['sent', 'delivered', 'read'], mine.state) < array_position(array['sent', 'delivered', 'read'], @status) end
            ),
            moved as (
                update public.messaging_campaign_recipients r
                set state = @status,
                    delivered_at = case when @status in ('delivered', 'read') then coalesce(r.delivered_at, now()) else r.delivered_at end,
                    read_at = case when @status = 'read' then coalesce(r.read_at, now()) else r.read_at end,
                    error_code = case when @status = 'failed' then @code end,
                    error_message = case when @status = 'failed' then left(@error, 1000) end
                from moving
                where r.id = moving.id
            ),
            -- Counted up by one and not from the start, because there's news for everyone in an offer to thousands.
            counted as (
                update public.messaging_campaigns c
                set sent_count = c.sent_count - case when @status = 'failed' then 1 else 0 end,
                    failed_count = c.failed_count + case when @status = 'failed' then 1 else 0 end,
                    delivered_count = c.delivered_count + case when @status in ('delivered', 'read') and moving.state = 'sent' then 1 else 0 end,
                    read_count = c.read_count + case when @status = 'read' then 1 else 0 end
                from moving
                where c.id = moving.campaign_id
            ),
            test as (
                update public.messaging_send_audit a
                set outcome = @status, error_code = case when @status = 'failed' then @code end
                where a.provider_message_id = @wamid and a.organization_id = @org_id and a.outcome is not null
                  and case @status when 'failed' then a.outcome = 'sent'
                      else array_position(array['sent', 'delivered', 'read'], a.outcome) < array_position(array['sent', 'delivered', 'read'], @status) end
            )
            select moving.campaign_id, mine.resolved_address, mine.to_customer
            from mine left join moving on moving.id = mine.id
            union all
            select null, null, false from public.messaging_send_audit a
            where a.provider_message_id = @wamid and a.organization_id = @org_id and a.outcome is not null
            limit 1
            """, connection))
        {
            command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
                .AddTyped("wamid", NpgsqlDbType.Text, providerMessageId)
                .AddTyped("status", NpgsqlDbType.Text, status)
                .AddTyped("code", NpgsqlDbType.Text, errorCode)
                .AddTyped("error", NpgsqlDbType.Text, error);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            campaignId = reader.IsDBNull(0) ? null : reader.GetGuid(0);
            phone = reader.IsDBNull(1) ? null : reader.GetString(1);
            toCustomer = reader.GetBoolean(2);
        }

        if (status == "failed" && toCustomer && campaignId is { } changed)
        {
            await LearnFromFailureAsync(connection, organizationId, changed, phone, errorCode, error, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// A no that somebody gave inside WhatsApp counts like STOP. When it's about the brand, such as a payment Meta couldn't
    /// take, the ones still waiting would fail too, so they aren't tried.
    /// </summary>
    public static async Task LearnFromFailureAsync(
        NpgsqlConnection connection,
        Guid organizationId,
        Guid campaignId,
        string? phone,
        string? errorCode,
        string? error,
        CancellationToken cancellationToken)
    {
        if (errorCode == StoppedOffers && phone is not null)
        {
            await SaveReplyAsync(connection, organizationId, phone, wants: false, at: null, cancellationToken).ConfigureAwait(false);
        }

        if (!WhatsAppOffers.StopsEveryone(errorCode))
        {
            return;
        }

        await using var command = new NpgsqlCommand("""
            update public.messaging_campaign_recipients
            set state = 'failed', error_code = @code, error_message = left(@error, 1000), claimed_until = null
            where campaign_id = @id and organization_id = @org_id and state = 'queued'
            """, connection);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, campaignId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("code", NpgsqlDbType.Text, errorCode)
            .AddTyped("error", NpgsqlDbType.Text, error);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0)
        {
            await RefreshCountsAsync(connection, campaignId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Meta's code for somebody who turned offers from this brand off in WhatsApp.</summary>
    public const string StoppedOffers = "131050";

    /// <param name="at">When they said it, or null for now. News can come late, and a yes from before a no mustn't undo it.</param>
    public static async Task SaveReplyAsync(
        NpgsqlConnection connection, Guid organizationId, string phone, bool wants, DateTimeOffset? at, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("select private.record_offers_reply(@org_id, @phone, @wants, @at)", connection);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("phone", NpgsqlDbType.Text, phone)
            .AddTyped("wants", NpgsqlDbType.Boolean, wants)
            .AddTyped("at", NpgsqlDbType.TimestampTz, at);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The totals of one campaign, and that it's finished when nobody is waiting. The row is locked first, so two
    /// messages that change at the same moment are both counted.
    /// </summary>
    public static async Task RefreshCountsAsync(NpgsqlConnection connection, Guid campaignId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            select 1 from public.messaging_campaigns where id = @id for update;

            update public.messaging_campaigns c
            set sent_count = n.sent, failed_count = n.failed, skipped_count = n.skipped, delivered_count = n.delivered, read_count = n.read,
                status = case when n.waiting = 0 and c.status <> 'cancelled' then 'sent' else c.status end,
                completed_at = case when n.waiting = 0 then coalesce(c.completed_at, now()) else c.completed_at end
            from (
                select count(*) filter (where r.state in ('sent', 'delivered', 'read'))::int as sent,
                       count(*) filter (where r.state = 'failed')::int as failed,
                       count(*) filter (where r.state = 'skipped')::int as skipped,
                       count(*) filter (where r.channel = 'whatsapp' and r.state in ('delivered', 'read'))::int as delivered,
                       count(*) filter (where r.channel = 'whatsapp' and r.state = 'read')::int as read,
                       count(*) filter (where r.state in ('queued', 'sending')) as waiting
                from public.messaging_campaign_recipients r
                where r.campaign_id = @id
            ) n
            where c.id = @id
            """, connection);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, campaignId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
