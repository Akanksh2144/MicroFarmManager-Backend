using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace MicroFarmManager.Api.Json;

/// <summary>
/// Order numbers are stored lower-case (sales_orders checks it) and read upper-case:
/// t261008-k4m goes out as T261008-K4M. Every string property named orderNumber gets this
/// converter through <see cref="OrderNumberJson.Apply"/>; a property with another name opts
/// in with <c>[property: JsonConverter(typeof(OrderNumberJsonConverter))]</c>. Incoming
/// values are left alone; the endpoints that accept a number lower-case it themselves.
/// </summary>
public sealed class OrderNumberJsonConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetString();

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToUpperInvariant());
}

public static class OrderNumberJson
{
    private static readonly OrderNumberJsonConverter Converter = new();

    public static void Apply(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        foreach (var property in typeInfo.Properties)
        {
            if (property.PropertyType == typeof(string) && property.CustomConverter is null
                && string.Equals(property.Name, "orderNumber", StringComparison.Ordinal))
            {
                property.CustomConverter = Converter;
            }
        }
    }
}
