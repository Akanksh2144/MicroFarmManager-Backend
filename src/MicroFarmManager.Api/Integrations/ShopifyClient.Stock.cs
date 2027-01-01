using System.Globalization;
using System.Net;
using System.Text.Json;
using static MicroFarmManager.Api.Integrations.StorefrontJson;

namespace MicroFarmManager.Api.Integrations;

/// <param name="Units">How many to add to Shopify's count, or to take off when it's below zero.</param>
public sealed record ShopifyStockChange(string VariantId, string StockItemId, int Units);

/// <param name="CountAfter">Shopify's count right after. Null when it didn't say.</param>
/// <param name="Problem">One of <see cref="ShopifyStockProblems"/> when the item itself can't be changed.</param>
public sealed record ShopifyStockAnswer(string VariantId, bool IsTaken, int? CountAfter, string? Problem);

/// <param name="Error">What Shopify said was wrong. Null when it took everything.</param>
public sealed record ShopifyStockResult(IReadOnlyList<ShopifyStockAnswer> Answers, string? Error);

/// <param name="Count">What's for sale at the location. Null when there's a <paramref name="Problem"/>.</param>
/// <param name="IsGone">The item isn't in the store any more.</param>
public sealed record ShopifyStockCount(string VariantId, int? Count, string? Problem, bool SellsAtZero, bool IsGone);

public sealed record ShopifyWebhook(long Id, string Topic);

/// <summary>Why an item can't share its count.</summary>
public static class ShopifyStockProblems
{
    public const string NotCounted = "not_counted";
    public const string NotHere = "not_here";
}

/// <summary>What's asked of Shopify about stock, and how to read its answers.</summary>
public static class ShopifyStockApi
{
    /// <summary>Four points each, and one question may cost 1,000.</summary>
    public const int ReadPageSize = 100;

    /// <summary>
    /// The code makes it count once however often it's asked. The count isn't compared first, because then only one
    /// of many shoppers at the same moment would get through: the answer says what was left after each.
    /// </summary>
    public const string ChangeQuery = """
        mutation ChangeStock($input: InventoryAdjustQuantitiesInput!, $code: String!, $location: ID!) {
          inventoryAdjustQuantities(input: $input) @idempotent(key: $code) {
            inventoryAdjustmentGroup {
              changes(quantityNames: ["available"]) {
                delta quantityAfterChange
                item { id inventoryLevel(locationId: $location) { quantities(names: ["available"]) { quantity } } }
              }
            }
            userErrors { field message code }
          }
        }
        """;

    public const string ReadQuery = """
        query Stock($ids: [ID!]!, $location: ID!) {
          nodes(ids: $ids) {
            ... on ProductVariant {
              id inventoryPolicy
              inventoryItem { id tracked inventoryLevel(locationId: $location) { quantities(names: ["available"]) { quantity } } }
            }
          }
        }
        """;

    /// <summary>The answer may still come, so the same code is asked again later.</summary>
    private static readonly string[] NotYet = ["IDEMPOTENCY_CONCURRENT_REQUEST", "IDEMPOTENCY_KEY_PARAMETER_MISMATCH", "SERVICE_UNAVAILABLE"];

    public static object ChangeVariables(Guid code, string locationId, string reason, IReadOnlyList<ShopifyStockChange> changes) => new
    {
        code = code.ToString(),
        location = Id("Location", locationId),
        input = new
        {
            reason,
            name = "available",
            referenceDocumentUri = $"gid://microfarmmanager/StockRequest/{code}",
            changes = changes.Select(change => new
            {
                delta = change.Units,
                inventoryItemId = Id("InventoryItem", change.StockItemId),
                locationId = Id("Location", locationId),
                changeFromQuantity = (int?)null,
            }),
        },
    };

    public static object ReadVariables(string locationId, IEnumerable<string> variantIds) => new
    {
        ids = variantIds.Select(id => Id("ProductVariant", id)),
        location = Id("Location", locationId),
    };

