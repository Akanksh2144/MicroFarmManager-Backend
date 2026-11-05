using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Endpoints;

namespace MicroFarmManager.Api.Integrations;

/// <summary>One sellable item from a store catalog, already reduced to what a shop product needs.</summary>
/// <param name="ExternalKey">The same key an order line uses, so the mapping and the SKU agree.</param>
public sealed record StoreCatalogItem(
    string ExternalKey,
    string Sku,
    string Name,
    decimal Price,
    string Currency,
    string? Description,
    decimal? Grams,
    IReadOnlyList<string> ImageUrls);

/// <summary>What a catalog page yielded, including items that cannot become products.</summary>
public sealed record StoreCatalogRead(IReadOnlyList<StoreCatalogItem> Items, int Skipped);

/// <summary>Reads Shopify and WooCommerce product JSON into shop products. A missing SKU is skipped.</summary>
public static partial class StoreCatalog
{
    public static StoreCatalogRead FromShopify(JsonElement product, string storeCurrency)
    {
        var status = Text(product, "status");
        if (status is "draft" or "archived")
        {
            return new([], 0);
        }

        var name = Clip(PlainText(Text(product, "title")), 150);
        var description = PlainText(Text(product, "body_html"));
        var images = ImageUrls(product, "images", "src");
        var currency = storeCurrency.Trim().ToUpperInvariant();
        if (name is null || !product.TryGetProperty("variants", out var variants) || variants.ValueKind != JsonValueKind.Array)
        {
            return new([], name is null ? 0 : 1);
        }

        var items = new List<StoreCatalogItem>();
        var skipped = 0;
        foreach (var variant in variants.EnumerateArray())
        {
            if (Item(Text(variant, "sku"), name, Text(variant, "price"), currency, description, ShopifyGrams(variant), images) is { } item)
            {
                items.Add(item);
            }
            else
            {
                skipped++;
            }
        }

        return new(items, skipped);
    }

    /// <param name="weightUnit">The store's weight unit: kg, g, lbs or oz. Anything else leaves the weight empty.</param>
    public static StoreCatalogRead FromWooCommerce(
        JsonElement product,
        IReadOnlyList<JsonElement> variations,
        string storeCurrency,
        string weightUnit)
    {
        var status = Text(product, "status");
        if (status is not null && status != "publish")
        {
            return new([], 0);
        }

        var name = Clip(PlainText(Text(product, "name")), 150);
        if (name is null)
        {
            return new([], 0);
        }

        var description = PlainText(Text(product, "description")) ?? PlainText(Text(product, "short_description"));
        var images = ImageUrls(product, "images", "src");
        var currency = storeCurrency.Trim().ToUpperInvariant();
        var type = Text(product, "type");
        if (type == "variable")
        {
            var items = new List<StoreCatalogItem>();
            var skipped = 0;
            foreach (var variation in variations)
            {
                var variationImages = ImageUrls(variation, "image", "src");
                if (Item(
                    Text(variation, "sku"),
                    name,
                    FirstText(variation, "regular_price", "price"),
                    currency,
                    PlainText(Text(variation, "description")) ?? description,
                    WooGrams(Text(variation, "weight"), weightUnit),
                    variationImages.Count > 0 ? variationImages : images) is { } item)
                {
                    items.Add(item);
                }
                else
                {
                    skipped++;
                }
            }

            return new(items, skipped == 0 && items.Count == 0 ? 1 : skipped);
        }

        if (type is "grouped")
        {
            return new([], 0);
        }

        return Item(
            Text(product, "sku"),
            name,
            FirstText(product, "regular_price", "price"),
            currency,
            description,
            WooGrams(Text(product, "weight"), weightUnit),
            images) is { } simple
            ? new([simple], 0)
            : new([], 1);
    }

    public static decimal? WooGrams(string? weight, string weightUnit)
    {
        if (string.IsNullOrWhiteSpace(weight)
            || !decimal.TryParse(weight, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            || value <= 0)
        {
            return null;
        }

        decimal? grams = weightUnit.Trim().ToLowerInvariant() switch
        {
            "g" => value,
            "kg" => value * 1000m,
            "lbs" or "lb" => value * 453.59237m,
            "oz" => value * 28.349523125m,
            _ => null,
        };
        return grams is > 0 ? Math.Round(grams.Value, 2, MidpointRounding.AwayFromZero) : null;
    }

    private static StoreCatalogItem? Item(
        string? sku,
        string name,
        string? priceText,
        string currency,
        string? description,
        decimal? grams,
        IReadOnlyList<string> images)
    {
        var code = sku is null ? "" : EndpointHelpers.ToCode(sku);
        if (!EndpointHelpers.IsValidCode(code))
        {
            return null;
        }

        if (!decimal.TryParse(priceText, NumberStyles.Number, CultureInfo.InvariantCulture, out var price) || price < 0)
        {
            return null;
        }

        return new(
            code,
            code,
            name,
            OrderAmounts.Money(price),
            currency,
            description,
            grams is > 0 ? grams : null,
            images);
    }

    private static decimal? ShopifyGrams(JsonElement variant)
    {
        if (!variant.TryGetProperty("grams", out var grams))
        {
            return null;
        }

        var value = grams.ValueKind switch
        {
            JsonValueKind.Number when grams.TryGetDecimal(out var number) => number,
            JsonValueKind.String when decimal.TryParse(grams.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0m,
        };
        return value > 0 ? Math.Round(value, 2, MidpointRounding.AwayFromZero) : null;
    }

    private static List<string> ImageUrls(JsonElement owner, string property, string urlProperty)
    {
        var urls = new List<string>();
        if (!owner.TryGetProperty(property, out var node))
        {
            return urls;
        }

        if (node.ValueKind == JsonValueKind.Object)
        {
            AddUrl(urls, Text(node, urlProperty));
            return urls;
        }

        if (node.ValueKind != JsonValueKind.Array)
        {
            return urls;
        }

        foreach (var image in node.EnumerateArray())
        {
            if (urls.Count == 6)
            {
                break;
            }

            AddUrl(urls, Text(image, urlProperty));
        }

        return urls;
    }

    private static void AddUrl(List<string> urls, string? url)
    {
        if (url is null || urls.Count == 6 || urls.Contains(url))
        {
            return;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps && url.Length <= 2048)
        {
            urls.Add(url);
        }
    }

    private static string? Text(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static string? FirstText(JsonElement element, params string[] properties)
    {
        foreach (var property in properties)
        {
            if (Text(element, property) is { } text)
            {
                return text;
            }
        }

        return null;
    }

    internal static string? PlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var text = TagPattern().Replace(html, " ");
        text = WebUtility.HtmlDecode(text);
        text = WhitespacePattern().Replace(text, " ").Trim();
        return text.Length == 0 ? null : text.Length > 4000 ? text[..4000] : text;
    }

    private static string? Clip(string? value, int length) =>
        value is null ? null : value.Length <= length ? value : value[..length].TrimEnd();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();
}
