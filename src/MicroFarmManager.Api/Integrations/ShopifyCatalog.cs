using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using static MicroFarmManager.Api.Integrations.StorefrontJson;

namespace MicroFarmManager.Api.Integrations;

public sealed record ShopifyCatalogPhoto(string Url, string? AltText);

/// <param name="ExternalKey">What an order line for this variant is matched on.</param>
/// <param name="PhotoIndex">Its own photo among the product's, counted from 0.</param>
public sealed record ShopifyCatalogVariant(
    string Id,
    string ExternalKey,
    IReadOnlyList<string> Options,
    string? Sku,
    string? Barcode,
    decimal Price,
    decimal? CompareAtPrice,
    decimal? WeightGrams,
    int? PhotoIndex);

/// <param name="TooManyVariants">It has more variants than were read, so it can't come in whole.</param>
public sealed record ShopifyCatalogProduct(
    string Id,
    string Title,
    string DescriptionHtml,
    string Status,
    string? ProductType,
    string? HsCode,
    string? OriginCountry,
    IReadOnlyList<string> OptionNames,
    IReadOnlyList<ShopifyCatalogVariant> Variants,
    IReadOnlyList<ShopifyCatalogPhoto> Photos,
    bool TooManyVariants);

/// <param name="TaxesIncluded">Whether the store's prices already have tax inside.</param>
/// <param name="Total">How many products there are in all. Only on the first page.</param>
public sealed record ShopifyCatalogPage(
    IReadOnlyList<ShopifyCatalogProduct> Products,
    string? NextCursor,
    int? Total,
    string Currency,
    bool TaxesIncluded);

/// <summary>Asks Shopify for whole products, sizes and photos included, and reads what comes back.</summary>
public static class ShopifyCatalog
{
    public const int PageSize = 20;

    /// <summary>As many sizes as one product can have here.</summary>
    public const int MaxVariants = ProductGroupRules.MaxSizes;
    public const int MaxPhotos = ProductGroupRules.MaxImages;

    private const string Filter = "status:active,draft";

    public static readonly string Query = $$"""
        query Catalog($first: Int!, $after: String, $isFirst: Boolean!) {
          shop { currencyCode taxesIncluded }
          productsCount(query: "{{Filter}}") @include(if: $isFirst) { count }
          products(first: $first, after: $after, query: "{{Filter}}", sortKey: TITLE) {
            pageInfo { hasNextPage endCursor }
            nodes {
              id title descriptionHtml status productType
              options { name position }
              media(first: {{MaxPhotos}}, query: "media_type:IMAGE") { nodes { id ... on MediaImage { image { url altText } } } }
              variants(first: {{MaxVariants}}) {
                pageInfo { hasNextPage }
                nodes {
                  id sku barcode price compareAtPrice
                  selectedOptions { name value }
                  media(first: 1) { nodes { id } }
                  inventoryItem { harmonizedSystemCode countryCodeOfOrigin measurement { weight { value unit } } }
                }
              }
            }
          }
        }
        """;

    /// <summary>What went wrong. Shopify answers 200 even then, so the body has to be read.</summary>
    public static string? ErrorCode(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("errors", out var errors))
        {
            return null;
        }

