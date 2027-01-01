using System.Text.Json;
using static MicroFarmManager.Api.Integrations.StorefrontJson;

namespace MicroFarmManager.Api.Integrations;

/// <summary>A place the store keeps stock.</summary>
/// <param name="SellsOnline">Online orders can be sent from it.</param>
public sealed record ShopifyLocation(string Id, string Name, string? Address, bool SellsOnline);

/// <param name="ExternalKey">What an order line for it is matched on. Two items can share one.</param>
/// <param name="Size">Its options, such as "500 g". Null when the product has no sizes.</param>
/// <param name="CountsStock">Shopify counts its stock.</param>
/// <param name="SellsAtZero">Shopify keeps selling it when the count is 0.</param>
public sealed record ShopifyShopItem(
    string VariantId,
    string ProductId,
    string? StockItemId,
    string ExternalKey,
    string Title,
    string? Size,
    string? Sku,
    string? Barcode,
    string? PhotoUrl,
    bool IsDraft,
    bool CountsStock,
    bool SellsAtZero);

public sealed record ShopifyShopItemPage(IReadOnlyList<ShopifyShopItem> Items, string? NextCursor);

/// <summary>Whether customers' names, phones and addresses come through.</summary>
public static class ShopifyCustomerDetails
{
    public const string Yes = "yes";
    public const string No = "no";

    /// <summary>The store has no orders to try it on.</summary>
    public const string NotSure = "not_sure";
}

/// <summary>What a brand's own Shopify app is allowed to do. Creating orders and changing products are never asked for.</summary>
public static class ShopifyPermissions
{
    public static readonly string[] Needed =
    [
        "read_products",
        "read_orders",
        "read_inventory",
        "write_inventory",
        "read_locations",
        "read_merchant_managed_fulfillment_orders",
        "write_merchant_managed_fulfillment_orders",
    ];

