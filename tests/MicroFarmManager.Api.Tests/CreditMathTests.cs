using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Infrastructure.Persistence;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>A credit note. However a bill is refunded, its notes have to come to exactly the bill, and to its GST.</summary>
public sealed class CreditMathTests
{
    private static BilledLine Line(decimal left, decimal rate, int quantity = 1, string kind = SalesOrderLineKinds.Product) => new(
        Guid.NewGuid(), Guid.NewGuid(), kind == SalesOrderLineKinds.Product ? Guid.NewGuid() : null, kind, "Honey", rate, quantity, left);

    private static CreditedItem Item(BilledLine line, int quantity, decimal amount) => new(line.OrderLineId, line.ProductId, line.Kind, quantity, amount);

    private static IReadOnlyList<GstPart> GstOf(IEnumerable<BilledLine> lines, bool toOtherState = false) => GstSums.Of(
        [.. lines.Select(l => new OrderItem(l.ProductId, l.Kind, l.Name, string.Empty, 1, OrderAmounts.Line(1, l.Left, l.TaxRatePercent, 0m, true), null))],
        toOtherState);

    private static WorkedOutCredit Credit(
        IReadOnlyList<BilledLine> lines, decimal off, params CreditedItem[] items) => CreditMath.Work(lines, GstOf(lines), 0m, off, items, lowersGst: true);

    private static (string Kind, int Quantity, decimal Amount)[] Said(WorkedOutCredit credit) => [.. credit.Lines.Select(l => (l.Kind, l.Quantity, l.Amount))];

    [Fact]
    public void OneItemTakesItsOwnPriceAndGstOff()
    {
        // The bill in the plan: ₹610 with ₹29.04 of GST in it.
        BilledLine[] lines = [Line(450m, 5m), Line(120m, 5m), Line(40m, 5m, kind: SalesOrderLineKinds.DeliveryFee)];
        var credit = Credit(lines, 120m, Item(lines[1], 1, 120m));

        Assert.Equal([("product", 1, 120m)], Said(credit));
        Assert.Equal((120m, 5.72m, 114.28m), (credit.Total, credit.Tax, credit.Subtotal));
        Assert.Equal([new GstPart(5m, 114.28m, 2.86m, 2.86m)], credit.Gst);
    }

    [Fact]
    public void AllOfItNamesEverythingThatWasLeft()
    {
        BilledLine[] lines = [Line(350m, 5m, quantity: 0), Line(240m, 18m, quantity: 2), Line(0m, 0m), Line(0m, 5m, quantity: 0)];
        var credit = Credit(lines, 1_000m);

        // The first was refunded before, and only part of its price went back then.
        Assert.Equal([(CreditMath.PriceLowered, 1, 350m), ("product", 2, 240m), ("product", 1, 0m)], Said(credit));
        Assert.Equal(590m, credit.Total);
        Assert.Equal(GstOf(lines).Sum(g => g.Tax), credit.Tax);
    }

    [Fact]
    public void LessThanTheItemsCostIsShared()
    {
        BilledLine[] lines = [Line(450m, 5m), Line(150m, 18m)];
        Assert.Equal([("product", 1, 75m), ("product", 1, 25m)], Said(Credit(lines, 100m, Item(lines[0], 1, 450m), Item(lines[1], 1, 150m))));
    }

    [Fact]
    public void MoreThanTheItemsCostLowersTheRest()
    {
        BilledLine[] lines = [Line(100m, 5m), Line(300m, 5m), Line(100m, 18m)];
        var credit = Credit(lines, 180m, Item(lines[0], 1, 100m));
        Assert.Equal([("product", 1, 100m), (CreditMath.PriceLowered, 1, 60m), (CreditMath.PriceLowered, 1, 20m)], Said(credit));
        Assert.Equal([5m, 18m], credit.Gst.Select(g => g.TaxRatePercent));

        // Without any items it's all a lower price.
        Assert.Equal([(CreditMath.PriceLowered, 1, 10m), (CreditMath.PriceLowered, 1, 30m), (CreditMath.PriceLowered, 1, 10m)], Said(Credit(lines, 50m)));
    }

    [Fact]
    public void AnItemThatCameOffTheOrderIsFoundByWhatItWas()
    {
        BilledLine[] lines = [Line(100m, 5m), Line(300m, 5m) with { OrderLineId = null }];
        var gone = new CreditedItem(null, lines[1].ProductId, SalesOrderLineKinds.Product, 1, 300m);
        Assert.Equal(lines[1], Assert.Single(Credit(lines, 300m, gone).Lines).Of);

        // One nobody can find still comes off.
        Assert.Equal(300m, Credit(lines, 300m, gone with { ProductId = Guid.NewGuid() }).Lines.Sum(l => l.Amount));
    }

    [Fact]
    public void AfterTheLastDateNoGstComesOff()
    {
        BilledLine[] lines = [Line(450m, 5m), Line(120m, 5m)];
        var credit = CreditMath.Work(lines, GstOf(lines), 0m, 120m, [Item(lines[1], 1, 120m)], lowersGst: false);
        Assert.Empty(credit.Gst);
        Assert.Equal((120m, 0m, 120m), (credit.Total, credit.Tax, credit.Subtotal));

        Assert.Equal(new DateOnly(2027, 11, 30), CreditMath.LastDay(new DateOnly(2026, 4, 1)));
        Assert.Equal(new DateOnly(2027, 11, 30), CreditMath.LastDay(new DateOnly(2027, 3, 31)));
        Assert.Equal(new DateOnly(2028, 11, 30), CreditMath.LastDay(new DateOnly(2027, 4, 1)));
    }

