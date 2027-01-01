using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Infrastructure.Persistence;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>An online order's bill. It has to come to what the customer pays, to the paisa, whatever happened to the order.</summary>
public sealed class BillMathTests
{
    private static BillableLine Line(
        decimal price, decimal rate, int quantity = 1, bool inside = true, decimal off = 0m, int refunded = 0, decimal? now = null, bool needsRate = false) => new(
        Guid.NewGuid(), Guid.NewGuid(), SalesOrderLineKinds.Product, "Honey", "0409", quantity, refunded, price, rate, off, inside, now ?? rate, needsRate);

    private static BillableLine Delivery(decimal fee, decimal rate) => new(
        Guid.NewGuid(), null, SalesOrderLineKinds.DeliveryFee, "Delivery fee", null, 1, 0, fee, rate, 0m, rate > 0m, 0m, false);

    private static WorkedOutBill Bill(string gstType, decimal worth, bool toOtherState, params BillableLine[] lines) =>
        BillMath.Work(gstType, BillMath.Rate(gstType, lines, today: false), worth, toOtherState);

    private static decimal Sum(WorkedOutBill bill) => bill.Items.Sum(i => i.Amounts.Total);

    [Fact]
    public void AnOrderSentInTheSameStateHasHalfAndHalf()
    {
        var bill = Bill(GstTypes.Registered, 610m, toOtherState: false, Line(450m, 5m), Line(120m, 5m), Delivery(40m, 5m));

        Assert.Equal(BillTypes.TaxInvoice, bill.BillType);
        Assert.Equal([new GstPart(5m, 580.96m, 14.52m, 14.52m)], bill.Gst);
        Assert.Equal((580.96m, 0m, 29.04m, 610m), (bill.Subtotal, bill.Discount, bill.Tax, bill.Total));
        Assert.Equal([new GstPart(5m, 580.95m, 0m, 0m, 29.05m)], Bill(
            GstTypes.Registered, 610m, toOtherState: true, Line(450m, 5m), Line(120m, 5m), Delivery(40m, 5m)).Gst);
    }

    [Fact]
    public void ABrandWithoutGstShowsNone()
    {
        foreach (var (type, name) in new[] { (GstTypes.Composition, BillTypes.BillOfSupply), (GstTypes.Unregistered, BillTypes.Receipt) })
        {
            // It was registered when this was ordered, and isn't now.
            var bill = Bill(type, 490m, toOtherState: false, Line(450m, 5m), Delivery(40m, 5m));
            Assert.Equal((name, 0m, 490m, 490m), (bill.BillType, bill.Tax, bill.Total, Sum(bill)));
            Assert.Empty(bill.Gst);
            Assert.All(bill.Items, i => Assert.Equal(0m, i.Amounts.TaxRatePercent));
        }
    }

    [Fact]
    public void ARateThatWasSetLaterIsInsideWhatTheyPay()
    {
        var before = new[] { Line(450m, 0m, now: 5m), Line(100m, 12m, now: 18m), Delivery(55m, 0m) };
        var first = BillMath.Rate(GstTypes.Registered, before, today: false);
        Assert.True(first.Changed);
        // The second was sold with 12%, and that's what it stays until someone asks for a new bill.
        Assert.Equal([5m, 12m], first.Goods.Select(g => g.TaxRatePercent));
        Assert.Equal([(45m, 5m), (10m, 12m)], first.Delivery.Select(d => (d.Total, d.TaxRatePercent)));
        Assert.Equal(605m, first.Header.Total);

        var again = BillMath.Rate(GstTypes.Registered, before, today: true);
        Assert.Equal([5m, 18m], again.Goods.Select(g => g.TaxRatePercent));
        Assert.Equal(605m, again.Header.Total);

        // GST that was added on top can't change afterwards.
        Assert.Equal(12m, BillMath.Rate(GstTypes.Registered, [Line(100m, 12m, inside: false, now: 18m)], today: true).Goods[0].TaxRatePercent);
        Assert.False(BillMath.Rate(GstTypes.Registered, [Line(450m, 5m), Delivery(40m, 5m)], today: true).Changed);
        Assert.False(BillMath.Rate(GstTypes.Registered, [Line(0m, 0m)], today: false).Changed);
    }

    [Fact]
    public void DeliveryFollowsWhatIsStillOnTheOrder()
    {
        // The jar at 18% came off before it was sent, and its part of the delivery charge was still there.
        var order = BillMath.Rate(GstTypes.Registered, [Line(300m, 5m), Delivery(30m, 5m), Delivery(10m, 18m)], today: false);
        Assert.True(order.Changed);
        Assert.Equal([(40m, 5m)], order.Delivery.Select(d => (d.Total, d.TaxRatePercent)));
    }

    [Fact]
    public void MoneyOffIsSharedByEverything()
    {
        var bill = Bill(GstTypes.Registered, 560m, toOtherState: false, Line(450m, 5m), Line(120m, 0m), Delivery(40m, 0m));
        Assert.Equal((560m, 560m, 50m), (bill.Total, Sum(bill), bill.Discount));
        Assert.Equal(BillTypes.Both, bill.BillType);
        Assert.Equal(560m, bill.Gst.Sum(g => g.Taxable + g.Tax));
    }

