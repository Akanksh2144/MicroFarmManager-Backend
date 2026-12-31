using System.Globalization;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using static MicroFarmManager.Api.Integrations.StorefrontJson;

namespace MicroFarmManager.Api.Integrations;

public static class WooCommerceOrder
{
    /// <summary>
    /// WooCommerce creates the order when checkout starts, before payment, and
    /// fires order.created then. Those orders are left alone until payment
    /// moves them on (processing, on-hold or completed).
    /// </summary>
    public static bool IsAwaitingCheckout(JsonElement order) =>
        StatusOf(order) is "pending" or "checkout-draft" or "draft" or "auto-draft";

    /// <summary>Reads a WooCommerce REST API (wc/v3) order, as listed or as an order webhook body.</summary>
    public static StorefrontOrder Parse(JsonElement order)
    {
        var id = Text(order, "id") ?? throw new JsonException("Order has no id.");
        var number = Text(order, "number") ?? id;
        var status = StatusOf(order);
        var billing = order.TryGetProperty("billing", out var b) && b.ValueKind == JsonValueKind.Object ? b : (JsonElement?)null;
        var address = ReadAddress(order, "shipping") ?? ReadAddress(order, "billing");
        var customerName = billing is { } bn ? Join(Text(bn, "first_name"), Text(bn, "last_name")) ?? Text(bn, "company") : null;

        var lines = new List<StorefrontLine>();
        if (order.TryGetProperty("line_items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var line = ReadLine(item);
                if (line is not null)
                {
                    lines.Add(line);
                }
            }
        }

        return new(
            id,
            $"#{number}",
            CreatedAt(order),
            (Text(order, "currency") ?? "USD").ToUpperInvariant(),
            status == "refunded" ? OrderPaymentStatus.Refunded
                : (Text(order, "date_paid_gmt") ?? Text(order, "date_paid")) is not null ? OrderPaymentStatus.Paid
                : OrderPaymentStatus.Pending,
            status is "cancelled" or "failed" or "trash",
            billing is { } be ? Text(be, "email") : null,
            address?.Phone ?? (billing is { } bp ? Text(bp, "phone") : null),
            customerName ?? address?.Name,
            Text(order, "customer_note"),
            address,
            lines)
        {
            Delivery = Each(order, "shipping_lines").Select(line => ReadCharge(line, "method_title", "Delivery")).ToList(),
            Fees = Each(order, "fee_lines").Select(line => ReadCharge(line, "name", "Fee")).ToList(),
            CashOnDelivery = Text(order, "payment_method") is "cod",
            Total = OptionalDecimal(order, "total"),
            // WooCommerce writes a refund as a total below zero.
            Refunded = Each(order, "refunds").Sum(refund => Math.Abs(Decimal(refund, "total"))),
        };
    }

    /// <summary>A delivery or fee line, whose <c>total</c> is before tax like the items'.</summary>
    private static StorefrontCharge ReadCharge(JsonElement line, string nameProperty, string otherwise)
    {
        var tax = Decimal(line, "total_tax");
        return new(Text(line, nameProperty) ?? otherwise, Decimal(line, "total") + tax, tax);
    }

    private static string StatusOf(JsonElement order) => (Text(order, "status") ?? "pending").ToLowerInvariant();

    private static DateTimeOffset CreatedAt(JsonElement order) => ProviderCreatedAt(order) ?? DateTimeOffset.UtcNow;

    /// <summary>The order's created time as WooCommerce sent it, or null when it has none.</summary>
    public static DateTimeOffset? ProviderCreatedAt(JsonElement order)
    {
        if (order.ValueKind == JsonValueKind.Object
            && Text(order, "date_created_gmt") is { } gmt
            && DateTime.TryParse(gmt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc))
        {
            return new DateTimeOffset(utc, TimeSpan.Zero);
        }

        return null;
    }

    /// <summary>
    /// WooCommerce line <c>subtotal</c> and <c>total</c> are before tax whether
    /// or not the store shows prices with tax; the gap between them is the discount.
    /// </summary>
    private static StorefrontLine? ReadLine(JsonElement item)
    {
        var quantity = item.TryGetProperty("quantity", out var q) && q.TryGetInt32(out var qty) ? qty : 0;
        if (quantity <= 0)
        {
            return null;
        }

        var title = Text(item, "name") ?? "WooCommerce item";
        var sku = Text(item, "sku");
        var variationId = Text(item, "variation_id") is { } v && v != "0" ? v : null;
        var productId = Text(item, "product_id") is { } p && p != "0" ? p : null;
        var fallbackKey = variationId is not null ? $"variation-{variationId}" : productId is not null ? $"product-{productId}" : null;

        var subtotal = Decimal(item, "subtotal");
        var total = Decimal(item, "total");
        var taxBase = total > 0m ? total : subtotal;
        var tax = total > 0m ? Decimal(item, "total_tax") : Decimal(item, "subtotal_tax");
        var taxRate = taxBase > 0m ? Math.Clamp(Math.Round(tax / taxBase * 100m, 2), 0m, 100m) : 0m;
        var discountPercent = subtotal > 0m ? Math.Clamp(Math.Round((subtotal - total) / subtotal * 100m, 2), 0m, 100m) : 0m;

        return new(
            StorefrontOrder.LineKey(sku, fallbackKey, title),
            sku,
            title.Length > 150 ? title[..150] : title,
            quantity,
            OrderAmounts.Money(subtotal / quantity),
            discountPercent,
            taxRate);
    }

    private static StorefrontAddress? ReadAddress(JsonElement order, string property)
    {
        if (!order.TryGetProperty(property, out var a) || a.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var address = new StorefrontAddress(
            Join(Text(a, "first_name"), Text(a, "last_name")) ?? Text(a, "company"),
            Text(a, "address_1"),
            Text(a, "address_2"),
            Text(a, "city"),
            Text(a, "state"),
            Text(a, "postcode"),
            Text(a, "country")?.ToUpperInvariant(),
            Text(a, "phone"));
        return address.Line1 is null && address.City is null ? null : address;
    }
}
