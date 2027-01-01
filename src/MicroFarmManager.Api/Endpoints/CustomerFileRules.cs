using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using IndianStates = MicroFarmManager.Api.Integrations.IndianStates;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>One row of a file of customers, as it was typed. The panel only says which column is which.</summary>
/// <param name="Row">The row in the file, as Excel shows it.</param>
/// <param name="OtherPhone">Shopify keeps a second number with the address.</param>
/// <param name="Offers">Whether they agreed to offers on WhatsApp. Never the answer about emails or SMS.</param>
/// <param name="PastOrders">How many orders they had in the shop the file came from.</param>
public sealed record CustomerFileLine(
    int Row,
    string? Name = null,
    string? FirstName = null,
    string? LastName = null,
    string? Phone = null,
    string? OtherPhone = null,
    string? Email = null,
    string? Company = null,
    string? Gst = null,
    string? Line1 = null,
    string? Line2 = null,
    string? City = null,
    string? State = null,
    string? Postal = null,
    string? Country = null,
    string? Note = null,
    string? Offers = null,
    string? PastOrders = null,
    string? PastSpent = null);

/// <param name="Details">What to save, by the names <c>customer_import_rows.details</c> uses. Null when there is nobody in the row.</param>
/// <param name="Problems">What was left out, in the words of <c>customer_import_rows.problems</c>.</param>
internal sealed record CustomerFilePerson(JsonObject? Details, IReadOnlyList<string> Problems);

/// <summary>Tidies up a row of a file. A part that can't be used is left out and named, and the rest still comes in.</summary>
internal static partial class CustomerFileRules
{
    public const string Nobody = "nobody";
    private const string BadPhone = "bad_phone";
    private const string BadEmail = "bad_email";
    private const string BadGst = "bad_gst";
    private const string BadCountry = "bad_country";
    private const string India = "IN";
    private const int MaxNote = 2000;
    private const decimal MaxPastSpent = 9_999_999_999m;

    private static readonly string[] Empties = ["-", "--", "—", "n/a", "#n/a", "null"];
    private static readonly string[] Yeses = ["yes", "y", "true", "1", "agreed", "subscribed", "opted in"];
    private static readonly string[] Nos = ["no", "n", "false", "0", "no to offers", "unsubscribed", "opted out"];

