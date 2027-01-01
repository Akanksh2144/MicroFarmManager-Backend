using MicroFarmManager.Api.Endpoints;

namespace MicroFarmManager.Api.Orders;

/// <summary>A line of a bill, and what its credit notes left of it.</summary>
/// <param name="OrderLineId">Null once the line came off the order.</param>
/// <param name="Left">With GST.</param>
internal sealed record BilledLine(
    Guid Id, Guid? OrderLineId, Guid? ProductId, string Kind, string Name, decimal TaxRatePercent, int QuantityLeft, decimal Left);

/// <summary>Something the customer got their money back for.</summary>
/// <param name="Amount">What they were charged for it, with GST.</param>
internal sealed record CreditedItem(Guid? OrderLineId, Guid? ProductId, string Kind, int Quantity, decimal Amount);

/// <param name="Kind">As on the bill, or <see cref="CreditMath.PriceLowered"/> when they paid less for something they kept.</param>
internal sealed record CreditLine(BilledLine Of, string Kind, int Quantity, decimal Amount);

/// <param name="Gst">What comes off for each rate. Empty when no GST does.</param>
/// <param name="RoundedOff">The paise a counter bill left off, when all of it comes off.</param>
/// <param name="Total">What comes off the bill.</param>
internal sealed record WorkedOutCredit(IReadOnlyList<CreditLine> Lines, IReadOnlyList<GstPart> Gst, decimal RoundedOff, decimal Total)
{
    public decimal Tax => Gst.Sum(g => g.Tax);

    public decimal Subtotal => Total + RoundedOff - Tax;
}

/// <summary>
/// The sums behind a credit note. Every note is worked out from what the ones before it left, so a bill that's refunded
/// bit by bit always comes to exactly nothing, its GST too.
/// </summary>
internal static class CreditMath
{
    public const string PriceLowered = "price_lowered";

    /// <summary>The law's last date for taking GST off a bill: 30 November after the tax year it's from.</summary>
    public static DateOnly LastDay(DateOnly billed) => new(billed.Month >= 4 ? billed.Year + 1 : billed.Year, 11, 30);

    /// <param name="lines">All of the bill's lines, with what's left of each.</param>
    /// <param name="gst">What's left of the bill's GST, for each rate. Empty for a brand that doesn't charge it.</param>
    /// <param name="roundedOff">The paise a counter bill left off.</param>
    /// <param name="off">How much comes off. All of what's left when it's that much or more.</param>
    /// <param name="items">What it's for. What they don't cover is a lower price for what the customer kept.</param>
    /// <param name="lowersGst">False once the last date is over. Then nobody may take GST off any more.</param>
    public static WorkedOutCredit Work(
        IReadOnlyList<BilledLine> lines, IReadOnlyList<GstPart> gst, decimal roundedOff, decimal off, IReadOnlyList<CreditedItem> items, bool lowersGst)
    {
        var left = lines.Sum(l => l.Left) - roundedOff;
        var isAll = off >= left;
        var credited = isAll ? Everything(lines) : Some(lines, off, items);
        return new WorkedOutCredit(credited, lowersGst ? Gst(credited, gst) : [], isAll ? roundedOff : 0m, isAll ? left : off);
    }

    private static List<CreditLine> Everything(IReadOnlyList<BilledLine> lines) =>
    [
        .. lines.Where(l => l.Left > 0m || l.QuantityLeft > 0)
            .Select(l => new CreditLine(l, l.QuantityLeft > 0 ? l.Kind : PriceLowered, Math.Max(l.QuantityLeft, 1), l.Left)),
    ];

