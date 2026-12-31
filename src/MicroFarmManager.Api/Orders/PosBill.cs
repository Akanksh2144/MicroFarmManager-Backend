using System.Globalization;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;

namespace MicroFarmManager.Api.Orders;

/// <summary>What a brand is for GST, as <c>organizations.gst_type</c>.</summary>
internal static class GstTypes
{
    public const string Registered = "registered";
    public const string Composition = "composition";
    public const string Unregistered = "unregistered";

    public static readonly string[] All = [Registered, Composition, Unregistered];
}

/// <summary>What a bill is called by law, as <c>invoices.bill_type</c>.</summary>
internal static class BillTypes
{
    public const string TaxInvoice = "tax_invoice";
    public const string BillOfSupply = "bill_of_supply";
    public const string Both = "invoice_cum_bill_of_supply";
    public const string Receipt = "receipt";

    /// <param name="rates">The GST rate of each item on it.</param>
    public static string For(string gstType, IReadOnlyCollection<decimal> rates) => gstType switch
    {
        GstTypes.Unregistered => Receipt,
        GstTypes.Composition => BillOfSupply,
        _ when rates.All(r => r > 0m) => TaxInvoice,
        _ when rates.All(r => r == 0m) => BillOfSupply,
        _ => Both,
    };
}

/// <summary>Something off, in rupees or in percent. Never both.</summary>
internal sealed record PosDiscount(decimal? Amount, decimal? Percent)
{
    public decimal Off(decimal price) =>
        Percent is { } percent ? OrderAmounts.Money(price * percent / 100m) : OrderAmounts.Money(Amount ?? 0m);
}

/// <param name="Price">What one costs at the counter, with any GST in it.</param>
internal sealed record PosLine(
    Guid? ProductId, string Name, string Sku, string? Hsn, int Quantity, decimal Price, decimal TaxRatePercent, PosDiscount? Discount);

/// <summary>The GST of one rate on a bill.</summary>
internal sealed record GstPart(decimal TaxRatePercent, decimal Taxable, decimal Cgst, decimal Sgst)
{
    public decimal Tax => Cgst + Sgst;
}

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
            var gross = OrderAmounts.Money(line.Quantity * line.Price);
            var off = Math.Min(line.Discount?.Off(gross) ?? 0m, gross);
            return (Line: line, Gross: gross, Off: off, Left: gross - off);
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
            return new OrderItem(
                p.Line.ProductId,
                SalesOrderLineKinds.Product,
                p.Line.Name,
                p.Line.Sku,
                p.Line.Quantity,
                OrderAmounts.Line(
                    p.Line.Quantity, p.Line.Price, p.Line.TaxRatePercent, OrderAmounts.PercentOff(p.Off + share, p.Gross), priceIncludesTax: true),
                null);
        }).ToList();

        var sum = items.Sum(i => i.Amounts.Total);
        var total = Math.Floor(sum);
        return new PosTotals(items, priced.Sum(p => p.Gross), priced.Sum(p => p.Gross) - sum, sum - total, total, Gst(items));
    }

    /// <summary>
    /// The GST for each rate. CGST and SGST have to be the same, so each is worked out once and what's left is the
    /// taxable value. Together they always add up to what was charged.
    /// </summary>
    public static IReadOnlyList<GstPart> Gst(IReadOnlyList<OrderItem> items) => items
        .GroupBy(i => i.Amounts.TaxRatePercent)
        .OrderBy(g => g.Key)
        .Select(g =>
        {
            var charged = g.Sum(i => i.Amounts.Total);
            var half = OrderAmounts.Money(charged * g.Key / 2m / (100m + g.Key));
            return new GstPart(g.Key, charged - half - half, half, half);
        })
        .ToList();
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

/// <summary>A GST number and the state it belongs to.</summary>
internal static partial class Gstin
{
    /// <summary>Union territories without their own assembly, where the state's half is called UTGST.</summary>
    private static readonly string[] UnionTerritories = ["04", "26", "31", "35", "38"];

    public static bool IsValid(string? value) => value is not null && Pattern().IsMatch(value.Trim());

    public static string? StateCode(string? value) => IsValid(value) ? value!.Trim()[..2] : null;

    public static bool IsUnionTerritory(string? stateCode) => stateCode is not null && UnionTerritories.Contains(stateCode);

    [GeneratedRegex("^[0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][1-9A-Z]Z[0-9A-Z]$")]
    private static partial Regex Pattern();
}
