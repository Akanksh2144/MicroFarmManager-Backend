using System.Text.Json;
using MicroFarmManager.Infrastructure.Operations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Infrastructure.Push;

/// <summary>
/// Sends what database triggers put in <c>buyer_push_outbox</c> to the buyer-app phones
/// of the buyer business members who cover the outlet, or to one member when the row
/// names a user. Rows are leased through
/// <c>claimed_until</c> by one auto-committed claim, so replicas never send the same
/// row twice and no lock or transaction is held while FCM is called.
/// </summary>
public sealed class BuyerPushWorker(
    NpgsqlDataSource dataSource,
    IPushSender sender,
    ILogger<BuyerPushWorker> logger,
    WorkerHeartbeats? heartbeats = null) : BackgroundService
{
    private const string Name = "BuyerPush";
    private const int BatchSize = 20;
    private const int MaxAttempts = 5;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private readonly WorkerHeartbeats _heartbeats = heartbeats ?? new WorkerHeartbeats(TimeProvider.System);

    private static readonly IReadOnlyDictionary<string, string[]> Roles = BuyerNoticeKinds.AudienceRoles;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _heartbeats.Expect(Name, TimeSpan.FromMinutes(5));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DrainAsync(stoppingToken).ConfigureAwait(false);
                _heartbeats.Succeeded(Name);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWorkerFailure(_heartbeats, Name, ex, "Buyer push outbox could not be drained.");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Sends every row waiting now; returns how many were handled.</summary>
    public async Task<int> DrainAsync(CancellationToken cancellationToken)
    {
        var handled = 0;
        int claimed;
        do
        {
            claimed = await SendBatchAsync(cancellationToken).ConfigureAwait(false);
            handled += claimed;
        }
        while (claimed == BatchSize);

        await using var cleanup = dataSource.CreateCommand("""
            delete from public.buyer_push_outbox
            where created_at < now() - interval '7 days' and (sent_at is not null or attempts >= @max)
            """);
        cleanup.Parameters.AddWithValue("max", (short)MaxAttempts);
        await cleanup.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return handled;
    }

    private sealed record Row(Guid Id, Guid BusinessId, Guid? LocationId, string Audience, string Title, string Body, string Data, DateTime CreatedAt, Guid? UserId, string Kind);

    private async Task<int> SendBatchAsync(CancellationToken cancellationToken)
    {
        var rows = new List<Row>();
        await using (var claim = dataSource.CreateCommand("""
            update public.buyer_push_outbox o
            set claimed_until = now() + interval '5 minutes', attempts = o.attempts + 1
            where o.id in (
                select id from public.buyer_push_outbox
                where sent_at is null and attempts < @max and (claimed_until is null or claimed_until < now())
                order by created_at
                limit @limit
                for update skip locked)
            returning o.id, o.buyer_business_id, o.buyer_location_id, o.audience, o.title, o.body, o.data::text, o.created_at, o.user_id, o.kind
            """))
        {
            claim.Parameters.AddWithValue("max", (short)MaxAttempts);
            claim.Parameters.AddWithValue("limit", BatchSize);
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new Row(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetDateTime(7),
                    reader.IsDBNull(8) ? null : reader.GetGuid(8),
                    reader.GetString(9)));
            }
        }

        foreach (var row in rows.OrderBy(r => r.CreatedAt))
        {
            Dictionary<string, string> data;
            try
            {
                data = Payload(row.Data);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                logger.LogWarning(ex, "Buyer push {OutboxId} has a payload that is not a JSON object; it will not be sent.", row.Id);
                await using var dead = dataSource.CreateCommand(
                    "update public.buyer_push_outbox set attempts = @max, claimed_until = null where id = @id");
                dead.Parameters.AddWithValue("max", (short)MaxAttempts);
                dead.Parameters.AddWithValue("id", row.Id);
                await dead.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            var sent = false;
            var failed = false;
            try
            {
                var tokens = await TokensAsync(row, cancellationToken).ConfigureAwait(false);
                sent = tokens.Count == 0;
                foreach (var token in tokens)
                {
                    PushResult result;
                    try
                    {
                        result = await sender.SendAsync(token, row.Title, row.Body, data, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Buyer push {OutboxId} could not be sent to one device.", row.Id);
                        result = PushResult.Failed;
                    }

                    switch (result)
                    {
                        case PushResult.Sent:
                            sent = true;
                            break;
                        case PushResult.InvalidToken:
                            await using (var delete = dataSource.CreateCommand("delete from public.buyer_push_tokens where token = @token"))
                            {
                                delete.Parameters.AddWithValue("token", token);
                                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                            }

                            break;
                        default:
                            failed = true;
                            break;
                    }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Buyer push {OutboxId} could not be processed.", row.Id);
                failed = true;
            }

            // Recorded even during shutdown: pushes that already went out must not be sent again.
            await using var mark = dataSource.CreateCommand(
                sent || !failed
                    ? "update public.buyer_push_outbox set sent_at = now(), claimed_until = null where id = @id"
                    : "update public.buyer_push_outbox set claimed_until = now() + make_interval(secs => 30 * attempts) where id = @id");
            mark.Parameters.AddWithValue("id", row.Id);
            await mark.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return rows.Count;
    }

    private async Task<List<string>> TokensAsync(Row row, CancellationToken cancellationToken)
    {
        if (!Roles.TryGetValue(row.Audience, out var roles))
        {
            return [];
        }

        await using var command = dataSource.CreateCommand("""
            select distinct t.token
            from public.buyer_push_tokens t
            join public.buyer_business_members m on m.user_id = t.user_id and m.status = 'active'
            where m.business_id = @business
              and m.role = any(@roles)
              and (@location::uuid is null or cardinality(m.location_ids) = 0 or @location::uuid = any(m.location_ids))
              and (@user::uuid is null or m.user_id = @user::uuid)
              and (@kind::text is null or not exists (
                  select 1 from public.buyer_notification_prefs p where p.user_id = t.user_id and @kind::text = any(p.push_off)))
            """);
        command.Parameters.AddWithValue("business", row.BusinessId);
        command.Parameters.AddWithValue("roles", roles);
        command.Parameters.Add(new NpgsqlParameter("kind", NpgsqlDbType.Text) { Value = (object?)BuyerNoticeKinds.For(row.Kind) ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = (object?)row.UserId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("location", NpgsqlDbType.Uuid) { Value = (object?)row.LocationId ?? DBNull.Value });
        var tokens = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            tokens.Add(reader.GetString(0));
        }

        return tokens;
    }

    private static Dictionary<string, string> Payload(string json)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        using var document = JsonDocument.Parse(json);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            data[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()! : property.Value.GetRawText();
        }

        return data;
    }
}
