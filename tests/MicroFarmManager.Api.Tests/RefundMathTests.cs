using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Orders;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>A refund is worked out to the paisa, however many bits an order is given back in.</summary>
public sealed class RefundMathTests
{
    [Fact]
    public void GivingBackAnOrderBitByBitComesToExactlyWhatItCost()
    {
        var random = new Random(77);
        for (var basket = 0; basket < 3000; basket++)
        {
            var lines = Enumerable.Range(0, random.Next(1, 6)).Select(_ => Line(random)).ToList();
            var header = OrderAmounts.Header(lines.Select(l => l.Of(l.Ordered)));
            var (amount, tax) = (0m, 0m);
            while (lines.Exists(l => l.Left > 0))
            {
                var at = random.Next(lines.Count);
                var line = lines[at];
                if (line.Left == 0)
                {
                    continue;
                }

                var quantity = random.Next(1, line.Left + 1);
                var share = RefundMath.Share(line, quantity);
                Assert.True(share.Amount >= 0m && share.Tax >= 0m && share.Tax <= share.Amount, $"{line} gave {share}");
                Assert.Equal(share.Amount, decimal.Round(share.Amount, 2));
                (amount, tax) = (amount + share.Amount, tax + share.Tax);
                lines[at] = line with { Refunded = line.Refunded + quantity };
            }

            Assert.Equal(header.Total, amount);
            // Tax is only split up for the bill, and each bit is rounded on its own.
            Assert.InRange(tax, header.Tax - 0.05m, header.Tax + 0.05m);
        }
    }

    [Theory]
    // Paid in full, one jar of 200 from an order of 500.
    [InlineData(500, 0, 500, 0, 200, 200, 200, 200)]
    // The same, and the brand keeps 50 of it.
    [InlineData(500, 0, 500, 0, 200, 150, 150, 150)]
    // Nobody has paid: they just owe less.
    [InlineData(500, 0, 0, 0, 200, 200, 0, 200)]
    // Half paid: what they still owe goes first.
    [InlineData(500, 0, 400, 0, 200, 200, 100, 200)]
    [InlineData(500, 0, 100, 0, 200, 200, 0, 200)]
    // Paid 50 too much: that goes back without making the order worth less.
    [InlineData(500, 0, 550, 0, 0, 50, 50, 0)]
    [InlineData(500, 0, 550, 0, 200, 250, 250, 200)]
    // Cancelled with 300 still held.
    [InlineData(500, 500, 500, 200, 0, 300, 300, 0)]
    // Something back for a dented jar, with no item chosen.
    [InlineData(500, 0, 500, 0, 0, 50, 50, 50)]
    // 100 went back before.
    [InlineData(500, 100, 500, 100, 200, 200, 200, 200)]
    public void WhatTheyOweGoesDownFirstAndTheRestGoesBack(
        decimal total, decimal reduced, decimal paid, decimal refunded, decimal items, decimal amount, decimal back, decimal reducedBy) =>
        Assert.Equal(new RefundSplit(back, reducedBy), RefundMath.Split(new OrderMoney(total, reduced, paid, refunded), amount, items));

    [Fact]
    public void NobodyOwesOrHoldsMoreAfterARefundThanTheyShould()
    {
        var random = new Random(78);
        for (var i = 0; i < 20000; i++)
        {
            decimal Up(decimal most) => decimal.Round(most * random.Next(0, 101) / 100m, 2);
            var total = decimal.Round(random.Next(0, 200000) / 100m, 2);
            var paid = random.Next(4) == 0 ? total + Up(200) : Up(total);
            var refunded = Up(paid);
            var order = new OrderMoney(total, Up(total), paid, refunded);
            var items = Up(order.Worth);
            var suggested = RefundMath.Suggested(order, items);
            Assert.True(suggested >= 0m && suggested <= order.Most);
            var amount = random.Next(2) == 0 ? suggested : Up(order.Most);
            var split = RefundMath.Split(order, amount, items);

            Assert.InRange(split.Back, 0m, Math.Max(order.Held, 0m));
            Assert.InRange(split.ReducedBy, 0m, order.Worth);
            var after = order with { Reduced = order.Reduced + split.ReducedBy, Refunded = order.Refunded + split.Back };
            // Nobody is asked for more than before, and money only goes back when nothing is owed any more.
            Assert.True(after.Due <= order.Due, $"{order} refund {amount} of {items} gave {split}");
            Assert.True(split.Back == 0m || after.Due == 0m, $"{order} refund {amount} of {items} gave {split}");
            Assert.True(after.Extra <= order.Extra, $"{order} refund {amount} of {items} gave {split}");
            Assert.True(split.Back + split.ReducedBy > 0m || amount == 0m || order.Due > 0m);
        }
    }

    [Fact]
    public void MoneyGoesBackToAsFewPaymentsAsItCanAndRazorpaysFirst()
    {
        var (link, second, cash) = (new PaidPart(Guid.NewGuid(), 300m, true), new PaidPart(Guid.NewGuid(), 500m, true), new PaidPart(Guid.NewGuid(), 400m, false));
        Assert.Equal([(second, 450m)], RefundMath.Parts(450m, [link, cash, second]));
        Assert.Equal([(second, 500m), (link, 200m)], RefundMath.Parts(700m, [link, cash, second]));
        Assert.Equal([(second, 500m), (link, 300m), (cash, 150m)], RefundMath.Parts(950m, [link, cash, second]));
        Assert.Empty(RefundMath.Parts(0m, [link]));
        // A payment nobody has a record of can only be given back by hand.
        var unknown = Assert.Single(RefundMath.Parts(50m, []));
        Assert.Equal((null, false, 50m), (unknown.Part.Id, unknown.Part.ByRazorpay, unknown.Amount));
    }

    private static RefundLine Line(Random random) => random.Next(4) == 0
        // Weighed: up to 30 kg, at a price for one gram.
        ? new(Guid.NewGuid(), "product", random.Next(1, 30_000), 0, random.Next(0, 100000) / 100_000m, new[] { 0m, 5m, 18m }[random.Next(3)],
            random.Next(3) == 0 ? random.Next(0, 10001) / 100m : 0m, random.Next(2) == 0, "g")
        : new(
        Guid.NewGuid(),
        SalesKind(random),
        random.Next(1, 12),
        0,
        random.Next(0, 100000) / 100m,
        new[] { 0m, 5m, 12m, 18m, 40m }[random.Next(5)],
        random.Next(3) == 0 ? random.Next(0, 10001) / 100m : 0m,
        random.Next(2) == 0);

    private static string SalesKind(Random random) => random.Next(5) == 0 ? "delivery_fee" : "product";
}
