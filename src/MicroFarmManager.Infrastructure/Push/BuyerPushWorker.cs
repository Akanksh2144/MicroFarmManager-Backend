using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Infrastructure.Push;

/// <summary>
/// Sends what database triggers put in <c>buyer_push_outbox</c> to the Tatsoi phones
/// of the buyer business members who cover the outlet. Rows are claimed with
/// <c>for update skip locked</c>, so replicas never send the same row twice.
/// </summary>
public sealed class BuyerPushWorker(NpgsqlDataSource dataSource, IPushSender sender, ILogger<BuyerPushWorker> logger) : BackgroundService
{
    private const int BatchSize = 50;
    private const int MaxAttempts = 5;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private static readonly Dictionary<string, string[]> Roles = new(StringComparer.Ordinal)
    {
        ["orders"] = ["admin", "outlet_manager", "staff"],
        ["owners"] = ["admin", "outlet_manager"],
        ["money"] = ["admin", "accounts", "outlet_manager"],
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DrainAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Buyer push outbox could not be drained.");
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

    private sealed record Row(Guid Id, Guid BusinessId, Guid? LocationId, string Audience, string Title, string Body, string Data);

    private async Task<int> SendBatchAsync(CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var rows = new List<Row>();
        await using (var claim = new NpgsqlCommand("""
            select id, buyer_business_id, buyer_location_id, audience, title, body, data::text
            from public.buyer_push_outbox
            where sent_at is null and attempts < @max
            order by created_at
            limit @limit
            for update skip locked
            """, conn, tx))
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
                    reader.GetString(6)));
            }
        }

        foreach (var row in rows)
        {
            var tokens = await TokensAsync(conn, tx, row, cancellationToken).ConfigureAwait(false);
            var data = Payload(row.Data);
            var sent = tokens.Count == 0;
            var failed = false;
            foreach (var token in tokens)
            {
                switch (await sender.SendAsync(token, row.Title, row.Body, data, cancellationToken).ConfigureAwait(false))
                {
                    case PushResult.Sent:
                        sent = true;
                        break;
                    case PushResult.InvalidToken:
                        await using (var delete = new NpgsqlCommand("delete from public.buyer_push_tokens where token = @token", conn, tx))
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

            await using var mark = new NpgsqlCommand(
                sent || !failed
                    ? "update public.buyer_push_outbox set sent_at = now(), attempts = attempts + 1 where id = @id"
                    : "update public.buyer_push_outbox set attempts = attempts + 1 where id = @id",
                conn,
                tx);
            mark.Parameters.AddWithValue("id", row.Id);
            await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return rows.Count;
    }

    private static async Task<List<string>> TokensAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Row row, CancellationToken cancellationToken)
    {
        if (!Roles.TryGetValue(row.Audience, out var roles))
        {
            return [];
        }

        await using var command = new NpgsqlCommand("""
            select distinct t.token
            from public.buyer_push_tokens t
            join public.buyer_business_members m on m.user_id = t.user_id and m.status = 'active'
            where m.business_id = @business
              and m.role = any(@roles)
              and (@location::uuid is null or cardinality(m.location_ids) = 0 or @location::uuid = any(m.location_ids))
            """, conn, tx);
        command.Parameters.AddWithValue("business", row.BusinessId);
        command.Parameters.AddWithValue("roles", roles);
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
