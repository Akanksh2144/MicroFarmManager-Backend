using System.Globalization;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;

namespace MicroFarmManager.Api.Orders;

/// <summary>Something off, in rupees or in percent. Never both.</summary>
internal sealed record PosDiscount(decimal? Amount, decimal? Percent)
{
    public decimal Off(decimal price) =>
        Percent is { } percent ? OrderAmounts.Money(price * percent / 100m) : OrderAmounts.Money(Amount ?? 0m);
}

/// <param name="Price">What one costs at the counter, with any GST in it. For something weighed, what one gram or millilitre costs.</param>
/// <param name="Unit">g or ml when it was weighed. <paramref name="Quantity"/> is then in that.</param>
internal sealed record PosLine(
    Guid? ProductId, string Name, string Sku, string? Hsn, int Quantity, decimal Price, decimal TaxRatePercent, PosDiscount? Discount, string? Unit = null);

/// <param name="Lines">In the order they were added, each with its share of what came off the whole bill.</param>
/// <param name="Gross">Before any discount.</param>
/// <param name="Discount">Everything that came off, item by item and off the whole bill.</param>
/// <param name="RoundedOff">Paise left off to reach a whole rupee.</param>
/// <param name="Total">What they pay.</param>
internal sealed record PosTotals(
    IReadOnlyList<OrderItem> Lines, decimal Gross, decimal Discount, decimal RoundedOff, decimal Total, IReadOnlyList<GstPart> Gst)
{
    public decimal Tax => Gst.Sum(g => g.Tax);

    /// <summary>
    /// Whether what came off is within <paramref name="percent"/> of the price. A percent off each item is rounded
    /// item by item, so together they may come to a few paise more than the same percent off the bill.
    /// </summary>
    public bool IsWithin(decimal percent) => Discount <= OrderAmounts.Money(Gross * percent / 100m) + 0.01m * Lines.Count;
}

/// <summary>
/// Adds up a counter bill. In a shop every price has its GST in it, so ₹50 off is ₹50 off what they pay. The POS shows
/// the same sums as staff type, and the server refuses a sale whose total isn't the one they saw.
/// </summary>
internal static class PosBill
{
    /// <summary>What one costs at the counter. A brand that can't charge GST charges the price as it's written.</summary>
    public static decimal CounterPrice(decimal price, decimal taxRatePercent, bool priceIncludesTax, string? gstType) =>
        priceIncludesTax || gstType is not GstTypes.Registered ? price : OrderAmounts.Money(price * (1 + taxRatePercent / 100m));

    public static decimal RateFor(string? gstType, decimal taxRatePercent) => gstType == GstTypes.Registered ? taxRatePercent : 0m;

    /// <summary>What's off a line can't be more than the line, and the same for the bill.</summary>
    public static PosTotals Total(IReadOnlyList<PosLine> lines, PosDiscount? billDiscount)
    {
        var priced = lines.Select(line =>
        {
            var exact = line.Quantity * line.Price;
            var gross = OrderAmounts.Money(exact);
            var off = Math.Min(line.Discount?.Off(gross) ?? 0m, gross);
            return (Line: line, Exact: exact, Gross: gross, Off: off, Left: gross - off);
        }).ToList();

        var left = priced.Sum(p => p.Left);
        var billOff = Math.Min(billDiscount?.Off(left) ?? 0m, left);

        // Each gets what the discount comes to up to it, less what the ones before it got, so nothing is lost to rounding.
        decimal soFar = 0m, given = 0m;
        var items = priced.Select(p =>
        {
            soFar += p.Left;
            var share = left <= 0m ? 0m : OrderAmounts.Money(billOff * soFar / left) - given;
            given += share;
            // A weight can come to half a paisa, so the percent is of the exact price: that lands on what's left to pay.
            var percent = p.Off + share <= 0m ? 0m : OrderAmounts.PercentOff(p.Exact - (p.Left - share), p.Exact);
            return new OrderItem(
                p.Line.ProductId,
                SalesOrderLineKinds.Product,
                p.Line.Name,
                p.Line.Sku,
                p.Line.Quantity,
                OrderAmounts.Line(
                    p.Line.Quantity, p.Line.Price, p.Line.TaxRatePercent, percent, priceIncludesTax: true, p.Line.Unit),
                null);
        }).ToList();

        var sum = items.Sum(i => i.Amounts.Total);
        var total = Math.Floor(sum);
        return new PosTotals(items, priced.Sum(p => p.Gross), priced.Sum(p => p.Gross) - sum, sum - total, total, GstSums.Of(items));
    }
}

/// <summary>
/// A bill number: the counter's prefix, the tax year and five digits, such as VFARA-2627-00012. That's 16 characters,
/// the most GST allows. The order has the same number, so staff only ever see one.
/// </summary>
internal sealed partial record PosBillNumber(string Prefix, string Year, int Number)
{
    public const int Last = 99_999;

    /// <summary>The way it's stored. People see it in capitals.</summary>
    public override string ToString() => $"{Prefix}-{Year}-{Number.ToString("00000", CultureInfo.InvariantCulture)}";

    public string Shown => ToString().ToUpperInvariant();

    public static PosBillNumber? Parse(string? text)
    {
        var match = Pattern().Match(text?.Trim().ToLowerInvariant() ?? string.Empty);
        return match.Success
            ? new(match.Groups[1].Value, match.Groups[2].Value, int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture))
            : null;
    }

    /// <summary>April to March, as 2627 for 2026 to 2027.</summary>
    public static string YearOf(DateOnly day)
    {
        var start = day.Month >= 4 ? day.Year : day.Year - 1;
        return $"{start % 100:00}{(start + 1) % 100:00}";
    }

    [GeneratedRegex("^([a-z][a-z0-9]{2,4})-([0-9]{4})-([0-9]{5})$")]
    private static partial Regex Pattern();
}
