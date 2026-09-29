using System.Text;
using System.Text.Json;
using MicroFarmManager.Application.Abstractions;

namespace MicroFarmManager.Infrastructure.Realtime;

/// <summary>
/// Wire format for realtime events carried over PostgreSQL NOTIFY.
/// </summary>
internal static class RealtimeNotification
{
    public const string Channel = "mfm_realtime";

    // PostgreSQL rejects NOTIFY payloads of 8000 bytes or more.
    public const int MaxPayloadBytes = 7999;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string Encode(RealtimeEvent @event) =>
        JsonSerializer.Serialize(
            new Envelope(@event.OrganizationId, @event.EventType, JsonSerializer.SerializeToElement(@event.Data, JsonOptions), @event.TimestampUtc),
            JsonOptions);

    public static bool FitsInNotify(string payload) => Encoding.UTF8.GetByteCount(payload) <= MaxPayloadBytes;

    public static bool TryDecode(string payload, out RealtimeEvent @event)
    {
        @event = null!;

        Envelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>(payload, JsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        if (envelope is null || envelope.OrganizationId == Guid.Empty || string.IsNullOrWhiteSpace(envelope.EventType))
        {
            return false;
        }

        @event = new RealtimeEvent(envelope.OrganizationId, envelope.EventType, envelope.Data, envelope.TimestampUtc);
        return true;
    }

    private sealed record Envelope(Guid OrganizationId, string EventType, JsonElement Data, DateTimeOffset TimestampUtc);
}
