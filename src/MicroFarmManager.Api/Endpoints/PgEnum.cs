using System.Reflection;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The API speaks the same enum labels the database uses ("1020_shallow",
/// "pre_harvest_blend"), so clients never have to learn a second vocabulary.
/// C# member names are accepted too, for convenience.
/// </summary>
internal static class PgEnum
{
    public static bool TryParse<TEnum>(string? value, out TEnum result)
        where TEnum : struct, Enum
    {
        result = default;

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        foreach (var field in typeof(TEnum).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var label = field.GetCustomAttribute<PgNameAttribute>()?.PgName;

            if (string.Equals(label, value, StringComparison.OrdinalIgnoreCase)
                || string.Equals(field.Name, value, StringComparison.OrdinalIgnoreCase))
            {
                result = (TEnum)field.GetValue(null)!;
                return true;
            }
        }

        return false;
    }

    public static TEnum ParseOrDefault<TEnum>(string? value, TEnum fallback)
        where TEnum : struct, Enum =>
        TryParse<TEnum>(value, out var parsed) ? parsed : fallback;

    public static string Label<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        var field = typeof(TEnum).GetField(value.ToString());
        return field?.GetCustomAttribute<PgNameAttribute>()?.PgName ?? value.ToString()!;
    }

    public static IReadOnlyList<string> Labels<TEnum>()
        where TEnum : struct, Enum =>
        Enum.GetValues<TEnum>().Select(Label).ToList();
}