    /// <summary>Countries people write out. A two-letter code works for every country.</summary>
    private static readonly Dictionary<string, string> Countries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["India"] = India, ["Bharat"] = India, ["IND"] = India,
        ["United States"] = "US", ["United States of America"] = "US", ["USA"] = "US",
        ["United Kingdom"] = "GB", ["UK"] = "GB", ["Great Britain"] = "GB", ["England"] = "GB",
        ["United Arab Emirates"] = "AE", ["UAE"] = "AE", ["Saudi Arabia"] = "SA", ["Qatar"] = "QA", ["Kuwait"] = "KW", ["Oman"] = "OM",
        ["Bahrain"] = "BH", ["Singapore"] = "SG", ["Malaysia"] = "MY", ["Sri Lanka"] = "LK", ["Nepal"] = "NP", ["Bhutan"] = "BT",
        ["Bangladesh"] = "BD", ["Canada"] = "CA", ["Australia"] = "AU", ["New Zealand"] = "NZ", ["Germany"] = "DE", ["France"] = "FR",
        ["Ireland"] = "IE", ["Netherlands"] = "NL",
    };

    /// <param name="fromShopify">Shopify writes "no" for everyone who was never asked, so its no isn't an answer.</param>
    /// <param name="brandCountry">The country of a row that doesn't say.</param>
    public static CustomerFilePerson Read(CustomerFileLine line, bool fromShopify, string brandCountry)
    {
        var problems = new List<string>();
        var country = brandCountry;
        if (Text(line.Country) is { } typedCountry)
        {
            if (CountryCode(typedCountry) is { } code)
            {
                country = code;
            }
            else
            {
                problems.Add(BadCountry);
            }
        }

        var phones = new List<string>();
        var badPhone = false;
        foreach (var typed in PhonesIn(line.Phone).Concat(PhonesIn(line.OtherPhone)))
        {
            if (Phone(typed, country) is not { } phone)
            {
                badPhone = true;
            }
            else if (!phones.Contains(phone))
            {
                phones.Add(phone);
            }
        }

        if (badPhone && phones.Count == 0)
        {
            problems.Insert(0, BadPhone);
        }

        var email = Text(line.Email)?.ToLowerInvariant();
        if (email is not null && (email.Length > 255 || !EmailPattern().IsMatch(email)))
        {
            problems.Add(BadEmail);
            email = null;
        }

        var gst = Text(line.Gst);
        if (gst is not null && country == India)
        {
            gst = Spaces().Replace(gst, string.Empty).ToUpperInvariant();
            if (!Gstin.IsValid(gst))
            {
                problems.Add(BadGst);
                gst = null;
            }
        }

        var company = Text(line.Company, 150);
        var name = Text($"{Text(line.FirstName)} {Text(line.LastName)}", 150) ?? Text(line.Name, 150) ?? company ?? Clip(email, 150) ?? phones.FirstOrDefault();
        if (name is null)
        {
            // An email alone that can't be used is no more a person than an empty row.
            return new CustomerFilePerson(null, [Nobody, .. problems]);
        }

        var others = phones.Skip(1).ToList();
        var note = string.Join('\n', new[] { Text(line.Note), others.Count > 0 ? $"Other phone: {string.Join(", ", others)}" : null }.OfType<string>());
        var pastOrders = Number(line.PastOrders) is { } orders and >= 1m ? (int)Math.Min(orders, 1_000_000m) : (int?)null;
        var details = new JsonObject
        {
            ["name"] = name,
            ["phone"] = phones.FirstOrDefault(),
            ["email"] = email,
            ["company"] = company,
            ["gst"] = Clip(gst, 50),
            ["line1"] = Text(line.Line1, 255),
            ["line2"] = Text(line.Line2, 255),
            ["city"] = Text(line.City, 100),
            ["state"] = State(Text(line.State, 100), country),
            ["postal"] = Text(WholeNumber().Replace(line.Postal?.Trim() ?? string.Empty, "$1"), 20),
            ["country"] = country,
            ["note"] = note.Length > 0 ? Clip(note, MaxNote) : null,
            ["offers"] = Offers(line.Offers, fromShopify),
            ["past_orders"] = pastOrders,
            ["past_spent"] = pastOrders is null ? null : Math.Round(Math.Clamp(Number(line.PastSpent) ?? 0m, 0m, MaxPastSpent), 2),
        };
        return new CustomerFilePerson(details, problems);
    }

    /// <summary>
    /// A phone number as we save it, or null when it isn't one. An Indian number may come with spaces, a 0 or 91 in
    /// front, or the way a spreadsheet mangles it. Another country's number needs its + and code.
    /// </summary>
    internal static string? Phone(string typed, string country)
    {
        var text = WholeNumber().Replace(typed.Trim().TrimStart('\'').Trim(), "$1");
        if (Scientific().IsMatch(text))
        {
            // 9.848012345E+09 still has every digit. 9.848E+09 lost some.
            var kept = text[..text.IndexOfAny(['e', 'E'])].Count(char.IsAsciiDigit);
            if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                || number.ToString("0", CultureInfo.InvariantCulture) is not { } whole
                || kept != whole.Length)
            {
                return null;
            }

            text = whole;
        }

        if (!PhoneCharacters().IsMatch(text))
        {
            return null;
        }

        var digits = new string([.. text.Where(char.IsAsciiDigit)]);
        var hasCode = text.StartsWith('+');
        if (!hasCode && digits.StartsWith("00", StringComparison.Ordinal))
        {
            (hasCode, digits) = (true, digits[2..]);
        }

        if (digits.Length < 7 || digits[^7..].Distinct().Count() == 1)
        {
            return null;
        }

        if (hasCode ? digits.StartsWith("91", StringComparison.Ordinal) : country == India)
        {
            // Without 0 or 91 in front, only a mobile number is sure to be one.
            var (national, sure) = digits.Length switch
            {
                10 when !hasCode => (digits, false),
                11 when !hasCode && digits[0] == '0' => (digits[1..], true),
                12 when digits.StartsWith("91", StringComparison.Ordinal) => (digits[2..], true),
                13 when digits.StartsWith("910", StringComparison.Ordinal) => (digits[3..], true),
                _ => (null, false),
            };
            return national is not null && (national[0] is >= '6' and <= '9' || (sure && national[0] != '0')) ? $"+91{national}" : null;
        }

        return hasCode
            ? digits.Length is >= 8 and <= 15 && digits[0] != '0' ? $"+{digits}" : null
            : digits.Length <= 15 ? text : null;
    }

    private static IEnumerable<string> PhonesIn(string? typed) =>
        Text(typed) is { } text ? text.Split(['/', ',', ';', '|', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];

    private static string? CountryCode(string typed) =>
        Countries.TryGetValue(typed, out var code) ? code
            : typed.Length == 2 && typed.All(char.IsAsciiLetter) ? typed.ToUpperInvariant()
            : null;

    /// <summary>Shopify writes a state as a code. Ours are written out.</summary>
    private static string? State(string? typed, string country) =>
        country == India && IndianStates.Code(typed) is { } code ? IndianStates.All.First(s => s.Code == code).Name : typed;

    private static bool? Offers(string? typed, bool fromShopify) =>
        Text(typed)?.ToLowerInvariant() is not { } answer ? null
            : Yeses.Contains(answer) ? true
            : Nos.Contains(answer) && !fromShopify ? false
            : null;

    private static decimal? Number(string? typed) =>
        Text(typed) is { } text
        && decimal.TryParse(NotNumber().Replace(text, string.Empty), NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>What a cell says, without the ' Shopify puts before a number. Null when it's empty or says there's nothing.</summary>
    private static string? Text(string? typed, int max = int.MaxValue)
    {
        var text = EndpointHelpers.TrimOrNull(typed?.Replace("\0", string.Empty).Trim().TrimStart('\''));
        return text is null || Empties.Contains(text.ToLowerInvariant()) ? null : Clip(text, max);
    }

    private static string? Clip(string? text, int max)
    {
        if (text is null || text.Length <= max)
        {
            return text;
        }

        // Never half of a letter that takes two places, such as an emoji.
        var end = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..end].TrimEnd();
    }

    [GeneratedRegex(@"^([0-9]+)\.0+$")]
    private static partial Regex WholeNumber();

    [GeneratedRegex(@"^[0-9](\.[0-9]+)?[eE]\+?[0-9]{1,2}$")]
    private static partial Regex Scientific();

    [GeneratedRegex(@"^\+?[0-9\s().\-]+$")]
    private static partial Regex PhoneCharacters();

    [GeneratedRegex(@"^[a-z0-9._%+'-]+@[a-z0-9.-]+\.[a-z]{2,}$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^[^0-9\-]+|[^0-9.\-]")]
    private static partial Regex NotNumber();
}
