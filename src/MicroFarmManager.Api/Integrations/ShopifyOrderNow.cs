using System.Text.Json;
using MicroFarmManager.Infrastructure.Persistence;
using static MicroFarmManager.Api.Integrations.StorefrontJson;

namespace MicroFarmManager.Api.Integrations;

/// <param name="Value">What the customer paid for them, with tax.</param>
/// <param name="CameBack">Shopify put them back in its stock.</param>
internal sealed record ShopifyRefundItem(string LineId, string Title, int Quantity, decimal Value, decimal Tax, decimal TaxRate, bool CameBack);

/// <param name="Status">refunded, on_its_way or failed, as in <c>order_refund_payments.status</c>.</param>
internal sealed record ShopifyRefundPayment(string Id, decimal Amount, string Status);

/// <summary>Items that came off an order, money that went back, or both. Changing an order in Shopify makes one without money.</summary>
internal sealed record ShopifyRefund(
    string Id, DateTimeOffset CreatedAt, string? Note, IReadOnlyList<ShopifyRefundItem> Items, IReadOnlyList<ShopifyRefundPayment> Payments);

/// <summary>Who takes a parcel, as an order here keeps it.</summary>
/// <param name="Number">All of them, when there are more.</param>
/// <param name="Url">A web address, or null.</param>
internal sealed record ShopifyTracking(string? Courier, string? Number, string? Url)
{
    public const int MostText = 80;
    public const int MostUrl = 500;

    public bool IsEmpty => this is { Courier: null, Number: null, Url: null };

    /// <summary>Leaves out what an order here can't keep.</summary>
    public static ShopifyTracking Of(string? courier, IEnumerable<string?> numbers, string? url) => new(
        Clip(courier), Clip(string.Join(", ", numbers.Where(number => !string.IsNullOrWhiteSpace(number)).Select(number => number!.Trim()).Distinct())),
        url is { Length: <= MostUrl } && Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" && !url.Any(char.IsWhiteSpace) ? url : null);

    private static string? Clip(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim() is { Length: > MostText } longer ? longer[..MostText].TrimEnd() : text.Trim();
}

internal sealed record ShopifyParcel(string Id, DateTimeOffset CreatedAt, ShopifyTracking Tracking);

/// <summary>A Shopify order as it is now, with everything that happened to it since it was placed.</summary>
/// <param name="Order">Its lines have what's still on it. What was taken off isn't there.</param>
/// <param name="CancelReason">One of Shopify's own words, such as inventory.</param>
/// <param name="Refunds">Oldest first.</param>
/// <param name="Parcels">What was sent, oldest first. Ones that were undone aren't there.</param>
/// <param name="IsAllSent">Nothing is left to send.</param>
/// <param name="Worth">What the items still on it cost. A refund without items doesn't change it.</param>
internal sealed record ShopifyOrderNow(
    StorefrontOrder Order,
    DateTimeOffset? UpdatedAt,
    string? CancelReason,
    IReadOnlyList<ShopifyRefund> Refunds,
    IReadOnlyList<ShopifyParcel> Parcels,
    bool IsAllSent,
    decimal? Worth)
{
    public bool HasMoneyBack => Refunds.Any(refund => refund.Payments.Count > 0);

    public static DateTimeOffset? UpdatedAtOf(JsonElement order) => order.ValueKind == JsonValueKind.Object ? Time(order, "updated_at") : null;

    public static ShopifyOrderNow Read(JsonElement order)
    {
        var taxesIncluded = order.TryGetProperty("taxes_included", out var included) && included.ValueKind == JsonValueKind.True;
        var lines = Each(order, "line_items").Where(line => Text(line, "id") is not null)
            .GroupBy(line => Text(line, "id")!).ToDictionary(same => same.Key, same => same.First());
        return new(
            ShopifyOrder.Parse(order, asItIsNow: true),
            UpdatedAtOf(order),
            Text(order, "cancel_reason"),
            [.. Each(order, "refunds").Where(refund => Text(refund, "id") is not null).Select(refund => ReadRefund(refund, lines, taxesIncluded)).OrderBy(r => r.CreatedAt)],
            [.. Each(order, "fulfillments").Where(parcel => Text(parcel, "status") == "success" && Text(parcel, "id") is not null).Select(ReadParcel).OrderBy(p => p.CreatedAt)],
            Text(order, "fulfillment_status") == "fulfilled",
            OptionalDecimal(order, "current_total_price"));
    }

    private static ShopifyRefund ReadRefund(JsonElement refund, Dictionary<string, JsonElement> lines, bool taxesIncluded) => new(
        Text(refund, "id")!,
        Time(refund, "created_at") ?? DateTimeOffset.UtcNow,
        Text(refund, "note"),
        [.. Each(refund, "refund_line_items").Select(item => ReadRefundItem(item, lines, taxesIncluded)).OfType<ShopifyRefundItem>()],
        [.. Each(refund, "transactions").Where(money => Text(money, "kind") == "refund" && Text(money, "id") is not null && Decimal(money, "amount") > 0m)
            .Select(money => new ShopifyRefundPayment(Text(money, "id")!, Decimal(money, "amount"), Text(money, "status") switch
            {
                "success" => "refunded",
                "pending" => "on_its_way",
                _ => "failed",
            }))]);

    private static ShopifyRefundItem? ReadRefundItem(JsonElement item, Dictionary<string, JsonElement> lines, bool taxesIncluded)
    {
        if (Text(item, "line_item_id") is not { } lineId || !item.TryGetProperty("quantity", out var q) || !q.TryGetInt32(out var quantity) || quantity <= 0)
        {
            return null;
        }

        var line = item.TryGetProperty("line_item", out var own) && own.ValueKind == JsonValueKind.Object ? own : lines.GetValueOrDefault(lineId);
        var hasLine = line.ValueKind == JsonValueKind.Object;
        var (value, tax) = (Decimal(item, "subtotal"), Decimal(item, "total_tax"));
        return new(
            lineId,
            (hasLine ? Join(Text(line, "title"), Text(line, "variant_title") is { } size && size != "Default Title" ? $"- {size}" : null) : null) ?? "Shopify item",
            quantity,
            taxesIncluded ? value : value + tax,
            tax,
            hasLine ? Math.Clamp(Math.Round(Each(line, "tax_lines").Sum(t => Decimal(t, "rate")) * 100m, 2), 0m, 100m) : 0m,
            Text(item, "restock_type") != "no_restock");
    }

    private static ShopifyParcel ReadParcel(JsonElement parcel) => new(
        Text(parcel, "id")!,
        Time(parcel, "created_at") ?? DateTimeOffset.MinValue,
        ShopifyTracking.Of(
            Text(parcel, "tracking_company"),
            [.. Texts(parcel, "tracking_numbers"), Text(parcel, "tracking_number")],
            Text(parcel, "tracking_url") ?? Texts(parcel, "tracking_urls").FirstOrDefault()));

    private static IEnumerable<string?> Texts(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString())
            : [];

    private static DateTimeOffset? Time(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var at)
            ? at.ToUniversalTime()
            : null;
}