        return errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
            && errors[0].ValueKind == JsonValueKind.Object
            && errors[0].TryGetProperty("extensions", out var extensions) && extensions.ValueKind == JsonValueKind.Object
            ? Text(extensions, "code") ?? "UNKNOWN"
            : "UNKNOWN";
    }

    /// <summary>How long until the store's points cover what was asked for, between 1 and 10 seconds.</summary>
    public static TimeSpan Wait(JsonElement body)
    {
        const double normal = 2;
        if (!body.TryGetProperty("extensions", out var extensions) || extensions.ValueKind != JsonValueKind.Object
            || !extensions.TryGetProperty("cost", out var cost) || cost.ValueKind != JsonValueKind.Object
            || !cost.TryGetProperty("throttleStatus", out var status) || status.ValueKind != JsonValueKind.Object)
        {
            return TimeSpan.FromSeconds(normal);
        }

        var missing = Decimal(cost, "requestedQueryCost") - Decimal(status, "currentlyAvailable");
        var perSecond = Decimal(status, "restoreRate");
        return TimeSpan.FromSeconds(perSecond <= 0 ? normal : Math.Clamp((double)(missing / perSecond), 1, 10));
    }

    /// <summary>Reads the <c>data</c> of one answer.</summary>
    public static ShopifyCatalogPage Parse(JsonElement data)
    {
        var shop = data.GetProperty("shop");
        var list = data.GetProperty("products");
        var pageInfo = list.GetProperty("pageInfo");
        var hasNext = pageInfo.TryGetProperty("hasNextPage", out var next) && next.ValueKind == JsonValueKind.True;
        int? total = data.TryGetProperty("productsCount", out var counted) && counted.ValueKind == JsonValueKind.Object
            && counted.TryGetProperty("count", out var count) && count.TryGetInt32(out var number)
            ? number
            : null;
        return new(
            [.. list.GetProperty("nodes").EnumerateArray().Select(Product).OfType<ShopifyCatalogProduct>()],
            hasNext ? Text(pageInfo, "endCursor") : null,
            total,
            (Text(shop, "currencyCode") ?? "").ToUpperInvariant(),
            shop.TryGetProperty("taxesIncluded", out var included) && included.ValueKind == JsonValueKind.True);
    }

    private static ShopifyCatalogProduct? Product(JsonElement product)
    {
        if (Text(product, "id") is not { } id || Text(product, "title") is not { } title)
        {
            return null;
        }

        var photos = new List<ShopifyCatalogPhoto>();
        var photoIds = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var media in Nodes(product, "media"))
        {
            // A photo Shopify is still working on has no address yet.
            if (media.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.Object && Text(image, "url") is { } url)
            {
                if (Text(media, "id") is { } mediaId)
                {
                    photoIds[mediaId] = photos.Count;
                }

                photos.Add(new(url, Text(image, "altText")));
            }
        }

        var names = Items(product, "options")
            .OrderBy(option => option.TryGetProperty("position", out var position) && position.TryGetInt32(out var place) ? place : 0)
            .Select(option => Text(option, "name"))
            .OfType<string>()
            .ToList();
        var variants = Nodes(product, "variants").Select(variant => Variant(variant, title, names, photoIds)).OfType<ShopifyCatalogVariant>().ToList();

        // A product without sizes still has one variant in Shopify, called "Default Title".
        if (names is ["Title"] && variants is [{ Options: ["Default Title"] }])
        {
            names = [];
            variants = [variants[0] with { Options = [] }];
        }

        var items = Nodes(product, "variants")
            .Select(variant => variant.TryGetProperty("inventoryItem", out var item) && item.ValueKind == JsonValueKind.Object ? item : (JsonElement?)null)
            .OfType<JsonElement>()
            .ToList();
        return new(
            id,
            title,
            Text(product, "descriptionHtml") ?? "",
            Text(product, "status") == "DRAFT" ? "draft" : "active",
            Text(product, "productType"),
            items.Select(item => Text(item, "harmonizedSystemCode")).FirstOrDefault(code => code is not null),
            items.Select(item => Text(item, "countryCodeOfOrigin")).FirstOrDefault(country => country is not null),
            names,
            variants,
            photos,
            product.TryGetProperty("variants", out var connection)
                && connection.TryGetProperty("pageInfo", out var pageInfo)
                && pageInfo.TryGetProperty("hasNextPage", out var more)
                && more.ValueKind == JsonValueKind.True);
    }

    private static ShopifyCatalogVariant? Variant(JsonElement variant, string title, List<string> names, Dictionary<string, int> photoIds)
    {
        if (Text(variant, "id") is not { } id)
        {
            return null;
        }

        // Orders carry the number at the end of "gid://shopify/ProductVariant/123".
        var number = id[(id.LastIndexOf('/') + 1)..];
        var chosen = Items(variant, "selectedOptions").ToDictionary(o => Text(o, "name") ?? "", o => Text(o, "value") ?? "", StringComparer.Ordinal);
        var sku = Text(variant, "sku");
        var mediaId = Nodes(variant, "media").Select(media => Text(media, "id")).FirstOrDefault();
        return new(
            number,
            ShopifyOrder.LineKey(sku, number, title),
            [.. names.Select(name => chosen.GetValueOrDefault(name, ""))],
            sku,
            Text(variant, "barcode"),
            OrderAmounts.Money(Decimal(variant, "price")),
            Text(variant, "compareAtPrice") is null ? null : OrderAmounts.Money(Decimal(variant, "compareAtPrice")),
            Grams(variant),
            mediaId is not null && photoIds.TryGetValue(mediaId, out var index) ? index : null);
    }

    private static decimal? Grams(JsonElement variant)
    {
        if (!variant.TryGetProperty("inventoryItem", out var item) || item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("measurement", out var measurement) || measurement.ValueKind != JsonValueKind.Object
            || !measurement.TryGetProperty("weight", out var weight) || weight.ValueKind != JsonValueKind.Object
            || !weight.TryGetProperty("value", out var value) || !value.TryGetDecimal(out var amount) || amount <= 0)
        {
            return null;
        }

        decimal? grams = Text(weight, "unit") switch
        {
            "GRAMS" => amount,
            "KILOGRAMS" => amount * 1000m,
            "POUNDS" => amount * 453.59237m,
            "OUNCES" => amount * 28.349523125m,
            _ => null,
        };
        return grams is null ? null : Math.Round(grams.Value, 2, MidpointRounding.AwayFromZero);
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out var connection) && connection.ValueKind == JsonValueKind.Object ? Items(connection, "nodes") : [];

    private static IEnumerable<JsonElement> Items(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object)
            : [];
}
