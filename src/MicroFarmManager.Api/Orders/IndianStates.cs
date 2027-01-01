using System.Collections.Frozen;

namespace MicroFarmManager.Api.Orders;

/// <summary>
/// The states of India with their GST codes, and the state a PIN code is in. The panel has the same list in
/// <c>lib/indian-states.ts</c>: change them together.
/// </summary>
internal static class IndianStates
{
    /// <summary>Each state as GST spells it, its GST code, and the short codes online stores use.</summary>
    private static readonly (string Name, string Code, string[] Short)[] States =
    [
        ("Jammu and Kashmir", "01", ["JK"]), ("Himachal Pradesh", "02", ["HP"]), ("Punjab", "03", ["PB"]), ("Chandigarh", "04", ["CH"]),
        ("Uttarakhand", "05", ["UK", "UT", "UA"]), ("Haryana", "06", ["HR"]), ("Delhi", "07", ["DL"]), ("Rajasthan", "08", ["RJ"]),
        ("Uttar Pradesh", "09", ["UP"]), ("Bihar", "10", ["BR"]), ("Sikkim", "11", ["SK"]), ("Arunachal Pradesh", "12", ["AR"]),
        ("Nagaland", "13", ["NL"]), ("Manipur", "14", ["MN"]), ("Mizoram", "15", ["MZ"]), ("Tripura", "16", ["TR"]),
        ("Meghalaya", "17", ["ML"]), ("Assam", "18", ["AS"]), ("West Bengal", "19", ["WB"]), ("Jharkhand", "20", ["JH"]),
        ("Odisha", "21", ["OR", "OD"]), ("Chhattisgarh", "22", ["CT", "CG"]), ("Madhya Pradesh", "23", ["MP"]), ("Gujarat", "24", ["GJ"]),
        ("Dadra and Nagar Haveli and Daman and Diu", "26", ["DH", "DN", "DD"]), ("Maharashtra", "27", ["MH"]), ("Karnataka", "29", ["KA"]),
        ("Goa", "30", ["GA"]), ("Lakshadweep", "31", ["LD"]), ("Kerala", "32", ["KL"]), ("Tamil Nadu", "33", ["TN"]),
        ("Puducherry", "34", ["PY"]), ("Andaman and Nicobar Islands", "35", ["AN"]), ("Telangana", "36", ["TS", "TG"]),
        ("Andhra Pradesh", "37", ["AP"]), ("Ladakh", "38", ["LA"]),
    ];

    private static readonly (string Written, string Name)[] OtherSpellings =
    [
        ("Orissa", "Odisha"), ("Pondicherry", "Puducherry"), ("Uttaranchal", "Uttarakhand"), ("New Delhi", "Delhi"), ("NCT of Delhi", "Delhi"),
        ("Tamilnadu", "Tamil Nadu"), ("Telengana", "Telangana"), ("Chattisgarh", "Chhattisgarh"),
        ("Andaman and Nicobar", "Andaman and Nicobar Islands"), ("Dadra and Nagar Haveli", "Dadra and Nagar Haveli and Daman and Diu"),
        ("Daman and Diu", "Dadra and Nagar Haveli and Daman and Diu"),
    ];

    private static readonly FrozenDictionary<string, string> Codes = States.ToFrozenDictionary(s => s.Name, s => s.Code);
    private static readonly FrozenDictionary<string, string> Names = States.ToFrozenDictionary(s => s.Code, s => s.Name);

    private static readonly FrozenDictionary<string, string> Spellings = States
        .SelectMany(s => s.Short.Append(s.Name).Select(written => (written, s.Name)))
        .Concat(OtherSpellings)
        .ToFrozenDictionary(s => s.Item1, s => s.Item2, StringComparer.OrdinalIgnoreCase);

