using System.Text;
using System.Text.Json;
using MicroFarmManager.Application.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MicroFarmManager.Infrastructure.Realtime;

public sealed class PostgresRealtimeBridge(
    NpgsqlDataSource dataSource,
    RealtimeEventService local,
    ILogger<PostgresRealtimeBridge> logger) : BackgroundService
{
    private const string ChannelName = "mfm_realtime";

    // Postgres rejects NOTIFY payloads of 8000 bytes or more.
    private const int MaxPayloadBytes = 7900;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

    private readonly RealtimeEventService _local = local;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(ListenAsync(stoppingToken), RelayOutboxAsync(stoppingToken));

    private async Task RelayOutboxAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var @event in _local.Outbox.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                var payload = JsonSerializer.Serialize(
                    new Envelope(@event.OrganizationId, @event.EventType, JsonSerializer.SerializeToElement(@event.Data, JsonOptions), @event.TimestampUtc),
                    JsonOptions);

                if (Encoding.UTF8.GetByteCount(payload) > MaxPayloadBytes)
                {
                    logger.LogWarning("Realtime event {EventType} is too large to relay; delivering locally only.", @event.EventType);
                    _local.DeliverLocal(@event);
                    continue;
                }

                try
                {
                    await using var command = dataSource.CreateCommand("select pg_notify(@channel, @payload)");
                    command.Parameters.AddWithValue("channel", ChannelName);
                    command.Parameters.AddWithValue("payload", payload);
                    await command.ExecuteNonQueryAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Failed to relay realtime event {EventType}; delivering locally only.", @event.EventType);
                    _local.DeliverLocal(@event);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ListenAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(stoppingToken).ConfigureAwait(false);
                connection.Notification += (_, args) => Dispatch(args.Payload);

                await using (var listen = new NpgsqlCommand($"listen {ChannelName}", connection))
                {
                    await listen.ExecuteNonQueryAsync(stoppingToken).ConfigureAwait(false);
                }

                while (!stoppingToken.IsCancellationRequested)
                {
                    await connection.WaitAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Realtime listener disconnected; retrying in {Delay}.", ReconnectDelay);
                try
                {
                    await Task.Delay(ReconnectDelay, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private void Dispatch(string payload)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(payload, JsonOptions);
            if (envelope is null || envelope.OrganizationId == Guid.Empty || string.IsNullOrWhiteSpace(envelope.EventType))
            {
                return;
            }

            _local.DeliverLocal(new RealtimeEvent(envelope.OrganizationId, envelope.EventType, envelope.Data, envelope.TimestampUtc));
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Ignoring malformed realtime notification.");
        }
    }

    private sealed record Envelope(Guid OrganizationId, string EventType, JsonElement Data, DateTimeOffset TimestampUtc);
}