    /// <summary>
    /// Shopify's pages don't say whether one bad item refuses them all. So an item was taken only when Shopify lists
    /// its change, or when nothing at all was wrong.
    /// </summary>
    public static ShopifyStockResult Changed(JsonElement data, IReadOnlyList<ShopifyStockChange> changes)
    {
        if (!data.TryGetProperty("inventoryAdjustQuantities", out var result) || result.ValueKind != JsonValueKind.Object)
        {
            throw new ShopifyApiException("Shopify didn't say whether it changed the stock.");
        }

        var errors = Each(result, "userErrors").ToList();
        if (errors.Select(error => Text(error, "code")).FirstOrDefault(NotYet.Contains) is not null)
        {
            throw new ShopifyApiException("Shopify is busy. Try again in a minute.");
        }

        var after = new Dictionary<string, int?>(StringComparer.Ordinal);
        if (result.TryGetProperty("inventoryAdjustmentGroup", out var group) && group.ValueKind == JsonValueKind.Object)
        {
            foreach (var change in Each(group, "changes"))
            {
                if (change.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object && Text(item, "id") is { } id)
                {
                    after[Number(id)] = Whole(change, "quantityAfterChange") ?? Available(item);
                }
            }
        }

        var bad = errors.Select(ItemAt).OfType<int>().ToHashSet();
        return new(
            [.. changes.Select((change, i) => after.TryGetValue(change.StockItemId, out var count) ? new ShopifyStockAnswer(change.VariantId, true, count, null)
                : errors.Count == 0 ? new ShopifyStockAnswer(change.VariantId, true, null, null)
                : new ShopifyStockAnswer(change.VariantId, false, null, bad.Contains(i) ? ShopifyStockProblems.NotHere : null))],
            errors.Count == 0 ? null : Text(errors[0], "message") ?? "Shopify refused the change.");
    }

    public static IReadOnlyList<ShopifyStockCount> Counts(JsonElement data, IReadOnlyList<string> variantIds)
    {
        var found = Each(data, "nodes")
            .Where(node => node.ValueKind == JsonValueKind.Object && Text(node, "id") is not null)
            .ToDictionary(node => Number(Text(node, "id")!), StringComparer.Ordinal);
        return [.. variantIds.Select(id =>
        {
            if (!found.TryGetValue(id, out var variant))
            {
                return new ShopifyStockCount(id, null, null, false, IsGone: true);
            }

            var sellsAtZero = Text(variant, "inventoryPolicy") == "CONTINUE";
            if (!variant.TryGetProperty("inventoryItem", out var item) || item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("tracked", out var tracked) || tracked.ValueKind != JsonValueKind.True)
            {
                return new ShopifyStockCount(id, null, ShopifyStockProblems.NotCounted, sellsAtZero, false);
            }

            return Available(item) is { } count
                ? new ShopifyStockCount(id, count, null, sellsAtZero, false)
                : new ShopifyStockCount(id, null, ShopifyStockProblems.NotHere, sellsAtZero, false);
        })];
    }

    private static int? Available(JsonElement item) =>
        item.TryGetProperty("inventoryLevel", out var level) && level.ValueKind == JsonValueKind.Object
            ? Each(level, "quantities").Select(quantity => Whole(quantity, "quantity")).FirstOrDefault()
            : null;

    /// <summary>"input, changes, 3, inventoryItemId" is about the fourth one.</summary>
    private static int? ItemAt(JsonElement error)
    {
        if (!error.TryGetProperty("field", out var field) || field.ValueKind != JsonValueKind.Array || field.GetArrayLength() < 3)
        {
            return null;
        }

        return field[1].ValueKind == JsonValueKind.String && field[1].GetString() == "changes" && field[2].ValueKind == JsonValueKind.String
            && int.TryParse(field[2].GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var at)
            ? at
            : null;
    }

    private static int? Whole(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static string Id(string kind, string number) => $"gid://shopify/{kind}/{number}";

    private static string Number(string id) => id[(id.LastIndexOf('/') + 1)..];
}

public sealed partial class ShopifyClient
{
    public async Task<ShopifyStockResult> ChangeStockAsync(
        string shopDomain, string accessToken, Guid code, string locationId, string reason, IReadOnlyList<ShopifyStockChange> changes,
        CancellationToken cancellationToken)
    {
        var body = await AskAsync(
            shopDomain, accessToken, ShopifyStockApi.ChangeQuery, ShopifyStockApi.ChangeVariables(code, locationId, reason, changes), cancellationToken);
        return ShopifyStockApi.Changed(Data(body, "its stock"), changes);
    }

    public async Task<IReadOnlyList<ShopifyStockCount>> ReadStockAsync(
        string shopDomain, string accessToken, string locationId, IReadOnlyList<string> variantIds, CancellationToken cancellationToken)
    {
        var counts = new List<ShopifyStockCount>(variantIds.Count);
        foreach (var page in variantIds.Chunk(ShopifyStockApi.ReadPageSize))
        {
            var body = await AskAsync(
                shopDomain, accessToken, ShopifyStockApi.ReadQuery, ShopifyStockApi.ReadVariables(locationId, page), cancellationToken);
            counts.AddRange(ShopifyStockApi.Counts(Data(body, "its stock"), page));
        }

        return counts;
    }

    public async Task<IReadOnlyList<ShopifyWebhook>> ListWebhooksAsync(
        string shopDomain, string accessToken, string address, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            HttpMethod.Get, shopDomain, accessToken, $"webhooks.json?limit=250&address={Uri.EscapeDataString(address)}", null, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return [.. Each(body, "webhooks").Select(webhook => new ShopifyWebhook(webhook.GetProperty("id").GetInt64(), Text(webhook, "topic") ?? ""))];
    }
}