    /// <summary>Single PIN codes in another state than the rest of their district.</summary>
    private static readonly FrozenDictionary<string, string> PinExceptions = new Dictionary<string, string>
    {
        ["362520"] = "Dadra and Nagar Haveli and Daman and Diu",
        ["396210"] = "Dadra and Nagar Haveli and Daman and Diu",
        ["396220"] = "Dadra and Nagar Haveli and Daman and Diu",
        ["396230"] = "Dadra and Nagar Haveli and Daman and Diu",
        ["533464"] = "Puducherry",
        ["673310"] = "Puducherry",
    }.ToFrozenDictionary();

    /// <summary>
    /// The first three digits of a PIN code, by state. The few that two states share (160, 194, 244, 247, 262, 605 and
    /// 609) are left out: staff pick the state there, because a wrong one puts the wrong GST on a bill.
    /// </summary>
    private static readonly (int From, int To, string State)[] PinRanges =
    [
        (110, 110, "Delhi"), (121, 136, "Haryana"), (140, 159, "Punjab"), (171, 177, "Himachal Pradesh"), (180, 193, "Jammu and Kashmir"),
        (201, 243, "Uttar Pradesh"), (245, 245, "Uttar Pradesh"), (246, 246, "Uttarakhand"), (248, 249, "Uttarakhand"),
        (250, 261, "Uttar Pradesh"), (263, 263, "Uttarakhand"), (264, 285, "Uttar Pradesh"), (301, 345, "Rajasthan"), (360, 396, "Gujarat"),
        (400, 402, "Maharashtra"), (403, 403, "Goa"), (404, 445, "Maharashtra"), (450, 488, "Madhya Pradesh"), (490, 497, "Chhattisgarh"),
        (500, 509, "Telangana"), (515, 535, "Andhra Pradesh"), (560, 591, "Karnataka"), (600, 604, "Tamil Nadu"), (606, 608, "Tamil Nadu"),
        (610, 643, "Tamil Nadu"), (670, 695, "Kerala"), (700, 736, "West Bengal"), (737, 737, "Sikkim"), (738, 743, "West Bengal"),
        (744, 744, "Andaman and Nicobar Islands"), (751, 770, "Odisha"), (781, 788, "Assam"), (790, 792, "Arunachal Pradesh"),
        (793, 794, "Meghalaya"), (795, 795, "Manipur"), (796, 796, "Mizoram"), (797, 798, "Nagaland"), (799, 799, "Tripura"),
        (800, 813, "Bihar"), (814, 816, "Jharkhand"), (821, 821, "Bihar"), (822, 822, "Jharkhand"), (823, 824, "Bihar"),
        (825, 835, "Jharkhand"), (841, 855, "Bihar"),
    ];

    /// <summary>The state a six-digit PIN code is in, or null when it can't be told for sure.</summary>
    public static string? ForPin(string? pin)
    {
        var digits = pin?.Trim();
        if (digits is not { Length: 6 } || digits[0] == '0' || !digits.All(char.IsAsciiDigit))
        {
            return null;
        }

        if (PinExceptions.TryGetValue(digits, out var exception))
        {
            return exception;
        }

        if (string.CompareOrdinal(digits, "682551") >= 0 && string.CompareOrdinal(digits, "682559") <= 0)
        {
            return "Lakshadweep";
        }

        var start = int.Parse(digits[..3], System.Globalization.CultureInfo.InvariantCulture);
        return PinRanges.FirstOrDefault(r => start >= r.From && start <= r.To).State;
    }

    /// <summary>The state someone wrote, as GST spells it, or null when it isn't one.</summary>
    public static string? Find(string? written)
    {
        var plain = string.Join(' ', (written ?? string.Empty).Replace("&", " and ", StringComparison.Ordinal)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Spellings.GetValueOrDefault(plain);
    }

    /// <summary>The two digits GST has for a state, which a GST number starts with.</summary>
    public static string? CodeOf(string? state) => Find(state) is { } name ? Codes[name] : null;

    public static string? OfCode(string? code) => code is null ? null : Names.GetValueOrDefault(code);

    /// <summary>The state of an address: the one written on it, or else the one its PIN code is in.</summary>
    public static string? Of(string? state, string? pin) => Find(state) ?? ForPin(pin);
}