    [Fact]
    public void ACounterBillGivesItsPaiseBackAtTheEnd()
    {
        // ₹100.40 that was rounded down to ₹100.
        BilledLine[] lines = [Line(60.40m, 5m), Line(40m, 5m)];
        var first = CreditMath.Work(lines, GstOf(lines), 0.40m, 40m, [Item(lines[1], 1, 40m)], lowersGst: true);
        Assert.Equal((40m, 0m), (first.Total, first.RoundedOff));

        var left = After(lines, first);
        var last = CreditMath.Work(left, Left(GstOf(lines), first), 0.40m, 60m, [Item(left[0], 1, 60.40m)], lowersGst: true);
        Assert.Equal((60m, 0.40m, 60.40m), (last.Total, last.RoundedOff, last.Lines.Sum(l => l.Amount)));
        Assert.Equal(GstOf(lines).Sum(g => g.Tax), first.Tax + last.Tax);
    }

    /// <summary>Twenty thousand made-up bills, each refunded in steps people could take, down to nothing.</summary>
    [Fact]
    public void ManyRefundsAlwaysComeToTheBill()
    {
        var random = new Random(2027);
        decimal[] rates = [0m, 0.25m, 3m, 5m, 12m, 18m, 28m, 40m];
        for (var i = 0; i < 20_000; i++)
        {
            var toOtherState = random.Next(3) == 0;
            var isSmall = random.Next(5) == 0;
            BilledLine[] bill = [.. Enumerable.Range(0, random.Next(1, 6)).Select(_ => Line(
                random.Next(isSmall ? 12 : 90_000) / 100m, rates[random.Next(rates.Length)], random.Next(1, 5)))];
            var sum = bill.Sum(l => l.Left);
            var roundedOff = random.Next(4) == 0 ? sum - Math.Floor(sum) : 0m;
            var total = sum - roundedOff;
            if (total == 0m)
            {
                continue;
            }

            var gst = GstOf(bill, toOtherState);

            var (lines, gstLeft, left) = ((IReadOnlyList<BilledLine>)bill, gst, total);
            var notes = new List<WorkedOutCredit>();
            while (left > 0m)
            {
                var items = lines.Where(l => l.QuantityLeft > 0 && random.Next(2) == 0).Select(l =>
                {
                    var quantity = random.Next(1, l.QuantityLeft + 1);
                    return Item(l, quantity, OrderAmounts.Money(l.Left * quantity / l.QuantityLeft));
                }).ToArray();
                var off = random.Next(4) switch
                {
                    0 => left,
                    1 => Math.Min(items.Sum(x => x.Amount), left),
                    2 => 0.01m,
                    _ => random.Next((int)(left * 100m)) / 100m,
                };
                // Small steps would take forever, so a few of them are enough.
                off = notes.Count > 12 ? left : Math.Max(off, 0.01m);

                var note = CreditMath.Work(lines, gstLeft, roundedOff, off, items, lowersGst: true);
                notes.Add(note);
                Assert.Equal(off, note.Total);
                Assert.Equal(off + note.RoundedOff, note.Lines.Sum(l => l.Amount));
                Assert.Equal(off + note.RoundedOff, note.Gst.Sum(g => g.Taxable + g.Tax));
                Assert.All(note.Gst, g => Assert.True(g is { Taxable: >= 0m, Cgst: >= 0m, Igst: >= 0m } && g.Cgst == g.Sgst && (toOtherState ? g.Cgst : g.Igst) == 0m));
                // Its GST is what a bill for the same amount would have, give or take a few paise.
                Assert.All(note.Gst, g => Assert.InRange(g.Tax - (g.Taxable + g.Tax) * g.TaxRatePercent / (100m + g.TaxRatePercent), -0.05m, 0.05m));
                Assert.All(note.Lines, l => Assert.True(l.Amount >= 0m && l.Amount <= l.Of.Left));

                lines = After(lines, note);
                gstLeft = Left(gstLeft, note);
                Assert.All(gstLeft, g => Assert.True(g is { Cgst: >= 0m, Igst: >= 0m }));
                left -= off;
            }

            Assert.Equal(total, notes.Sum(n => n.Total));
            Assert.Equal(roundedOff, notes.Sum(n => n.RoundedOff));
            Assert.All(lines, l => Assert.Equal(0m, l.Left));
            // A paisa can't hold any tax. So after refunds that small, a paisa or two of the GST may stay.
            var hasTiny = notes.Any(n => n.Gst.Any(g => g.Taxable + g.Tax < 0.05m));
            Assert.All(gst, g => Assert.InRange(g.Tax - Sum(g, n => n.Tax), 0m, hasTiny ? 0.04m : 0m));

            decimal Sum(GstPart of, Func<GstPart, decimal> what) => notes.SelectMany(n => n.Gst).Where(g => g.TaxRatePercent == of.TaxRatePercent).Sum(what);
        }
    }

    private static IReadOnlyList<BilledLine> After(IReadOnlyList<BilledLine> lines, WorkedOutCredit note) => [.. lines.Select(l => l with
    {
        Left = l.Left - note.Lines.Where(c => c.Of.Id == l.Id).Sum(c => c.Amount),
        QuantityLeft = l.QuantityLeft - note.Lines.Where(c => c.Of.Id == l.Id && c.Kind != CreditMath.PriceLowered).Sum(c => c.Quantity),
    })];

    private static IReadOnlyList<GstPart> Left(IReadOnlyList<GstPart> gst, WorkedOutCredit note) => [.. gst.Select(g =>
        note.Gst.FirstOrDefault(n => n.TaxRatePercent == g.TaxRatePercent) is { } off
            ? new GstPart(g.TaxRatePercent, g.Taxable - off.Taxable, g.Cgst - off.Cgst, g.Sgst - off.Sgst, g.Igst - off.Igst)
            : g)];
}
