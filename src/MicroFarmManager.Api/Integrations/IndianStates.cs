using System.Text;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Indian states and union territories by the two-letter codes Zoho Books uses for GST
/// place of supply, read from what farms type into address fields ("Karnataka", "KA",
/// "IN-KA", "Orissa") and from the first two digits of a GSTIN.
/// </summary>
public static class IndianStates
{
    public sealed record State(string Code, string Name, string GstinPrefix);

    public static readonly IReadOnlyList<State> All =
    [
        new("AN", "Andaman and Nicobar Islands", "35"),
        new("AD", "Andhra Pradesh", "37"),
        new("AR", "Arunachal Pradesh", "12"),
        new("AS", "Assam", "18"),
        new("BR", "Bihar", "10"),
        new("CH", "Chandigarh", "04"),
        new("CG", "Chhattisgarh", "22"),
        new("DN", "Dadra and Nagar Haveli and Daman and Diu", "26"),
        new("DL", "Delhi", "07"),
        new("GA", "Goa", "30"),
        new("GJ", "Gujarat", "24"),
        new("HR", "Haryana", "06"),
        new("HP", "Himachal Pradesh", "02"),
        new("JK", "Jammu and Kashmir", "01"),
        new("JH", "Jharkhand", "20"),
        new("KA", "Karnataka", "29"),
        new("KL", "Kerala", "32"),
        new("LA", "Ladakh", "38"),
        new("LD", "Lakshadweep", "31"),
        new("MP", "Madhya Pradesh", "23"),
        new("MH", "Maharashtra", "27"),
        new("MN", "Manipur", "14"),
        new("ML", "Meghalaya", "17"),
        new("MZ", "Mizoram", "15"),
        new("NL", "Nagaland", "13"),
        new("OD", "Odisha", "21"),
        new("PY", "Puducherry", "34"),
        new("PB", "Punjab", "03"),
        new("RJ", "Rajasthan", "08"),
        new("SK", "Sikkim", "11"),
        new("TN", "Tamil Nadu", "33"),
        new("TS", "Telangana", "36"),
        new("TR", "Tripura", "16"),
        new("UP", "Uttar Pradesh", "09"),
        new("UK", "Uttarakhand", "05"),
        new("WB", "West Bengal", "19"),
    ];

    private static readonly Dictionary<string, string> ByCode = All.ToDictionary(s => s.Code, s => s.Code, StringComparer.Ordinal);

    private static readonly Dictionary<string, string> ByGstinPrefix = All.ToDictionary(s => s.GstinPrefix, s => s.Code, StringComparer.Ordinal);

    /// <summary>ISO 3166-2:IN codes that differ from Zoho's.</summary>
    private static readonly Dictionary<string, string> IsoAliases = new(StringComparer.Ordinal)
    {
        ["AP"] = "AD",
        ["TG"] = "TS",
        ["UT"] = "UK",
        ["CT"] = "CG",
        ["OR"] = "OD",
        ["DH"] = "DN",
        ["DD"] = "DN",
    };

    private static readonly Dictionary<string, string> ByName = BuildNames();

    public static bool IsCode(string? code) => code is not null && ByCode.ContainsKey(code);

    /// <summary>The Zoho state code for a typed state, or null when it isn't recognisably Indian.</summary>
    public static string? Code(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var upper = value.Trim().ToUpperInvariant();
        if (upper.StartsWith("IN-", StringComparison.Ordinal))
        {
            upper = upper[3..];
        }

        if (upper.Length == 2)
        {
            return ByCode.TryGetValue(upper, out var code) ? code : IsoAliases.GetValueOrDefault(upper);
        }

        return ByName.GetValueOrDefault(Normalize(value));
    }

    /// <summary>The state a GSTIN is registered in, from its first two digits.</summary>
    public static string? FromGstin(string? gstin) =>
        NormalizeGstin(gstin) is { } valid ? ByGstinPrefix.GetValueOrDefault(valid[..2]) : null;

    /// <summary>A GSTIN in its 15-character upper-case form, or null when it doesn't look like one.</summary>
    public static string? NormalizeGstin(string? gstin)
    {
        if (string.IsNullOrWhiteSpace(gstin))
        {
            return null;
        }

        var compact = new string(gstin.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return compact.Length == 15 && char.IsAsciiDigit(compact[0]) && char.IsAsciiDigit(compact[1]) && compact.All(char.IsAsciiLetterOrDigit)
            ? compact
            : null;
    }

    private static Dictionary<string, string> BuildNames()
    {
        var names = All.ToDictionary(s => Normalize(s.Name), s => s.Code, StringComparer.Ordinal);
        foreach (var (alias, code) in new[]
        {
            ("Orissa", "OD"), ("Pondicherry", "PY"), ("Uttaranchal", "UK"), ("Chattisgarh", "CG"), ("New Delhi", "DL"),
            ("NCT of Delhi", "DL"), ("National Capital Territory of Delhi", "DL"), ("Jammu & Kashmir", "JK"),
            ("Andaman & Nicobar Islands", "AN"), ("Andaman and Nicobar", "AN"), ("Daman and Diu", "DN"), ("Dadra and Nagar Haveli", "DN"),
            ("Tamilnadu", "TN"), ("Telengana", "TS"),
        })
        {
            names[Normalize(alias)] = code;
        }

        return names;
    }

    private static string Normalize(string value)
    {
        var text = value.Replace("&", " and ", StringComparison.Ordinal).ToLowerInvariant();
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsAsciiLetter(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
