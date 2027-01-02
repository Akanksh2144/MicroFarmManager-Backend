using System.Globalization;

namespace MicroFarmManager.Infrastructure.Operations;

/// <summary>Writes how much there is of something, the same way the website does.</summary>
public static class LooseText
{
    /// <summary>12 packs as 12, and 12,500 g of something loose as 12.5 kg.</summary>
    public static string Of(int units, string? looseUnit)
    {
        if (looseUnit is null)
        {
            return units.ToString(CultureInfo.InvariantCulture);
        }

        return Math.Abs(units) < 1000
            ? string.Create(CultureInfo.InvariantCulture, $"{units} {looseUnit}")
            : string.Create(CultureInfo.InvariantCulture, $"{units / 1000m:#,0.###} {(looseUnit == "g" ? "kg" : Math.Abs(units) == 1000 ? "litre" : "litres")}");
    }
}
