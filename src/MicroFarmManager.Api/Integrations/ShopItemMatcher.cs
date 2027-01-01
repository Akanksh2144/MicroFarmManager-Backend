using System.Globalization;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Endpoints;

namespace MicroFarmManager.Api.Integrations;

/// <summary>An item in the store, as far as finding its size here goes.</summary>
/// <param name="ExternalKey">What an order line for it is matched on.</param>
public sealed record ShopItemToMatch(string VariantId, string ExternalKey, string Title, string? Size, string? Sku, string? Barcode);

/// <summary>A size on sale here.</summary>
/// <param name="Label">Its options, such as "500 g". Null when the product has no sizes.</param>
/// <param name="Contents">What one pack holds, such as "500 g", when the brand filled it in.</param>
public sealed record SizeToMatch(Guid Id, string Product, string? Label, string Sku, string? Barcode, string? Contents);

/// <param name="By">One of <see cref="LinkedBy"/>.</param>
public sealed record SureMatch(string VariantId, Guid SizeId, string By);

public static class LinkedBy
{
    /// <summary>An import or an earlier order already said so.</summary>
    public const string Before = "before";
    public const string Sku = "sku";
    public const string Barcode = "barcode";
    public const string Person = "person";
}

/// <summary>
/// Finds which size here each store item is. Only what can't be anything else is linked by itself: the same item
/// as before, or a SKU or barcode that exactly one item on each side has. A name that looks alike is only offered,
/// because "Forest honey" and "Forest honey gift jar" would share their stock if we were wrong.
/// </summary>
public static partial class ShopItemMatcher
{
    /// <summary>How much of the two names has to be the same words before one is offered.</summary>
    private const double AlikeWithSize = 0.5;
    private const double AlikeWithoutSize = 0.75;

    /// <param name="items">Every item that's in the store now. They all count when deciding whether a SKU is shared.</param>
    /// <param name="open">The items that may be linked: not linked yet, and nobody decided about them.</param>
    /// <param name="sizes">Every size on sale here.</param>
    /// <param name="taken">Sizes that already are another item of this store.</param>
    /// <param name="before">What an order line with this key was before.</param>
    public static IReadOnlyList<SureMatch> Sure(
        IReadOnlyList<ShopItemToMatch> items,
        IReadOnlySet<string> open,
        IReadOnlyList<SizeToMatch> sizes,
        IReadOnlySet<Guid> taken,
        IReadOnlyDictionary<string, Guid> before)
    {
        var byId = sizes.ToDictionary(size => size.Id);
        var used = taken.ToHashSet();
        var done = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<SureMatch>();

        void Link(ShopItemToMatch item, Guid size, string by)
        {
            if (open.Contains(item.VariantId) && !done.Contains(item.VariantId) && byId.ContainsKey(size) && used.Add(size))
            {
                done.Add(item.VariantId);
                found.Add(new(item.VariantId, size, by));
            }
        }

        foreach (var (key, item) in OnlyOnes(items, item => item.ExternalKey))
        {
            if (before.TryGetValue(key, out var size))
            {
                Link(item, size, LinkedBy.Before);
            }
        }

        var bySku = OnlyOnes(sizes, size => Code(size.Sku));
        var byBarcode = OnlyOnes(sizes, size => Code(size.Barcode));
        var itemsBySku = OnlyOnes(items, item => Code(item.Sku));
        var itemsByBarcode = OnlyOnes(items, item => Code(item.Barcode));
        foreach (var (code, item) in itemsBySku)
        {
            // A barcode that says it's something else is a reason to ask.
            if (bySku.TryGetValue(code, out var size)
                && (Code(item.Barcode) is not { } barcode || !byBarcode.TryGetValue(barcode, out var other) || other.Id == size.Id))
            {
                Link(item, size.Id, LinkedBy.Sku);
            }
        }

        foreach (var (code, item) in itemsByBarcode)
        {
            if (byBarcode.TryGetValue(code, out var size)
                && (Code(item.Sku) is not { } sku || !bySku.TryGetValue(sku, out var other) || other.Id == size.Id))
            {
                Link(item, size.Id, LinkedBy.Barcode);
            }
        }

        return found;
    }

    /// <summary>The size whose name is most like it, or null when nothing comes close or two are equally close.</summary>
    public static SizeToMatch? Alike(ShopItemToMatch item, IEnumerable<SizeToMatch> free)
    {
        var (words, amounts) = Read($"{item.Title} {item.Size}");
        SizeToMatch? best = null;
        var bestScore = 0d;
        var tied = false;
        foreach (var size in free)
        {
            var (theirs, theirAmounts) = Read($"{size.Product} {size.Label}");
            if (theirAmounts.Count == 0 && size.Contents is not null)
            {
                theirAmounts = Read(size.Contents).Amounts;
            }

            var bothSized = amounts.Count > 0 && theirAmounts.Count > 0;
            if (bothSized && !amounts.SetEquals(theirAmounts))
            {
                continue;
            }

            var together = words.Union(theirs).Count();
            var score = together == 0 ? 0 : (double)words.Intersect(theirs).Count() / together;
            if (score < (bothSized ? AlikeWithSize : AlikeWithoutSize))
            {
                continue;
            }

            score += bothSized ? 1 : 0;
            if (score > bestScore)
            {
                (best, bestScore, tied) = (size, score, false);
            }
            else if (score == bestScore)
            {
                tied = true;
            }
        }

        return tied ? null : best;
    }

    /// <summary>The ones whose code nothing else has.</summary>
    private static Dictionary<string, T> OnlyOnes<T>(IEnumerable<T> all, Func<T, string?> code) =>
        all.Select(one => (Code: code(one), One: one))
            .Where(pair => pair.Code is not null)
            .GroupBy(pair => pair.Code!, StringComparer.Ordinal)
            .Where(same => same.Count() == 1)
            .ToDictionary(same => same.Key, same => same.First().One, StringComparer.Ordinal);

    /// <summary>"FH 500", "fh-500" and "FH-500 " are the same SKU, and it's how ours are saved.</summary>
    public static string? Code(string? value) =>
        value is not null && EndpointHelpers.ToCode(value) is { Length: > 0 } code ? code : null;

    private static (HashSet<string> Words, HashSet<(decimal, string)> Amounts) Read(string text)
    {
        var amounts = new HashSet<(decimal, string)>();
        var rest = AmountPattern().Replace(text.ToLowerInvariant(), match =>
        {
            if (!decimal.TryParse(match.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
            {
                return match.Value;
            }

            var unit = match.Groups[2].Value;
            amounts.Add(unit switch
            {
                "kg" or "kgs" or "kilo" or "kilos" => (number * 1000, "g"),
                "l" or "ltr" or "ltrs" or "litre" or "litres" or "liter" or "liters" => (number * 1000, "ml"),
                "ml" => (number, "ml"),
                "g" or "gm" or "gms" or "gram" or "grams" => (number, "g"),
                _ => (number, "pieces"),
            });
            return " ";
        });
        return (WordPattern().Matches(rest).Select(word => word.Value).ToHashSet(StringComparer.Ordinal), amounts);
    }

    [GeneratedRegex(@"(?<![\d.])(\d+(?:\.\d+)?)\s*(kgs?|kilos?|gms?|grams?|g|ml|ltrs?|litres?|liters?|l|pcs?|pieces?|nos)\b")]
    private static partial Regex AmountPattern();

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+")]
    private static partial Regex WordPattern();
}
