using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;

namespace MicroFarmManager.Api.Orders;

/// <summary>A line of an order as its bill sees it. The delivery charge is a line of one.</summary>
/// <param name="Refunded">How many were refunded after it was sent. They aren't sold, so they aren't on the bill.</param>
/// <param name="RateNow">The GST rate its product has today, or the brand's usual one when it has no product.</param>
/// <param name="NeedsRate">Nobody has said what GST its product has.</param>
internal sealed record BillableLine(
    Guid Id,
    Guid? ProductId,
    string Kind,
    string Name,
    string? Hsn,
    int Quantity,
    int Refunded,
    decimal UnitPrice,
    decimal TaxRatePercent,
    decimal DiscountPercent,
    bool PriceIncludesTax,
    decimal RateNow,
    bool NeedsRate)
{
    /// <summary>The product it's a size of, where its GST rate and HSN code are set.</summary>
    public Guid? ProductGroupId { get; init; }

    /// <summary>g or ml when it was weighed at the counter.</summary>
    public string? Unit { get; init; }

    public int Left => Quantity - Refunded;

    public bool IsProduct => Kind == SalesOrderLineKinds.Product;

    /// <summary>A note from a spreadsheet is a line too, but nobody sold anything with it.</summary>
    public bool IsNote => IsProduct && ProductId is null && UnitPrice == 0m;

    public OrderLineAmounts Of(int quantity) => OrderAmounts.Line(quantity, UnitPrice, TaxRatePercent, DiscountPercent, PriceIncludesTax, Unit);
}

/// <param name="Goods">Every product on the order, with the GST rate it has on the bill.</param>
/// <param name="Delivery">The delivery charge, with a part for each rate.</param>
/// <param name="Changed">The order itself has other rates, so it gets these first.</param>
internal sealed record RatedOrder(IReadOnlyList<BillableLine> Goods, IReadOnlyList<OrderLineAmounts> Delivery, bool Changed)
{
    /// <summary>The delivery charge went back to the customer, so it isn't on a bill that's made now.</summary>
    public bool IsDeliveryRefunded { get; init; }

    /// <summary>The order's totals with these rates. Only the tax inside them can differ from what they were.</summary>
    public OrderHeaderAmounts Header => OrderAmounts.Header([.. Goods.Select(g => g.Of(g.Quantity)), .. Delivery]);
}

/// <param name="LineId">The order's line it's for. Null for delivery, and for what was kept.</param>
internal sealed record BillItem(Guid? LineId, string? Hsn, OrderItem Item)
{
    public OrderLineAmounts Amounts => Item.Amounts;
}

/// <param name="Gst">Empty for a brand that doesn't charge GST.</param>
/// <param name="Subtotal">Before the discount, and without GST.</param>
internal sealed record WorkedOutBill(
    string BillType, IReadOnlyList<BillItem> Items, IReadOnlyList<GstPart> Gst, decimal Subtotal, decimal Discount, decimal Tax, decimal Total);

/// <summary>
/// The sums behind an online order's bill. It always comes to what the order is worth, to the paisa, whatever came off
/// or was kept after it was placed.
/// </summary>
internal static class BillMath
{
    /// <summary>What the brand kept for items that came off the order, as <c>invoice_lines.line_kind</c>.</summary>
    public const string Kept = "kept";

    private const string KeptName = "Cancellation charge";

    /// <summary>
    /// The GST each line has on a bill. Someone may have ordered before the brand gave a product its rate, or before it
    /// stopped charging GST. The GST is inside what they agreed to pay, so nobody pays more.
    /// </summary>
    /// <param name="today">
    /// Use every product's rate of today. Without it a rate the order already has stays, because that's what was sold.
    /// </param>
    public static RatedOrder Rate(string gstType, IReadOnlyList<BillableLine> lines, bool today)
    {
        var goods = lines.Where(l => l.IsProduct).ToList();
        var fees = lines.Where(l => !l.IsProduct).Select(l => l.Of(1)).OrderBy(f => f.TaxRatePercent).ToList();
        var rated = goods.Select(line => gstType == GstTypes.Registered ? WithRate(line, today) : WithoutGst(line)).ToList();

        var fee = fees.Sum(f => f.Total);
        var sold = rated.Where(l => l is { Left: > 0, IsNote: false }).ToList();
        var delivery = fee <= 0m
            ? []
            : gstType == GstTypes.Registered && sold.Count > 0
                ? GstSums.Delivery([.. sold.Select(l => Item(l, l.Left))], fee)
                : gstType == GstTypes.Registered ? fees : [OrderAmounts.DeliveryFee(fee)];
        var changed = !rated.SequenceEqual(goods)
            || !delivery.Select(d => (d.TaxRatePercent, d.Total)).SequenceEqual(fees.Where(f => f.Total > 0m).Select(f => (f.TaxRatePercent, f.Total)));
        return new RatedOrder(rated, delivery, changed) { IsDeliveryRefunded = lines.Where(l => !l.IsProduct).All(l => l.Left <= 0) };
    }

