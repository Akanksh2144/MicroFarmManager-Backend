using System.Globalization;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;

namespace MicroFarmManager.Api.Integrations;

public sealed record ShopifyAddress(
    string? Name,
    string? Line1,
    string? Line2,
    string? City,
    string? Province,
    string? PostalCode,
    string? CountryCode,
    string? Phone);

/// <param name="Key">What farm products are matched on: the SKU in product code form, else the variant.</param>
/// <param name="UnitPrice">Per unit, before tax.</param>
public sealed record ShopifyLine(
    string Key,
    string? Sku,
    string Title,
    int Quantity,
    decimal UnitPrice,
    decimal DiscountPercent,
    decimal TaxRatePercent);

public sealed record ShopifyOrder(
    string Id,
    string Name,
    string OrderNumber,
    DateTimeOffset CreatedAt,
    string Currency,
    string FinancialStatus,
    bool Cancelled,
    string? Email,
    string? Phone,
    string? CustomerName,
    string? Note,
    ShopifyAddress? Address,
    IReadOnlyList<ShopifyLine> Lines)
{
    /// <summary>The sales order number: <c>shopify-1001</c>.</summary>
    public string SalesOrderNumber => EndpointHelpers.ToCode($"shopify-{OrderNumber}");

    public string PaymentStatus => FinancialStatus switch
    {
        "paid" => "paid",
        "partially_paid" => "partially_paid",
        "refunded" or "partially_refunded" => "refunded",
        "voided" => "voided",
        _ => "pending",
    };

    /// <summary>
    /// Reads the fields the import uses from a Shopify order (REST Admin API or
    /// orders/create webhook body; both have the same shape).
    /// </summary>
    public static ShopifyOrder Parse(JsonElement order)
    {
        var id = order.GetProperty("id").ValueKind == JsonValueKind.Number
            ? order.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture)
            : order.GetProperty("id").GetString() ?? throw new JsonException("Order has no id.");
        var orderNumber = Text(order, "order_number") ?? Text(order, "number") ?? id;
        var name = Text(order, "name") ?? $"#{orderNumber}";
        var taxesIncluded = order.TryGetProperty("taxes_included", out var ti) && ti.ValueKind == JsonValueKind.True;
        var customer = order.TryGetProperty("customer", out var c) && c.ValueKind == JsonValueKind.Object ? c : (JsonElement?)null;

        var address = ReadAddress(order, "shipping_address")
            ?? ReadAddress(order, "billing_address")
            ?? (customer is { } cust ? ReadAddress(cust, "default_address") : null);

        var customerName = customer is { } cu
            ? Join(Text(cu, "first_name"), Text(cu, "last_name"))
            : null;

        var lines = new List<ShopifyLine>();
        if (order.TryGetProperty("line_items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var line = ReadLine(item, taxesIncluded);
                if (line is not null)
                {
                    lines.Add(line);
                }
            }
        }

        return new(
            id,
            name,
            orderNumber,
            order.TryGetProperty("created_at", out var created) && created.TryGetDateTimeOffset(out var at) ? at : DateTimeOffset.UtcNow,
            (Text(order, "currency") ?? "USD").ToUpperInvariant(),
            Text(order, "financial_status") ?? "pending",
            order.TryGetProperty("cancelled_at", out var cancelled) && cancelled.ValueKind == JsonValueKind.String,
            Text(order, "email") ?? (customer is { } ce ? Text(ce, "email") : null),
            Text(order, "phone") ?? address?.Phone ?? (customer is { } cp ? Text(cp, "phone") : null),
            customerName ?? address?.Name,
            Text(order, "note"),
            address,
            lines);
    }

    /// <summary>The key a line item matches farm products on.</summary>
    public static string LineKey(string? sku, string? variantId, string title)
    {
        if (sku is not null && EndpointHelpers.ToCode(sku) is { } code && EndpointHelpers.IsValidCode(code))
        {
            return code;
        }

        return variantId is not null ? $"variant-{variantId}" : EndpointHelpers.ToCode($"title-{title}");
    }

    private static ShopifyLine? ReadLine(JsonElement item, bool taxesIncluded)
    {
        var quantity = item.TryGetProperty("quantity", out var q) && q.TryGetInt32(out var qty) ? qty : 0;
        if (quantity <= 0)
        {
            return null;
        }

        var title = Join(Text(item, "title"), Text(item, "variant_title") is { } v && v != "Default Title" ? $"- {v}" : null) ?? "Shopify item";
        var sku = Text(item, "sku");
        var variantId = Text(item, "variant_id");
        var price = Decimal(item, "price");

        decimal taxRate = 0m;
        if (item.TryGetProperty("tax_lines", out var taxLines) && taxLines.ValueKind == JsonValueKind.Array)
        {
            taxRate = taxLines.EnumerateArray().Sum(t => Decimal(t, "rate")) * 100m;
        }

        taxRate = Math.Clamp(Math.Round(taxRate, 2), 0m, 100m);
        if (taxesIncluded && taxRate > 0m)
        {
            price /= 1m + taxRate / 100m;
        }

        decimal discount = 0m;
        if (item.TryGetProperty("discount_allocations", out var allocations) && allocations.ValueKind == JsonValueKind.Array && allocations.GetArrayLength() > 0)
        {
            discount = allocations.EnumerateArray().Sum(a => Decimal(a, "amount"));
        }
        else
        {
            discount = Decimal(item, "total_discount");
        }

        if (taxesIncluded && taxRate > 0m)
        {
            discount /= 1m + taxRate / 100m;
        }

        var gross = price * quantity;
        var discountPercent = gross > 0m ? Math.Clamp(Math.Round(discount / gross * 100m, 2), 0m, 100m) : 0m;

        return new(
            LineKey(sku, variantId, title),
            sku,
            title.Length > 150 ? title[..150] : title,
            quantity,
            OrderAmounts.Money(price),
            discountPercent,
            taxRate);
    }

    private static ShopifyAddress? ReadAddress(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var a) || a.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var address = new ShopifyAddress(
            Text(a, "name") ?? Join(Text(a, "first_name"), Text(a, "last_name")),
            Text(a, "address1"),
            Text(a, "address2"),
            Text(a, "city"),
            Text(a, "province"),
            Text(a, "zip"),
            Text(a, "country_code")?.ToUpperInvariant(),
            Text(a, "phone"));
        return address.Line1 is null && address.City is null ? null : address;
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

    /// <summary>Shopify sends money as strings ("12.50") and rates as numbers; anything else reads as 0.</summary>
    private static decimal Decimal(JsonElement element, string property)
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

    private static string? Join(string? first, string? second) =>
        (first, second) switch
        {
            (null, null) => null,
            (null, _) => second,
            (_, null) => first,
            _ => $"{first} {second}",
        };
}
