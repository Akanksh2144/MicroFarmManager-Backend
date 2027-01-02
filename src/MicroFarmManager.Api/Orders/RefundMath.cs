using MicroFarmManager.Api.Endpoints;

namespace MicroFarmManager.Api.Orders;

/// <summary>A line of an order as a refund sees it. The delivery charge is a line of one.</summary>
/// <param name="Refunded">How many were refunded after the order was sent.</param>
/// <param name="Unit">g or ml when it was weighed at the counter. Every count of it is then in that.</param>
internal sealed record RefundLine(
    Guid Id, string Kind, int Ordered, int Refunded, decimal UnitPrice, decimal TaxRatePercent, decimal DiscountPercent, bool PriceIncludesTax,
    string? Unit = null)
{
    /// <summary>How many can still be refunded.</summary>
    public int Left => Ordered - Refunded;

    public OrderLineAmounts Of(int quantity) =>
        OrderAmounts.Line(quantity, UnitPrice, TaxRatePercent, DiscountPercent, PriceIncludesTax, Unit);
}

/// <param name="Amount">What the customer was charged for them, after discount and with tax.</param>
/// <param name="Tax">The tax in <paramref name="Amount"/>.</param>
internal sealed record RefundShare(decimal Amount, decimal Tax);

/// <summary>What an order is worth, and what the brand holds for it.</summary>
/// <param name="Total">What its lines add up to.</param>
/// <param name="Reduced">How much less it's worth than that.</param>
/// <param name="Paid">What the customer has paid, before refunds.</param>
/// <param name="Refunded">What went back, or is on its way.</param>
internal sealed record OrderMoney(decimal Total, decimal Reduced, decimal Paid, decimal Refunded)
{
    public decimal Worth => Total - Reduced;

    public decimal Held => Paid - Refunded;

    /// <summary>What the customer still owes.</summary>
    public decimal Due => Math.Max(Worth - Held, 0m);

    /// <summary>What the brand holds and shouldn't.</summary>
    public decimal Extra => Math.Max(Held - Worth, 0m);

    /// <summary>The most a refund can come to: all of what's paid, and all of what's still owed.</summary>
    public decimal Most => Math.Max(Worth, Held);
}

/// <param name="Back">Money that goes back to the customer.</param>
/// <param name="ReducedBy">How much less the order is worth afterwards.</param>
internal sealed record RefundSplit(decimal Back, decimal ReducedBy);

/// <summary>One payment on an order, and what of it hasn't gone back yet.</summary>
/// <param name="Id">Null when only the total of a payment link is known.</param>
/// <param name="ByRazorpay">Razorpay can send it back itself.</param>
internal sealed record PaidPart(Guid? Id, decimal Left, bool ByRazorpay);

/// <summary>
/// The sums behind a refund. Refunding an order bit by bit always comes to exactly what its lines cost,
/// because each bit is the line's price before less its price after.
/// </summary>
internal static class RefundMath
{
    /// <summary>What <paramref name="quantity"/> more of a line are worth.</summary>
    public static RefundShare Share(RefundLine line, int quantity)
    {
        var before = line.Of(line.Left);
        var after = line.Of(line.Left - quantity);
        var amount = before.Total - after.Total;
        // Each is rounded on its own, so a paisa of tax can move between two refunds, never out of the price.
        return new(amount, Math.Clamp(before.Tax - after.Tax, 0m, amount));
    }

    /// <summary>What to offer when these items are chosen: their price, with anything paid too much.</summary>
    public static decimal Suggested(OrderMoney order, decimal items) => Math.Min(items + order.Extra, order.Most);

    /// <summary>
    /// What refunding <paramref name="amount"/> does. What they still owe goes down first, and money goes back only
    /// after that. Anything paid too much goes back without making the order worth less.
    /// </summary>
    /// <param name="items">What the chosen items are worth.</param>
    public static RefundSplit Split(OrderMoney order, decimal amount, decimal items)
    {
        var back = Math.Clamp(amount - order.Due, 0m, Math.Max(order.Held, 0m));
        var fromExtra = amount > items ? Math.Min(order.Extra, amount - items) : 0m;
        return new(back, Math.Min(amount - fromExtra, order.Worth));
    }

    /// <summary>
    /// Which payments the money goes back to. One that covers it all is best, so the customer gets it in one go.
    /// Razorpay's come first, because those need nobody to do anything.
    /// </summary>
    public static IReadOnlyList<(PaidPart Part, decimal Amount)> Parts(decimal back, IReadOnlyList<PaidPart> payments)
    {
        var parts = new List<(PaidPart, decimal)>();
        var left = back;
        foreach (var payment in payments.Where(p => p.Left > 0m).OrderByDescending(p => p.ByRazorpay).ThenByDescending(p => p.Left))
        {
            if (left <= 0m)
            {
                break;
            }

            var amount = Math.Min(left, payment.Left);
            parts.Add((payment, amount));
            left -= amount;
        }

        return left > 0m ? [.. parts, (new PaidPart(null, left, ByRazorpay: false), left)] : parts;
    }
}