    [Fact]
    public void WhatTheBrandKeptIsOnTheBillWithItsGst()
    {
        // Items for 200 came off, and the brand kept 20 of it.
        var bill = Bill(GstTypes.Registered, 320m, toOtherState: false, Line(300m, 5m));
        var kept = bill.Items[^1];
        Assert.Equal((BillMath.Kept, 20m, 5m), (kept.Item.Kind, kept.Amounts.Total, kept.Amounts.TaxRatePercent));
        Assert.Equal((320m, 320m), (bill.Total, bill.Gst.Sum(g => g.Taxable + g.Tax)));
    }

    [Fact]
    public void RefundedItemsAndNotesAreNotSold()
    {
        var note = new BillableLine(Guid.NewGuid(), null, SalesOrderLineKinds.Product, "Leave at the gate", null, 1, 0, 0m, 0m, 0m, true, 5m, true);
        var bill = Bill(GstTypes.Registered, 200m, toOtherState: false, Line(100m, 5m, quantity: 3, refunded: 1), Line(50m, 12m, refunded: 1), note);
        var only = Assert.Single(bill.Items);
        Assert.Equal((2, 200m), (only.Item.Quantity, only.Amounts.Total));

        // Every item went back, and only the delivery charge is left.
        var rest = Bill(GstTypes.Registered, 40m, toOtherState: false, Line(100m, 5m, refunded: 1), Delivery(40m, 5m));
        Assert.Equal((SalesOrderLineKinds.DeliveryFee, 5m, 40m), (rest.Items.Single().Item.Kind, rest.Gst.Single().TaxRatePercent, rest.Total));
        Assert.Equal(25m, Sum(Bill(GstTypes.Registered, 25m, toOtherState: false, Line(100m, 5m, refunded: 1))));
    }

    /// <summary>Made-up orders, always the same ones, with refunds, money off and money kept.</summary>
    [Fact]
    public void EveryBillAddsUpWhateverHappened()
    {
        var dice = new Random(20270119);
        decimal[] rates = [0m, 0.25m, 3m, 5m, 12m, 18m, 28m, 40m];
        for (var i = 0; i < 20_000; i++)
        {
            var goods = Enumerable.Range(0, dice.Next(1, 7)).Select(_ =>
            {
                var quantity = dice.Next(1, 9);
                var rate = rates[dice.Next(rates.Length)];
                return Line(
                    dice.Next(0, 200_000) / 100m, rate, quantity, dice.Next(3) > 0, dice.Next(4) == 0 ? dice.Next(0, 10_001) / 100m : 0m,
                    dice.Next(4) == 0 ? dice.Next(0, quantity + 1) : 0, dice.Next(3) == 0 ? rates[dice.Next(rates.Length)] : rate);
            }).ToList();
            var fee = dice.Next(4) == 0 ? 0m : dice.Next(1, 30_000) / 100m;
            BillableLine[] lines = fee > 0m ? [.. goods, Delivery(fee, 0m)] : [.. goods];
            var before = OrderAmounts.Header(lines.Select(l => l.Of(l.Quantity))).Total;
            var sold = lines.Sum(l => l.Left > 0 ? l.Of(l.Left).Total : 0m);
            var worth = dice.Next(3) switch
            {
                0 => sold,
                1 => OrderAmounts.Money(sold * dice.Next(0, 101) / 100m),
                _ => sold + dice.Next(0, 50_000) / 100m,
            };

            foreach (var type in GstTypes.All)
            {
                var onTop = goods.Any(g => g is { PriceIncludesTax: false, TaxRatePercent: > 0m });
                if (type != GstTypes.Registered && onTop)
                {
                    continue;
                }

                var rated = BillMath.Rate(type, lines, today: dice.Next(2) == 0);
                Assert.Equal(before, rated.Header.Total);
                // Once the order has its rates, they don't change again.
                BillableLine[] after = [.. rated.Goods, .. rated.Delivery.Select(d => Delivery(d.Total, d.TaxRatePercent))];
                Assert.False(BillMath.Rate(type, after, today: false).Changed);

                var bill = BillMath.Work(type, rated, worth, toOtherState: dice.Next(2) == 0);
                Assert.Equal((worth, worth), (bill.Total, Sum(bill)));
                Assert.Equal(bill.Total, bill.Subtotal - bill.Discount + bill.Tax);
                Assert.True(bill is { Subtotal: >= 0m, Discount: >= 0m, Tax: >= 0m });
                Assert.All(bill.Items, item => Assert.InRange(item.Amounts.DiscountPercent, 0m, 100m));
                if (type == GstTypes.Registered)
                {
                    Assert.Equal(worth, bill.Gst.Sum(g => g.Taxable + g.Tax));
                    Assert.All(bill.Gst, g => Assert.True(g.Cgst == g.Sgst && g is { Taxable: >= 0m, Cgst: >= 0m, Igst: >= 0m }));
                }
            }
        }
    }
}
