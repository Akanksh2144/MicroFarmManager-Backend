using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using static MicroFarmManager.Api.Integrations.StorefrontJson;

namespace MicroFarmManager.Api.Integrations;

public static partial class ShopifyOrder
{
    /// <summary>
    /// Reads the fields the import uses from a Shopify order (REST Admin API or
    /// orders/create webhook body; both have the same shape).
    /// </summary>
    /// <param name="asItIsNow">Items that were taken off aren't on it any more. Otherwise it's what the customer ordered first.</param>
    public static StorefrontOrder Parse(JsonElement order, bool asItIsNow = false)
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

        var lines = new List<StorefrontLine>();
        if (order.TryGetProperty("line_items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var line = ReadLine(item, taxesIncluded, asItIsNow);
                if (line is not null)
                {
                    lines.Add(line);
                }
            }
        }

        return new(
            id,
            name,
            order.TryGetProperty("created_at", out var created) && created.TryGetDateTimeOffset(out var at) ? at.ToUniversalTime() : DateTimeOffset.UtcNow,
            (Text(order, "currency") ?? "USD").ToUpperInvariant(),
            PaymentStatus(Text(order, "financial_status")),
            order.TryGetProperty("cancelled_at", out var cancelled) && cancelled.ValueKind == JsonValueKind.String,
            Text(order, "email") ?? (customer is { } ce ? Text(ce, "email") : null),
            Text(order, "phone") ?? address?.Phone ?? (customer is { } cp ? Text(cp, "phone") : null),
            customerName ?? address?.Name,
            Text(order, "note"),
            address,
            lines)
        {
            Delivery = Each(order, "shipping_lines").Select(line => ReadDelivery(line, taxesIncluded)).OfType<StorefrontCharge>().ToList(),
            CashOnDelivery = IsCashOnDelivery(order),
            Total = (asItIsNow ? OptionalDecimal(order, "current_total_price") : null) ?? OptionalDecimal(order, "total_price"),
            Refunded = asItIsNow ? 0m : Refunded(order),
        };
    }

    /// <summary>What Shopify gave back. Refunds that failed or are still waiting don't count.</summary>
    private static decimal Refunded(JsonElement order) => Each(order, "refunds")
        .SelectMany(refund => Each(refund, "transactions"))
        .Where(transaction => Text(transaction, "kind") == "refund" && Text(transaction, "status") == "success")
        .Sum(transaction => Decimal(transaction, "amount"));

    /// <summary>
    /// Shopify's own cash on delivery is "Cash on Delivery (COD)". Apps that add it write "cash_on_delivery" or "COD".
    /// </summary>
    private static bool IsCashOnDelivery(JsonElement order) =>
        order.TryGetProperty("payment_gateway_names", out var names)
        && names.ValueKind == JsonValueKind.Array
        && names.EnumerateArray().Any(name => name.ValueKind == JsonValueKind.String && CashOnDeliveryName().IsMatch(name.GetString()!));

    [GeneratedRegex(@"\bcash[ _-]on[ _-]delivery\b|\bcod\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CashOnDeliveryName();

    /// <summary>Its tax is on top of the price or inside it, the same as for the items.</summary>
    private static StorefrontCharge? ReadDelivery(JsonElement line, bool taxesIncluded)
    {
        if (line.TryGetProperty("is_removed", out var removed) && removed.ValueKind == JsonValueKind.True)
        {
            return null;
        }

        // Some versions leave an offer on the whole basket out of discounted_price, so the lower one is what they paid.
        var price = Decimal(line, "price") - Each(line, "discount_allocations").Sum(a => Decimal(a, "amount"));
        price = Math.Min(price, OptionalDecimal(line, "discounted_price") ?? price);
        if (price <= 0m)
        {
            return null;
        }

        var tax = Each(line, "tax_lines").Sum(t => Decimal(t, "price"));
        return new(Text(line, "title") ?? "Delivery", taxesIncluded ? price : price + tax, tax);
    }

    /// <summary>The order's created time as Shopify sent it, or null when it has none.</summary>
    public static DateTimeOffset? ProviderCreatedAt(JsonElement order) =>
        order.ValueKind == JsonValueKind.Object
            && order.TryGetProperty("created_at", out var created)
            && created.ValueKind == JsonValueKind.String
            && created.TryGetDateTimeOffset(out var at)
            ? at
            : null;

    internal static OrderPaymentStatus PaymentStatus(string? financialStatus) => financialStatus switch
    {
        // The rest of it is still paid. How much went back is on the order.
        "paid" or "partially_refunded" => OrderPaymentStatus.Paid,
        "partially_paid" => OrderPaymentStatus.PartiallyPaid,
        "refunded" => OrderPaymentStatus.Refunded,
        "voided" => OrderPaymentStatus.Voided,
        _ => OrderPaymentStatus.Pending,
    };

    /// <summary>The key a line item matches farm products on.</summary>
    public static string LineKey(string? sku, string? variantId, string title) =>
        StorefrontOrder.LineKey(sku, variantId is null ? null : $"variant-{variantId}", title);

    private static StorefrontLine? ReadLine(JsonElement item, bool taxesIncluded, bool asItIsNow)
    {
        var ordered = Whole(item, "quantity") ?? 0;
        var quantity = asItIsNow ? Whole(item, "current_quantity") ?? ordered : ordered;
        if (ordered <= 0 || quantity <= 0)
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

        decimal discount = 0m;
        if (item.TryGetProperty("discount_allocations", out var allocations) && allocations.ValueKind == JsonValueKind.Array && allocations.GetArrayLength() > 0)
        {
            discount = allocations.EnumerateArray().Sum(a => Decimal(a, "amount"));
        }
        else
        {
            discount = Decimal(item, "total_discount");
        }

        // Shopify's discount is for all that was ordered, and so for each of them the same.
        var discountPercent = OrderAmounts.PercentOff(discount, price * ordered);

        return new(
            LineKey(sku, variantId, title),
            sku,
            title.Length > 150 ? title[..150] : title,
            quantity,
            OrderAmounts.Money(price),
            discountPercent,
            taxRate,
            taxesIncluded,
            variantId,
            Text(item, "id"));
    }

    private static int? Whole(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var whole) ? whole : null;

    private static StorefrontAddress? ReadAddress(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var a) || a.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var address = new StorefrontAddress(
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
}
