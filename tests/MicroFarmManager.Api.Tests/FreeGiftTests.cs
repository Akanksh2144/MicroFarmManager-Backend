using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Orders;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>A free gift: only the gift comes off, and the bigger of two discounts is judged by the first gift on the list.</summary>
public sealed class FreeGiftTests
{
    private static readonly CouponRule Rule = new(null, null, null, new CouponReach("all", []), new FreeGift([]));

    private static OrderItem Item(decimal price, int quantity = 1, bool isGift = false, decimal tax = 0m, bool taxInside = false) => new(
        Guid.NewGuid(), "product", "Item", "sku", quantity, OrderAmounts.Line(quantity, price, tax, 0m, taxInside), null, IsGift: isGift);

    [Fact]
    public void OnlyTheGiftComesOff()
    {
        OrderItem[] items = [Item(1050m), Item(150m, 2), Item(150m, isGift: true)];
        Assert.Equal(150m, Rule.Worth(items));
        Assert.Equal([0m, 0m, 100m], Rule.TakeOff(items).Select(i => i.Amounts.DiscountPercent));
        Assert.Equal([1050m, 300m, 0m], Rule.TakeOff(items).Select(i => i.Amounts.Total));
        Assert.Equal(0m, Rule.Worth([Item(1050m)]));
        Assert.Equal("Free gift", Rule.Title("INR"));
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(18, true)]
    public void NoTaxIsLeftOnAGift(decimal tax, bool taxInside)
    {
        var gift = Rule.TakeOff([Item(149.99m, isGift: true, tax: tax, taxInside: taxInside)])[0].Amounts;
        Assert.Equal((0m, 0m), (gift.Tax, gift.Total));
    }

    [Fact]
    public void ACheaperGiftCountsAsTheFirstOne()
    {
        StorefrontCouponPricing.GiftChoice Choice(decimal price) => new(Item(price, isGift: true), null);
        StorefrontCouponPricing.GiftChoice[] choices = [Choice(150m), Choice(80m), Choice(200m)];
        Assert.Equal([150m, 150m, 200m], choices.Select(given => new StorefrontCouponPricing.GiftPick(given, choices).Worth));
    }
}