    /// <param name="worth">What the customer pays for the order, whatever its lines add up to.</param>
    /// <param name="toOtherState">The parcel goes to another state than the brand's.</param>
    public static WorkedOutBill Work(string gstType, RatedOrder order, decimal worth, bool toOtherState)
    {
        var sold = order.Goods.Where(l => l is { Left: > 0, IsNote: false }).ToList();
        List<BillItem> items =
        [
            .. sold.Select(l => new BillItem(l.Id, l.Hsn, Item(l, l.Left))),
            .. (order.IsDeliveryRefunded ? [] : order.Delivery).Select(d => Extra(SalesOrderLineKinds.DeliveryFee, SalesOrderLineKinds.DeliveryFeeName, d)),
        ];

        var sum = items.Sum(i => i.Amounts.Total);
        if (sum > worth)
        {
            items = TakeOff(items, sum - worth, sum);
        }
        else if (sum < worth)
        {
            // It's part of the sale, so it has the GST of what was sold.
            var goods = (sold.Count > 0 ? sold : order.Goods).Select(l => Item(l, Math.Max(l.Left, 1))).ToList();
            var kept = gstType == GstTypes.Registered && goods.Count > 0
                ? GstSums.Delivery(goods, worth - sum)
                : [OrderAmounts.DeliveryFee(worth - sum)];
            items.AddRange(kept.Select(k => Extra(Kept, KeptName, k)));
        }

        var gst = gstType == GstTypes.Registered ? GstSums.Of([.. items.Select(i => i.Item)], toOtherState) : [];
        var tax = gst.Sum(g => g.Tax);
        var discount = items.Sum(i => i.Amounts.Discount);
        return new WorkedOutBill(
            BillTypes.For(gstType, [.. items.Select(i => i.Amounts.TaxRatePercent)]), items, gst, worth + discount - tax, discount, tax, worth);
    }

    private static BillableLine WithRate(BillableLine line, bool today) =>
        line.IsNote || line.TaxRatePercent == line.RateNow ? line
        : line.TaxRatePercent == 0m || (today && line.PriceIncludesTax) ? line with { TaxRatePercent = line.RateNow, PriceIncludesTax = true }
        : line;

    /// <summary>GST that was added on top of a price stays, because without it they'd have paid less. Such an order can't have a bill.</summary>
    private static BillableLine WithoutGst(BillableLine line) =>
        line is { TaxRatePercent: > 0m, PriceIncludesTax: true } ? line with { TaxRatePercent = 0m } : line;

    private static OrderItem Item(BillableLine line, int quantity) =>
        new(line.ProductId, line.Kind, line.Name, string.Empty, quantity, line.Of(quantity), null);

    private static BillItem Extra(string kind, string name, OrderLineAmounts amounts) =>
        new(null, null, new OrderItem(null, kind, name, string.Empty, 1, amounts, null));

    /// <summary>Takes more off every line, shared by what each costs, delivery too. Together that's all of it.</summary>
    private static List<BillItem> TakeOff(List<BillItem> items, decimal off, decimal sum)
    {
        decimal soFar = 0m, given = 0m;
        return items.Select(item =>
        {
            var was = item.Amounts;
            soFar += was.Total;
            var share = OrderAmounts.Money(off * soFar / sum) - given;
            given += share;
            var left = was.Total - share;
            var beforeGst = was.PriceIncludesTax ? left : left / (1 + was.TaxRatePercent / 100m);
            return item with
            {
                Item = item.Item with
                {
                    Amounts = OrderAmounts.Line(
                        item.Item.Quantity, was.UnitPrice, was.TaxRatePercent, OrderAmounts.PercentOff(was.Gross - beforeGst, was.Gross), was.PriceIncludesTax,
                        was.Unit),
                },
            };
        }).ToList();
    }
}
