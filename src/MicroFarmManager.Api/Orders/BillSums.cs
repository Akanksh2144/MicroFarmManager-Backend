using MicroFarmManager.Api.Endpoints;

namespace MicroFarmManager.Api.Orders;

/// <summary>What a line on our bill to a brand is.</summary>
internal static class BillLineKinds
{
    /// <summary>Our part of a month's online sales.</summary>
    public const string Fee = "fee";

    /// <summary>Setting up the brand's own app, one time.</summary>
    public const string Setup = "setup";
    public const string Extra = "extra";

    /// <summary>Something off, such as a mistake on an earlier bill.</summary>
    public const string Off = "off";

    public static readonly string[] Extras = [Setup, Extra, Off];
}

/// <summary>An extra line that waits for a bill.</summary>
/// <param name="Left">What no bill has yet, before GST. Never below zero, also for something off.</param>
/// <param name="AddedOn">The day it was added, on the brand's own clock.</param>
internal sealed record WaitingExtra(Guid Id, string Kind, string Label, decimal Left, DateOnly AddedOn);

/// <param name="Amount">Before GST, and below zero for something off.</param>
/// <param name="ExtraId">The extra line it came from.</param>
internal sealed record NewBillLine(string Kind, string Label, decimal Amount, Guid? ExtraId);

/// <param name="RatePercent">Null when we charge no GST.</param>
internal sealed record BillGst(decimal? RatePercent, decimal Cgst, decimal Sgst, decimal Igst)
{
    public static readonly BillGst None = new(null, 0m, 0m, 0m);

    public decimal Total => Cgst + Sgst + Igst;
}

/// <summary>The sums behind our bill to a brand.</summary>
internal static class BillSums
{
    /// <summary>A bill is due this many days after the day it's made, so the one from the 1st is due on the 10th.</summary>
    public const int DaysToPay = 9;

    /// <summary>
    /// The lines of a month's bill. Something off never takes it below zero: what's left waits for the next one. Without
    /// anything to pay for there's no bill, so it has no lines.
    /// </summary>
    /// <param name="fee">What the month comes to, before GST.</param>
    /// <param name="waiting">The lines added until the month was over, oldest first.</param>
    public static IReadOnlyList<NewBillLine> Lines(string feeLabel, decimal fee, IReadOnlyList<WaitingExtra> waiting)
    {
        var lines = new List<NewBillLine>();
        if (fee > 0m)
        {
            lines.Add(new(BillLineKinds.Fee, feeLabel, fee, null));
        }

        lines.AddRange(waiting.Where(w => w.Kind != BillLineKinds.Off && w.Left > 0m).Select(w => new NewBillLine(w.Kind, w.Label, w.Left, w.Id)));
        var left = lines.Sum(l => l.Amount);
        foreach (var off in waiting.Where(w => w.Kind == BillLineKinds.Off && w.Left > 0m))
        {
            var part = Math.Min(off.Left, left);
            if (part > 0m)
            {
                lines.Add(new(off.Kind, off.Label, -part, off.Id));
                left -= part;
            }
        }

        return lines;
    }

    /// <summary>The GST on top: half and half in our own state, and all of it as IGST in another.</summary>
    /// <param name="rate">Null when we have no GST number.</param>
    /// <param name="toOtherState">The brand is in another state than we are.</param>
    public static BillGst Gst(decimal subtotal, decimal? rate, bool toOtherState)
    {
        if (rate is not { } percent)
        {
            return BillGst.None;
        }

        if (toOtherState)
        {
            return new(percent, 0m, 0m, OrderAmounts.Money(subtotal * percent / 100m));
        }

        var half = OrderAmounts.Money(subtotal * percent / 200m);
        return new(percent, half, half, 0m);
    }
}
