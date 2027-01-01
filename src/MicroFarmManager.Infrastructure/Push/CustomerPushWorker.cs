using System.Text.Json;
using MicroFarmManager.Infrastructure.Operations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Infrastructure.Push;

/// <summary>
/// Sends what database triggers and the reminder job put in <c>customer_push_outbox</c> to
/// a farm's branded-app customers. Rows are leased through <c>claimed_until</c>, so replicas
/// can work concurrently without holding a database lock during an FCM call. Farms choose
/// off, test or on in <c>branded_app_settings.customer_push_mode</c>.
/// </summary>
public sealed class CustomerPushWorker(
    NpgsqlDataSource dataSource,
    IPushSender sender,
    ILogger<CustomerPushWorker> logger,
    WorkerHeartbeats? heartbeats = null) : BackgroundService
{
    private const string Name = "CustomerPush";
    private const int BatchSize = 20;
    private const int MaxAttempts = 5;
    private const int TokenStaleDays = 90;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private readonly WorkerHeartbeats _heartbeats = heartbeats ?? new WorkerHeartbeats(TimeProvider.System);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _heartbeats.Expect(Name, TimeSpan.FromMinutes(5));
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = Interval;
            try
            {
                await DrainAsync(stoppingToken).ConfigureAwait(false);
                _heartbeats.Succeeded(Name);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
            {
                // The migration has not reached this database yet.
                _heartbeats.Succeeded(Name);
                wait = TimeSpan.FromSeconds(30);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWorkerFailure(_heartbeats, Name, ex, "Customer push outbox could not be drained.");
            }

            try
            {
                await Task.Delay(wait, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Handles every row that is due now; returns how many were claimed.</summary>
    public async Task<int> DrainAsync(CancellationToken cancellationToken)
    {
        await using (var expire = dataSource.CreateCommand("""
            update public.customer_push_outbox
            set skip_reason = 'expired', claimed_until = null
            where sent_at is null and skip_reason is null and expires_at <= now()
              and (claimed_until is null or claimed_until < now())
            """))
        {
            await expire.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var handled = 0;
        int claimed;
        do
        {
            claimed = await SendBatchAsync(cancellationToken).ConfigureAwait(false);
            handled += claimed;
        }
        while (claimed == BatchSize);

        await using var cleanup = dataSource.CreateCommand(
            "delete from public.customer_push_outbox where created_at < now() - interval '30 days'");
        await cleanup.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return handled;
    }

    private sealed record Row(
        Guid Id, Guid OrganizationId, Guid UserId, string Title, string Body, string Data,
        DateTime SendAfter, DateTime ExpiresAt, int Attempts);

    private async Task<int> SendBatchAsync(CancellationToken cancellationToken)
    {
        var rows = new List<Row>();
        await using (var claim = dataSource.CreateCommand("""
            update public.customer_push_outbox o
            set claimed_until = now() + interval '5 minutes', attempts = o.attempts + 1
            where o.id in (
                select id from public.customer_push_outbox
                where sent_at is null and skip_reason is null and attempts < @max
                  and send_after <= now() and expires_at > now()
                  and (claimed_until is null or claimed_until < now())
                order by send_after
                limit @limit
                for update skip locked)
            returning o.id, o.organization_id, o.user_id, o.title, o.body, o.data::text,
                o.send_after, o.expires_at, o.attempts::int
            """))
        {
            claim.Parameters.AddWithValue("max", (short)MaxAttempts);
            claim.Parameters.AddWithValue("limit", BatchSize);
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new Row(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                    reader.GetString(3), reader.GetString(4), reader.GetString(5),
                    reader.GetDateTime(6), reader.GetDateTime(7), reader.GetInt32(8)));
            }
        }

        foreach (var row in rows.OrderBy(r => r.SendAfter))
        {
            await HandleAsync(row, cancellationToken).ConfigureAwait(false);
        }

        return rows.Count;
    }

    private async Task HandleAsync(Row row, CancellationToken cancellationToken)
    {
        var skipReason = await GetSkipReasonAsync(row, cancellationToken).ConfigureAwait(false);
        if (skipReason is not null)
        {
            await SkipAsync(row.Id, skipReason).ConfigureAwait(false);
            return;
        }

        Dictionary<string, string> data;
        try
        {
            data = Payload(row.Data);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Customer push {OutboxId} has a payload that is not a JSON object; it will not be sent.", row.Id);
            await SkipAsync(row.Id, "bad_payload").ConfigureAwait(false);
            return;
        }

        var sent = false;
        var failed = false;
        try
        {
            foreach (var token in await TokensAsync(row, cancellationToken).ConfigureAwait(false))
            {
                switch (await SendOneAsync(row, token, data, cancellationToken).ConfigureAwait(false))
                {
                    case PushResult.Sent:
                        sent = true;
                        break;
                    case PushResult.InvalidToken:
                        await InvalidateAsync(token, cancellationToken).ConfigureAwait(false);
                        break;
                    default:
                        failed = true;
                        break;
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Customer push {OutboxId} could not be processed.", row.Id);
            failed = true;
        }

        if (sent)
        {
            // Recorded even during shutdown: a push that went out must not be sent again.
            await ExecuteAsync(
                "update public.customer_push_outbox set sent_at = now(), claimed_until = null where id = @id", row.Id).ConfigureAwait(false);
        }
        else if (!failed)
        {
            await SkipAsync(row.Id, "no_token").ConfigureAwait(false);
        }
        else if (row.Attempts >= MaxAttempts)
        {
            await SkipAsync(row.Id, "failed").ConfigureAwait(false);
        }
        else
        {
            await ExecuteAsync(
                "update public.customer_push_outbox set claimed_until = now() + make_interval(secs => 30 * attempts) where id = @id", row.Id).ConfigureAwait(false);
        }
    }

    private async Task<PushResult> SendOneAsync(
        Row row, string token, IReadOnlyDictionary<string, string> data, CancellationToken cancellationToken)
    {
        try
        {
            if (sender is FcmSender fcm)
            {
                return await fcm.SendAsync(
                    token, row.Title, row.Body, data, collapseKey: null, imageUrl: null,
                    timeToLive: row.ExpiresAt.ToUniversalTime() - DateTime.UtcNow, cancellationToken).ConfigureAwait(false);
            }

            return await sender.SendAsync(token, row.Title, row.Body, data, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Customer push {OutboxId} could not be sent to one device.", row.Id);
            return PushResult.Failed;
        }
    }

    private async Task<string?> GetSkipReasonAsync(Row row, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select case
                when o.skip_reason is not null then o.skip_reason
                when o.expires_at <= now() then 'expired'
                when coalesce(s.customer_push_mode, 'off') = 'off' then 'off'
                when s.customer_push_mode = 'test' and not (o.user_id = any(s.customer_push_test_user_ids))
                    then 'not_test_user'
                when o.kind = 'last_box' and not exists (
                    select 1 from public.app_accounts a
                    where a.user_id = o.user_id and a.app_id = 'branded:' || o.organization_id::text
                      and a.marketing_consent_at is not null and a.marketing_opted_out_at is null
                ) then 'superseded'
                else null
            end
            from public.customer_push_outbox o
            left join public.branded_app_settings s on s.organization_id = o.organization_id
            where o.id = @id
            """);
        command.Parameters.AddWithValue("id", row.Id);
        var reason = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return reason is null ? "superseded" : reason as string;
    }

    private async Task<List<string>> TokensAsync(Row row, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select token from public.app_device_tokens
            where user_id = @user and app_scope = @scope
              and invalidated_at is null and permission = 'granted'
              and last_seen_at >= now() - make_interval(days => @stale_days)
            """);
        command.Parameters.AddWithValue("user", row.UserId);
        command.Parameters.AddWithValue("scope", $"branded:{row.OrganizationId:D}");
        command.Parameters.AddWithValue("stale_days", TokenStaleDays);
        var tokens = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            tokens.Add(reader.GetString(0));
        }

        return tokens;
    }

    private async Task InvalidateAsync(string token, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            update public.app_device_tokens
            set invalidated_at = now(), invalid_reason = 'unregistered'
            where token = @token
            """);
        command.Parameters.AddWithValue("token", token);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SkipAsync(Guid id, string reason)
    {
        await using var command = dataSource.CreateCommand(
            "update public.customer_push_outbox set skip_reason = @reason, claimed_until = null where id = @id");
        command.Parameters.Add(new NpgsqlParameter("reason", NpgsqlDbType.Text) { Value = reason });
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task ExecuteAsync(string sql, Guid id)
    {
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static Dictionary<string, string> Payload(string json)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        using var document = JsonDocument.Parse(json);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            data[property.Name] = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()!
                : property.Value.GetRawText();
        }

        return data;
    }
}
