using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Orders;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>What a coupon says it takes off is what comes off, to the paisa, whatever is in the basket.</summary>
public sealed class CouponSharingTests
{
    [Fact]
    public void EveryRupeeOfACouponComesOffTheItems()
    {
        var random = new Random(75);
        for (var basket = 0; basket < 5000; basket++)
        {
            var items = Enumerable.Range(0, random.Next(1, 9)).Select(_ => Item(
                random.Next(1, 40), random.Next(0, basket % 10 == 0 ? 900_000_00 : 2_000_00) / 100m, random.Next(0, 3) * 6m, random.Next(2) == 0)).ToList();
            var gross = items.Sum(i => i.Amounts.Gross);
            int? percent = random.Next(2) == 0 ? random.Next(1, 101) : null;
            var discount = StorefrontCouponPricing.Worth(percent, random.Next(1, 500), random.Next(3) == 0 ? random.Next(10, 200) : null, gross);

            var shared = OrderPlacement.TakeOff(items, discount, percent);
            Assert.Equal(discount, shared.Sum(i => i.Amounts.Discount));
            Assert.Equal(discount, OrderAmounts.Header(shared.Select(i => i.Amounts)).Discount);
            Assert.All(shared, i => Assert.InRange(i.Amounts.Discount, 0m, i.Amounts.Gross));
            Assert.All(shared, i => Assert.True(i.Amounts.Total >= 0m));
        }
    }

    [Fact]
    public void APlainPercentStaysAsItIsWhenItComesToTheSame()
    {
        var shared = OrderPlacement.TakeOff([Item(2, 100m, 5m, false), Item(1, 60m, 0m, true)], 26m, 10);
        Assert.Equal([10m, 10m], shared.Select(i => i.Amounts.DiscountPercent));
    }

    [Fact]
    public void SeventyFiveRupeesOffIsSeventyFiveRupees()
    {
        var item = Assert.Single(OrderPlacement.TakeOff([Item(3, 777.77m, 12m, false)], 75m, null));
        Assert.Equal((3.21431786m, 75m), (item.Amounts.DiscountPercent, item.Amounts.Discount));
        // Taken off in full, it can't go below nothing.
        Assert.Equal(0m, Assert.Single(OrderPlacement.TakeOff([Item(1, 33.33m, 18m, false)], 33.33m, null)).Amounts.Total);
        Assert.Equal(0m, Assert.Single(OrderPlacement.TakeOff([Item(1, 0m, 18m, false)], 0m, null)).Amounts.Discount);
    }

    [Fact]
    public void AChosenProductsCouponLeavesTheOthersAsTheyAre()
    {
        var random = new Random(76);
        for (var basket = 0; basket < 5000; basket++)
        {
            var items = Enumerable.Range(0, random.Next(1, 9)).Select(_ => Item(
                random.Next(1, 40), random.Next(1, 2_000_00) / 100m, random.Next(0, 3) * 6m, random.Next(2) == 0)).ToList();
            var chosen = items.Where(_ => random.Next(2) == 0).Select(i => i.ProductId!.Value).ToArray();
            var reach = new CouponReach(random.Next(2) == 0 ? "only" : "except", chosen);
            int? percent = random.Next(2) == 0 ? random.Next(1, 101) : null;
            var discount = StorefrontCouponPricing.Worth(percent, random.Next(1, 500), null, items.Where(reach.Covers).Sum(i => i.Amounts.Gross));

            var shared = OrderPlacement.TakeOff(items, discount, percent, reach);
            Assert.Equal(items.Select(i => i.ProductId), shared.Select(i => i.ProductId));
            Assert.Equal(discount, shared.Where(reach.Covers).Sum(i => i.Amounts.Discount));
            Assert.Equal(items.Where(i => !reach.Covers(i)), shared.Where(i => !reach.Covers(i)));
        }
    }

    [Theory]
    [InlineData("all", true, true, true)]
    [InlineData("only", true, false, false)]
    [InlineData("except", false, true, true)]
    public void ACouponCoversWhatItSays(string appliesTo, bool chosen, bool other, bool plan)
    {
        var honey = Item(1, 100m, 0m, false);
        var reach = new CouponReach(appliesTo, [honey.ProductId!.Value]);
        Assert.Equal((chosen, other, plan), (reach.Covers(honey), reach.Covers(Item(1, 100m, 0m, false)), reach.Covers(honey with { ProductId = null })));
        // With its products deleted, "only" covers nothing at all.
        Assert.Equal(appliesTo != "only", new CouponReach(appliesTo, []).Covers(honey));
    }

    private static OrderItem Item(int quantity, decimal price, decimal tax, bool included) =>
        new(Guid.NewGuid(), "product", "Honey", "HONEY", quantity, OrderAmounts.Line(quantity, price, tax, 0m, included), null);
}
