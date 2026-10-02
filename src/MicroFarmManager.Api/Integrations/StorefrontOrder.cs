using System.Globalization;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;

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
/// <param name="UnitPrice">Per unit, before tax.</param>
public sealed record StorefrontLine(
    string Key,
    string? Sku,
    string Title,
    int Quantity,
    decimal UnitPrice,
    decimal DiscountPercent,
    decimal TaxRatePercent);

/// <summary>An online store order, read by the store's own parser into what the import needs.</summary>
/// <param name="Id">The store's order id; imports are keyed on it.</param>
/// <param name="Name">What the store calls the order, e.g. <c>#1001</c>.</param>
/// <param name="SalesOrderNumber">The farm's sales order number, e.g. <c>shopify-1001</c>.</param>
/// <param name="PaymentStatus">An <c>order_payment_status</c> value.</param>
public sealed record StorefrontOrder(
    string Id,
    string Name,
    string SalesOrderNumber,
    DateTimeOffset CreatedAt,
    string Currency,
    string PaymentStatus,
    bool Cancelled,
    string? Email,
    string? Phone,
    string? CustomerName,
    string? Note,
    StorefrontAddress? Address,
    IReadOnlyList<StorefrontLine> Lines)
{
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

    public static string? Join(string? first, string? second) =>
        (first, second) switch
        {
            (null, null) => null,
            (null, _) => second,
            (_, null) => first,
            _ => $"{first} {second}",
        };
}
