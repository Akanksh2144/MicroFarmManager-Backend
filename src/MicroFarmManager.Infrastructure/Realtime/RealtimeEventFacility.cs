using System.Text.Json;
using MicroFarmManager.Application.Abstractions;

namespace MicroFarmManager.Infrastructure.Realtime;

/// <summary>
/// The facility a realtime event belongs to, read from the payload's <c>facilityId</c>.
/// Events without one are organization-wide.
/// </summary>
public static class RealtimeEventFacility
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public static Guid? Of(RealtimeEvent @event)
    {
        var data = @event.Data is JsonElement element ? element : JsonSerializer.SerializeToElement(@event.Data, WebJson);
        return data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("facilityId", out var value)
            && value.ValueKind == JsonValueKind.String
            && Guid.TryParse(value.GetString(), out var facilityId)
            && facilityId != Guid.Empty
                ? facilityId
                : null;
    }
}
