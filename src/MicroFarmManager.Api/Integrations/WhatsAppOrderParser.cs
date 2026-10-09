using System.Globalization;
using System.Text.RegularExpressions;

namespace MicroFarmManager.Api.Integrations;

public sealed record CatalogProduct(Guid Id, string Name, string? Sku);

/// <param name="Phrase">The customer's wording for the product, normalized; the key for phrase mappings.</param>
/// <param name="ProductId">Null when no single product matched; the farm picks one while reviewing.</param>
public sealed record ParsedOrderLine(string Phrase, decimal Quantity, Guid? ProductId);

public sealed record ParsedOrder(IReadOnlyList<ParsedOrderLine> Lines, DateOnly? RequestedDate);

/// <summary>
/// Reads a free-text WhatsApp order ("2 basil 100g and 3 sunflower for saturday")
/// into quantities, product phrases and a delivery date. Deterministic on purpose:
/// every result is reviewed by the farm before it becomes an order, and phrases the
/// farm resolves are remembered as mappings, so the catalogue match only needs to
/// be right when it is unambiguous.
/// </summary>
public static partial class WhatsAppOrderParser
{
    public const int MaxPhraseLength = 120;
    private const int MaxLines = 50;
    private const decimal MaxQuantity = 999m;

    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal)
    {
        "hi", "hii", "hello", "hey", "namaste", "namaskar", "good", "morning", "afternoon", "evening",
        "please", "pls", "plz", "kindly", "i", "we", "me", "us", "my", "our", "want", "wanted", "need",
        "needs", "would", "like", "to", "order", "orders", "send", "sending", "deliver", "delivery",
        "can", "could", "you", "u", "get", "give", "some", "more", "also", "the", "a", "an", "for", "on",
        "by", "of", "with", "is", "are", "will", "be", "this", "next", "week", "bhaiya", "bhai", "ji",
        "sir", "madam", "mam", "thanks", "thank", "thx", "ty", "ok", "okay", "required", "require",
        "chahiye", "bhejo", "bhej", "dena", "de", "x", "am", "pm", "have", "has", "and", "aur", "qty",
        "quantity", "pack", "packs", "packet", "packets", "pkt", "pkts", "box", "boxes", "tray", "trays",
        "pc", "pcs", "piece", "pieces", "nos", "no", "unit", "units", "bunch", "bunches", "punnet", "punnets",
    };

    private static readonly Dictionary<string, decimal> NumberWords = new(StringComparer.Ordinal)
    {
        ["one"] = 1,
        ["two"] = 2,
        ["three"] = 3,
        ["four"] = 4,
        ["five"] = 5,
        ["six"] = 6,
        ["seven"] = 7,
        ["eight"] = 8,
        ["nine"] = 9,
        ["ten"] = 10,
        ["eleven"] = 11,
        ["twelve"] = 12,
        ["dozen"] = 12,
        ["ek"] = 1,
        ["do"] = 2,
        ["teen"] = 3,
        ["char"] = 4,
        ["chaar"] = 4,
        ["paanch"] = 5,
        ["panch"] = 5,
        ["chhe"] = 6,
        ["che"] = 6,
        ["saat"] = 7,
        ["aath"] = 8,
        ["nau"] = 9,
        ["das"] = 10,
    };

    private static readonly Dictionary<string, DayOfWeek> Weekdays = new(StringComparer.Ordinal)
    {
        ["monday"] = DayOfWeek.Monday,
        ["mon"] = DayOfWeek.Monday,
        ["tuesday"] = DayOfWeek.Tuesday,
        ["tues"] = DayOfWeek.Tuesday,
        ["tue"] = DayOfWeek.Tuesday,
        ["wednesday"] = DayOfWeek.Wednesday,
        ["wed"] = DayOfWeek.Wednesday,
        ["thursday"] = DayOfWeek.Thursday,
        ["thurs"] = DayOfWeek.Thursday,
        ["thur"] = DayOfWeek.Thursday,
        ["thu"] = DayOfWeek.Thursday,
        ["friday"] = DayOfWeek.Friday,
        ["fri"] = DayOfWeek.Friday,
        ["saturday"] = DayOfWeek.Saturday,
        ["sat"] = DayOfWeek.Saturday,
        ["sunday"] = DayOfWeek.Sunday,
        ["sun"] = DayOfWeek.Sunday,
    };

    public static ParsedOrder Parse(
        string text,
        IReadOnlyList<CatalogProduct> catalog,
        IReadOnlyDictionary<string, Guid> mappings,
        DateOnly today)
    {
        var normalized = text.ToLowerInvariant().Replace('×', 'x').Replace('’', '\'');
        var (requestedDate, withoutDates) = ExtractDate(normalized, today);

        var products = catalog.Select(p => new ProductTokens(p, Tokens(NormalizeUnits(p.Name)))).ToList();
        var byId = catalog.ToDictionary(p => p.Id);
        var lines = new List<ParsedOrderLine>();

        var segments = SegmentSplitter().Split(ConjunctionPattern().Replace(withoutDates, ","));
        foreach (var segment in segments)
        {
            if (ParseSegment(segment) is not { } parsed)
            {
                continue;
            }

            var productId = mappings.TryGetValue(parsed.Phrase, out var mapped) && byId.ContainsKey(mapped)
                ? mapped
                : Match(parsed.Phrase, products);

            var existing = productId is null ? -1 : lines.FindIndex(l => l.ProductId == productId);
            if (existing >= 0)
            {
                lines[existing] = lines[existing] with { Quantity = lines[existing].Quantity + parsed.Quantity };
            }
            else if (lines.Count < MaxLines)
            {
                lines.Add(new ParsedOrderLine(parsed.Phrase, parsed.Quantity, productId));
            }
        }

        return new ParsedOrder(lines, requestedDate);
    }

    /// <summary>Lower-cases and collapses whitespace so a saved mapping matches the phrase the parser produces.</summary>
    public static string? NormalizePhrase(string? phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase))
        {
            return null;
        }

        var value = string.Join(' ', phrase.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return value.Length is 0 or > MaxPhraseLength ? null : value;
    }

    private static (string Phrase, decimal Quantity)? ParseSegment(string segment)
    {
        var text = NormalizeUnits(segment);
        text = LeadingMultiplier().Replace(text, "$1 ");
        text = TrailingMultiplier().Replace(text, " $1");
        var tokens = TokenPattern().Matches(text).Select(m => m.Value).ToList();

        decimal? quantity = null;
        var numberIndex = tokens.FindIndex(t => NumberPattern().IsMatch(t)
            && decimal.TryParse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
            && n > 0 && n <= MaxQuantity);
        if (numberIndex >= 0)
        {
            quantity = decimal.Parse(tokens[numberIndex], CultureInfo.InvariantCulture);
            tokens.RemoveAt(numberIndex);
        }
        else
        {
            for (var i = 0; i < tokens.Count; i++)
            {
                if (!NumberWords.TryGetValue(tokens[i], out var word))
                {
                    continue;
                }

                // "do you have basil?" is a question, not two of something.
                if (tokens[i] == "do" && (i + 1 >= tokens.Count || tokens[i + 1] is "you" or "u"))
                {
                    continue;
                }

                quantity = word;
                tokens.RemoveAt(i);
                break;
            }
        }

        var words = tokens.Where(t => !Filler.Contains(t)).ToList();
        if (words.Count == 0 || words.All(t => NumberPattern().IsMatch(t)))
        {
            return null;
        }

        var phrase = string.Join(' ', words);
        if (phrase.Length > MaxPhraseLength)
        {
            phrase = phrase[..MaxPhraseLength].TrimEnd();
        }

        return (phrase, quantity ?? 1m);
    }

    private static Guid? Match(string phrase, List<ProductTokens> products)
    {
        var compact = NonAlphanumeric().Replace(phrase, string.Empty);
        var sku = products.FirstOrDefault(p => p.Product.Sku is { Length: > 0 } s
            && NonAlphanumeric().Replace(s.ToLowerInvariant(), string.Empty) == compact);
        if (sku is not null)
        {
            return sku.Product.Id;
        }

        var wanted = Tokens(phrase);
        if (wanted.Words.Count == 0)
        {
            return null;
        }

        var scored = new List<(Guid Id, double Score)>();
        foreach (var product in products)
        {
            if (product.Tokens.Words.Count == 0 || !wanted.Sizes.All(product.Tokens.Sizes.Contains))
            {
                continue;
            }

            var overlap = wanted.Words.Count(w => product.Tokens.Words.Any(p => SameWord(w, p)));
            var coverage = (double)overlap / wanted.Words.Count;
            if (overlap == 0 || coverage < 0.5)
            {
                continue;
            }

            var precision = (double)product.Tokens.Words.Count(p => wanted.Words.Any(w => SameWord(w, p))) / product.Tokens.Words.Count;
            scored.Add((product.Product.Id, coverage + (0.1 * precision)));
        }

        if (scored.Count == 0)
        {
            return null;
        }

        var ranked = scored.OrderByDescending(s => s.Score).ToList();
        return ranked.Count == 1 || ranked[0].Score - ranked[1].Score > 0.001 ? ranked[0].Id : null;
    }

    private static bool SameWord(string a, string b) =>
        a == b || (a.Length >= 4 && b.Length >= 4 && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal)));

    private static (DateOnly? Date, string Text) ExtractDate(string text, DateOnly today)
    {
        var candidates = new List<(int Index, DateOnly Date)>();
        foreach (Match match in DatePattern().Matches(text))
        {
            DateOnly? date = match.Groups["word"].Success
                ? match.Groups["word"].Value switch
                {
                    "today" or "tonight" or "aaj" => today,
                    "day after tomorrow" or "parso" => today.AddDays(2),
                    "tomorrow" or "tmrw" or "tmr" or "tomorow" or "tommorow" or "tommorrow" or "kal" => today.AddDays(1),
                    var day when Weekdays.TryGetValue(day, out var dow) => NextWeekday(today, dow),
                    _ => null,
                }
                : NumericDate(match, today);
            if (date is { } value)
            {
                candidates.Add((match.Index, value));
            }
        }

        var stripped = DatePattern().Replace(text, " ");
        return candidates.Count == 0 ? (null, stripped) : (candidates.MinBy(c => c.Index).Date, stripped);
    }

    private static DateOnly NextWeekday(DateOnly today, DayOfWeek day)
    {
        var ahead = ((int)day - (int)today.DayOfWeek + 7) % 7;
        return today.AddDays(ahead == 0 ? 7 : ahead);
    }

    private static DateOnly? NumericDate(Match match, DateOnly today)
    {
        var day = int.Parse(match.Groups["day"].Value, CultureInfo.InvariantCulture);
        var month = int.Parse(match.Groups["month"].Value, CultureInfo.InvariantCulture);
        var year = today.Year;
        if (match.Groups["year"].Success)
        {
            year = int.Parse(match.Groups["year"].Value, CultureInfo.InvariantCulture);
            if (year < 100)
            {
                year += 2000;
            }
        }

        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            return null;
        }

        var date = new DateOnly(year, month, day);
        return date < today && !match.Groups["year"].Success ? date.AddYears(1) : date;
    }

    private static string NormalizeUnits(string text) =>
        WeightPattern().Replace(text.ToLowerInvariant(), m =>
        {
            var unit = m.Groups[2].Value;
            var suffix = unit switch
            {
                _ when unit.StartsWith('k') => "kg",
                _ when unit.StartsWith('m') => "ml",
                _ when unit.StartsWith("lb", StringComparison.Ordinal) => "lb",
                _ when unit.StartsWith('l') => "l",
                _ when unit.StartsWith('o') => "oz",
                _ => "g",
            };
            return $" {m.Groups[1].Value}{suffix} ";
        });

    private static PhraseTokens Tokens(string text)
    {
        var words = new List<string>();
        var sizes = new List<string>();
        foreach (Match match in TokenPattern().Matches(NormalizeUnits(text)))
        {
            var token = match.Value;
            if (SizeToken().IsMatch(token))
            {
                sizes.Add(token);
            }
            else if (!NumberPattern().IsMatch(token) && !Filler.Contains(token))
            {
                words.Add(token.Length > 3 && token.EndsWith('s') && !token.EndsWith("ss", StringComparison.Ordinal) ? token[..^1] : token);
            }
        }

        return new PhraseTokens(words.Distinct().ToList(), sizes.Distinct().ToList());
    }

    private sealed record PhraseTokens(List<string> Words, List<string> Sizes);

    private sealed record ProductTokens(CatalogProduct Product, PhraseTokens Tokens);

    [GeneratedRegex(@"[\r\n;,]+|(?<=\s|^)[-•*]+(?=\s)")]
    private static partial Regex SegmentSplitter();

    [GeneratedRegex(@"\s+(?:and|aur|n)\s+|\s*[&+]\s*")]
    private static partial Regex ConjunctionPattern();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(kgs?|kilos?|kilograms?|grams?|gms?|gm|gr|g|ml|ltrs?|litres?|liters?|l|oz|lbs?)\b")]
    private static partial Regex WeightPattern();

    [GeneratedRegex(@"^\d+(?:\.\d+)?(?:kg|g|ml|l|oz|lb)$")]
    private static partial Regex SizeToken();

    [GeneratedRegex(@"\b(\d+)\s*x(?=\s|$)")]
    private static partial Regex LeadingMultiplier();

    [GeneratedRegex(@"\bx\s*(\d+)\b")]
    private static partial Regex TrailingMultiplier();

    [GeneratedRegex(@"[a-z0-9]+(?:\.[0-9]+)?(?:kg|g|ml|l|oz|lb)?")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"^\d+(?:\.\d+)?$")]
    private static partial Regex NumberPattern();

    [GeneratedRegex("[^a-z0-9]")]
    private static partial Regex NonAlphanumeric();

    [GeneratedRegex(@"\b(?:(?<word>day after tomorrow|today|tonight|aaj|parso|tomorrow|tomorow|tommorow|tommorrow|tmrw|tmr|kal|monday|mon|tuesday|tues|tue|wednesday|wed|thursday|thurs|thur|thu|friday|fri|saturday|sat|sunday|sun)|(?<day>\d{1,2})/(?<month>\d{1,2})(?:/(?<year>\d{2}|\d{4}))?)\b")]
    private static partial Regex DatePattern();
}