    /// <summary>The ones the store didn't allow. Being allowed to change something covers seeing it.</summary>
    public static IReadOnlyList<string> Missing(IEnumerable<string> granted)
    {
        var have = granted.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. Needed.Where(permission => !have.Contains(permission)
            && !(permission.StartsWith("read_", StringComparison.Ordinal) && have.Contains("write_" + permission["read_".Length..])))];
    }

    public static IReadOnlyList<string> Split(string? granted) =>
        (granted ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>Asks Shopify about the store itself: what we may do, where it keeps stock, and every item it sells.</summary>
public static class ShopifyStore
{
    /// <summary>Few enough that one page stays inside what Shopify allows for one question.</summary>
    public const int ItemPageSize = 50;
    private const int MaxText = 255;
    private const int MaxPhotoUrl = 2000;

    public const string PermissionsQuery = "query Permissions { currentAppInstallation { accessScopes { handle } } }";

    public const string LocationsQuery = """
        query Locations {
          locations(first: 100, sortKey: NAME) {
            nodes { id name isActive fulfillsOnlineOrders address { address1 city zip } }
          }
        }
        """;

    /// <summary>The newest orders, because one without an address to send to says nothing about addresses.</summary>
    public const string CustomersQuery = """
        query Customers {
          orders(first: 5, sortKey: CREATED_AT, reverse: true) {
            nodes { id email phone shippingAddress { name phone address1 } }
          }
        }
        """;

    /// <summary>A product that's off the store's own pages but still sells by its link counts too.</summary>
    public const string ItemsQuery = """
        query Items($first: Int!, $after: String) {
          productVariants(first: $first, after: $after, query: "product_status:active,draft,unlisted", sortKey: ID) {
            pageInfo { hasNextPage endCursor }
            nodes {
              id sku barcode inventoryPolicy
              selectedOptions { name value }
              media(first: 1) { nodes { ... on MediaImage { image { url(transform: { maxWidth: 200, maxHeight: 200 }) } } } }
              product { id title status featuredMedia { preview { image { url(transform: { maxWidth: 200, maxHeight: 200 }) } } } }
              inventoryItem { id tracked }
            }
          }
        }
        """;

    public static IReadOnlyList<string> Permissions(JsonElement data) =>
        Child(data, "currentAppInstallation") is { } app
            ? [.. Each(app, "accessScopes").Select(scope => Text(scope, "handle")).OfType<string>()]
            : [];

    /// <summary>Only the ones in use. A closed location can't hold stock.</summary>
    public static IReadOnlyList<ShopifyLocation> Locations(JsonElement data) =>
        Child(data, "locations") is not { } list
            ? []
            : [.. Each(list, "nodes")
                .Where(location => !location.TryGetProperty("isActive", out var active) || active.ValueKind != JsonValueKind.False)
                .Select(location => Text(location, "id") is { } id && Text(location, "name") is { } name
                    ? new ShopifyLocation(Number(id), Clip(name)!, Address(location), IsTrue(location, "fulfillsOnlineOrders"))
                    : null)
                .OfType<ShopifyLocation>()];

    /// <summary>
    /// Shopify answers with empty fields and says in its errors which ones it held back. Without an order there's
    /// nothing to hold back, so it can't be known yet.
    /// </summary>
    public static string CustomerDetails(JsonElement body)
    {
        var errors = Each(body, "errors").ToList();
        if (errors.Any(error => Text(error, "message")?.Contains("not approved", StringComparison.OrdinalIgnoreCase) == true))
        {
            return ShopifyCustomerDetails.No;
        }

        return errors.Count == 0 && Child(body, "data") is { } data && Child(data, "orders") is { } orders && Each(orders, "nodes").Any()
            ? ShopifyCustomerDetails.Yes
            : ShopifyCustomerDetails.NotSure;
    }

    public static ShopifyShopItemPage Items(JsonElement data)
    {
        if (Child(data, "productVariants") is not { } list)
        {
            return new([], null);
        }

        var next = Child(list, "pageInfo") is { } page && IsTrue(page, "hasNextPage") ? Text(page, "endCursor") : null;
        return new([.. Each(list, "nodes").Select(Item).OfType<ShopifyShopItem>()], next);
    }

    private static ShopifyShopItem? Item(JsonElement variant)
    {
        if (Text(variant, "id") is not { } id || Child(variant, "product") is not { } product
            || Text(product, "id") is not { } productId || Text(product, "title") is not { } title)
        {
            return null;
        }

        var number = Number(id);
        var sku = Text(variant, "sku");
        var stock = Child(variant, "inventoryItem");

        // A product without sizes still has one variant in Shopify, called "Default Title".
        var options = Each(variant, "selectedOptions")
            .Where(option => Text(option, "value") is not (null or "Default Title"))
            .Select(option => Text(option, "value"));
        var size = string.Join(", ", options);
        var ownPhoto = Child(variant, "media") is { } media
            ? Each(media, "nodes").Select(node => Child(node, "image") is { } image ? Text(image, "url") : null).FirstOrDefault()
            : null;
        return new(
            number,
            Number(productId),
            stock is { } counted && Text(counted, "id") is { } stockId ? Number(stockId) : null,
            ShopifyOrder.LineKey(sku, number, title),
            Clip(title)!,
            size.Length == 0 ? null : Clip(size),
            Clip(sku),
            Clip(Text(variant, "barcode")),
            Photo(ownPhoto ?? ProductPhoto(product)),
            Text(product, "status") == "DRAFT",
            stock is not { } item || IsTrue(item, "tracked"),
            Text(variant, "inventoryPolicy") == "CONTINUE");
    }

    private static string? ProductPhoto(JsonElement product) =>
        Child(product, "featuredMedia") is { } media && Child(media, "preview") is { } preview && Child(preview, "image") is { } image
            ? Text(image, "url")
            : null;

    private static string? Photo(string? url) =>
        url is { Length: <= MaxPhotoUrl } && url.StartsWith("https://", StringComparison.Ordinal) ? url : null;

    private static string? Address(JsonElement location) =>
        Child(location, "address") is not { } address
            ? null
            : string.Join(", ", new[] { Text(address, "address1"), Text(address, "city"), Text(address, "zip") }.OfType<string>()) is { Length: > 0 } text
                ? Clip(text)
                : null;

    /// <summary>The number at the end of "gid://shopify/ProductVariant/123", which is what orders carry.</summary>
    private static string Number(string id) => id[(id.LastIndexOf('/') + 1)..];

    private static JsonElement? Child(JsonElement owner, string property) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(property, out var child) && child.ValueKind == JsonValueKind.Object
            ? child
            : null;

    private static bool IsTrue(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Clip(string? value) => value is { Length: > MaxText } ? value[..MaxText] : value;
}
