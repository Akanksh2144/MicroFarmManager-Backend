using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MicroFarmManager.Api.Json;

/// <summary>
/// Npgsql only writes UTC <see cref="DateTimeOffset"/> values to timestamptz and
/// throws on any other offset, so every incoming timestamp is normalised to UTC
/// at the JSON boundary. System.Text.Json reuses this converter for
/// <c>DateTimeOffset?</c>.
/// </summary>
public sealed class UtcDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Expected an ISO 8601 date-time string.");
        }

        // Timestamps without an offset are read as UTC, never as server-local time.
        var text = reader.GetString();
        if (DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var value))
        {
            return value.ToUniversalTime();
        }

        throw new JsonException($"'{text}' is not a valid ISO 8601 date-time.");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}