    private static List<CreditLine> Some(IReadOnlyList<BilledLine> lines, decimal off, IReadOnlyList<CreditedItem> items)
    {
        var left = lines.ToDictionary(l => l.Id, l => l.Left);
        var units = lines.ToDictionary(l => l.Id, l => l.QuantityLeft);

        // A line that came off the order is found by what it was.
        var chosen = new List<(BilledLine Line, CreditedItem Item)>();
        foreach (var item in items)
        {
            var line = lines.FirstOrDefault(l => item.OrderLineId is not null && l.OrderLineId == item.OrderLineId && units[l.Id] >= item.Quantity)
                ?? lines.FirstOrDefault(l => l.Kind == item.Kind && l.ProductId == item.ProductId && units[l.Id] >= item.Quantity);
            if (line is not null)
            {
                units[line.Id] -= item.Quantity;
                chosen.Add((line, item));
            }
        }

        // Staff can give back less than the items cost. Then each gets its share of that.
        var wanted = chosen.Sum(c => c.Item.Amount);
        var shares = Share(Math.Min(off, wanted), [.. chosen.Select(c => c.Item.Amount)]);
        var credited = new List<CreditLine>();
        foreach (var ((line, item), share) in chosen.Zip(shares))
        {
            var amount = Math.Min(share, left[line.Id]);
            left[line.Id] -= amount;
            credited.Add(new CreditLine(line, line.Kind, item.Quantity, amount));
        }

        var rest = off - credited.Sum(c => c.Amount);
        if (rest > 0m)
        {
            var lowered = lines.Where(l => left[l.Id] > 0m).ToList();
            credited.AddRange(lowered.Zip(Share(rest, [.. lowered.Select(l => left[l.Id])]))
                .Where(l => l.Second > 0m)
                .Select(l => new CreditLine(l.First, PriceLowered, 1, l.Second)));
        }

        return credited;
    }

    /// <summary>Shares an amount by what each part is, never more than the part. Together they're the amount.</summary>
    private static decimal[] Share(decimal amount, IReadOnlyList<decimal> parts)
    {
        var all = parts.Sum();
        var shares = new decimal[parts.Count];
        if (all <= 0m)
        {
            return shares;
        }

        decimal soFar = 0m, given = 0m;
        for (var i = 0; i < parts.Count; i++)
        {
            soFar += parts[i];
            shares[i] = Math.Clamp(OrderAmounts.Money(amount * soFar / all) - given, 0m, parts[i]);
            given += shares[i];
        }

        // A paisa that rounding left over goes where there's still room for it.
        for (var i = 0; i < parts.Count && given < amount; i++)
        {
            var more = Math.Min(amount - given, parts[i] - shares[i]);
            shares[i] += more;
            given += more;
        }

        return shares;
    }

    /// <summary>
    /// The GST in what comes off, worked out like on a bill. CGST and SGST stay the same, because each half is worked out
    /// once.
    /// </summary>
    private static List<GstPart> Gst(IReadOnlyList<CreditLine> credited, IReadOnlyList<GstPart> gst)
    {
        var parts = new List<GstPart>();
        foreach (var left in gst.OrderBy(g => g.TaxRatePercent))
        {
            var off = credited.Where(c => c.Of.TaxRatePercent == left.TaxRatePercent).Sum(c => c.Amount);
            if (off <= 0m)
            {
                continue;
            }

            var stays = left.Taxable + left.Tax - off;
            var rate = left.TaxRatePercent;
            var igst = left.Igst == 0m ? 0m : Tax(left.Igst, rate / (100m + rate), off, stays, amount => amount);
            var half = left.Cgst == 0m ? 0m : Tax(left.Cgst, rate / 2m / (100m + rate), off, stays, Half);
            parts.Add(new GstPart(rate, off - igst - half - half, half, half, igst));
        }

        return parts;
    }

    /// <summary>
    /// The tax in <paramref name="off"/>. What's left of it then stays within a paisa of the tax in what stays, so many
    /// small notes never drift, and the last one takes off exactly the rest.
    /// </summary>
    /// <param name="left">The tax that's still on the bill.</param>
    /// <param name="most">The most tax an amount can hold. With a few paise, rounding could make it more than that.</param>
    private static decimal Tax(decimal left, decimal share, decimal off, decimal stays, Func<decimal, decimal> most)
    {
        var even = left - OrderAmounts.Money(stays * share);
        var tax = stays <= 0m ? left : Math.Clamp(OrderAmounts.Money(off * share), even - 0.01m, even + 0.01m);
        return Math.Clamp(tax, 0m, Math.Min(most(off), left));
    }

    private static decimal Half(decimal amount) => Math.Floor(amount * 50m) / 100m;
}
