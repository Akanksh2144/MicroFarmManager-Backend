using System.Globalization;
using System.Text.RegularExpressions;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>How much is in one size: a number and a unit, and how many packs of it are sold together.</summary>
public static partial class ProductAmounts
{
    public static readonly string[] Units = ["g", "kg", "ml", "l", "piece"];

    /// <summary>"500 g", "2 x 100 g", "1 litre" or "6 pieces"; null when the size has no amount.</summary>
    public static string? Label(decimal? amount, string? unit, short packs)
    {
        if (amount is not { } value || unit is null)
        {
            return null;
        }

        var number = value.ToString("0.###", CultureInfo.InvariantCulture);
        var one = unit switch
        {
            "l" => value == 1 ? "1 litre" : $"{number} litres",
            "piece" => value == 1 ? "1 piece" : $"{number} pieces",
            _ => $"{number} {unit}",
        };
        return packs > 1 ? $"{packs} x {one}" : one;
    }

    /// <summary>500.000 as 500, the way a person would type it back.</summary>
    public static decimal Tidy(decimal amount) => amount / 1.0000000000000000000000000000m;

    /// <summary>The size name the database gives a weight in grams: 500 g, 1.5 kg, or Regular without one.</summary>
    public static string WeightLabel(decimal? grams) => grams switch
    {
        null => "Regular",
        >= 1000 => $"{(grams.Value / 1000m).ToString("0.######", CultureInfo.InvariantCulture)} kg",
        _ => $"{grams.Value.ToString("0.###", CultureInfo.InvariantCulture)} g",
    };

    /// <summary>
    /// Reads an amount the way people type it: 500g, 1.5 KG, 250 ml, 1 litre, 2 x 100 g, pack of 6.
    /// Anything else, such as "Large", isn't an amount.
    /// </summary>
    public static bool TryRead(string? text, out decimal amount, out string unit, out short packs)
    {
        amount = 0;
        unit = "g";
        packs = 1;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var match = AmountPattern().Match(text.Trim());
        if (!match.Success)
        {
            var pack = PackPattern().Match(text.Trim());
            return pack.Success && TryNumber(pack.Groups["n"].Value, out amount) && Set("piece", out unit);
        }

        if (!TryNumber(match.Groups["n"].Value, out amount))
        {
            return false;
        }

        if (match.Groups["p"].Success)
        {
            if (!short.TryParse(match.Groups["p"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out packs) || packs is < 1 or > 999)
            {
                return false;
            }
        }

        return Set(match.Groups["u"].Value.ToLowerInvariant() switch
        {
            "kg" or "kgs" or "kilo" or "kilos" or "kilogram" or "kilograms" => "kg",
            "ml" or "millilitre" or "millilitres" or "milliliter" or "milliliters" => "ml",
            "l" or "ltr" or "ltrs" or "litre" or "litres" or "liter" or "liters" => "l",
            "piece" or "pieces" or "pc" or "pcs" or "nos" or "count" or "ct" => "piece",
            _ => "g",
        }, out unit);
    }

    private static bool Set(string value, out string unit)
    {
        unit = value;
        return true;
    }

    private static bool TryNumber(string text, out decimal value) =>
        decimal.TryParse(text.Replace(",", ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
        && value is > 0 and < 10_000_000
        && decimal.Round(value, 3) == value;

    [GeneratedRegex(
        @"^(?:(?<p>\d{1,3})\s*[x×*]\s*)?(?<n>\d[\d,]*(?:\.\d+)?)\s*(?<u>kilograms?|kilos?|kgs?|grams?|gms?|gm|g|millilit(?:re|er)s?|ml|lit(?:re|er)s?|ltrs?|l|pieces?|pcs?|nos|count|ct)\.?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AmountPattern();

    [GeneratedRegex(@"^(?:pack|set|box) of (?<n>\d{1,4})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PackPattern();
}
