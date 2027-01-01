using System.Globalization;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;

namespace MicroFarmManager.Api.Integrations;

public sealed record StorefrontAddress(
    string? Name,
    string? Line1,
    string? Line2,
    string? City,
    string? Province,
    string? PostalCode,
    string? CountryCode,
    string? Phone);

/// <param name="Key">What farm products are matched on: the SKU in product code form, else the store's own item id.</param>
/// <param name="UnitPrice">Per unit, with tax inside when <paramref name="PriceIncludesTax"/>.</param>
/// <param name="ItemId">The store's own number for the item. Two items can share a <paramref name="Key"/>, but never this.</param>
/// <param name="LineId">The store's own number for this line of the order, when it stays the same while the order changes.</param>
public sealed record StorefrontLine(
    string Key,
    string? Sku,
    string Title,
    int Quantity,
    decimal UnitPrice,
    decimal DiscountPercent,
    decimal TaxRatePercent,
    bool PriceIncludesTax = false,
    string? ItemId = null,
    string? LineId = null)
{
    /// <summary>What one order line is matched on.</summary>
    public (string Key, string? ItemId) Match => (Key, ItemId);
}

/// <param name="Amount">What the customer pays for it, tax included. Less than 0 when it takes money off.</param>
/// <param name="Tax">The part of <paramref name="Amount"/> that is tax.</param>
public sealed record StorefrontCharge(string Name, decimal Amount, decimal Tax);

/// <summary>An online store order, read by the store's own parser into what the import needs.</summary>
/// <param name="Id">The store's order id; imports are keyed on it.</param>
/// <param name="Name">What the store calls the order, e.g. <c>#1001</c>.</param>
public sealed record StorefrontOrder(
    string Id,
    string Name,
    DateTimeOffset CreatedAt,
    string Currency,
    OrderPaymentStatus PaymentStatus,
    bool Cancelled,
    string? Email,
    string? Phone,
    string? CustomerName,
    string? Note,
    StorefrontAddress? Address,
    IReadOnlyList<StorefrontLine> Lines)
{
    /// <summary>What they pay for delivery, after any discount on it.</summary>
    public IReadOnlyList<StorefrontCharge> Delivery { get; init; } = [];

    /// <summary>Whatever else the store added or took off, such as a cash on delivery charge.</summary>
    public IReadOnlyList<StorefrontCharge> Fees { get; init; } = [];

    /// <summary>They pay when it arrives.</summary>
    public bool CashOnDelivery { get; init; }

    /// <summary>What the store says the whole order costs. Null when it doesn't say.</summary>
    public decimal? Total { get; init; }

    /// <summary>What the store had given back when the order came in.</summary>
    public decimal Refunded { get; init; }

    /// <summary>The SKU in product code form when it is one, else <paramref name="fallbackKey"/>, else the title.</summary>
    public static string LineKey(string? sku, string? fallbackKey, string title)
    {
        if (sku is not null && EndpointHelpers.ToCode(sku) is { } code && EndpointHelpers.IsValidCode(code))
        {
            return code;
        }

        return fallbackKey ?? EndpointHelpers.ToCode($"title-{title}");
    }
}

/// <summary>Lenient readers for store order JSON, where ids and money arrive as numbers or strings.</summary>
internal static class StorefrontJson
{
    public static string? Text(JsonElement element, string property)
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

    /// <summary>Money as a string ("12.50") or a number; anything else reads as 0.</summary>
    public static decimal Decimal(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return 0m;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0m;
    }

    /// <summary>The objects in a list; none when it is missing or something else.</summary>
    public static IEnumerable<JsonElement> Each(JsonElement element, string property) =>
        element.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object)
            : [];

    /// <summary>Money, or null when the store left it out.</summary>
    public static decimal? OptionalDecimal(JsonElement element, string property) =>
        Text(element, property) is null ? null : Decimal(element, property);

    public static string? Join(string? first, string? second) =>
        (first, second) switch
        {
            (null, null) => null,
            (null, _) => second,
            (_, null) => first,
            _ => $"{first} {second}",
        };
}
