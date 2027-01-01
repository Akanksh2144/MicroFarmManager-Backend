using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Orders;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>Buy X, get Y: what comes off each item, and what's still missing.</summary>
public sealed class BuyGetTests
{
    /// <summary>
    /// The panel works out the same sums while staff change an order, and repeats these cases in
    /// <c>change-items-words.test.ts</c>. Change both together.
    /// </summary>
    /// <param name="offer">Buy, get, percent off, what it gives when that's something else, and times per order.</param>
    /// <param name="basket">How many of what, at which price.</param>
    /// <param name="off">What comes off each of them.</param>
    [Theory]
    // Buy 2 pickles, get 1 free.
    [InlineData("2 1 100", "only pickle", "3 pickle 300", "300")]
    [InlineData("2 1 100", "only pickle", "2 pickle 300", "0")]
    [InlineData("2 1 100", "only pickle", "5 pickle 300", "300")]
    [InlineData("2 1 100", "only pickle", "6 pickle 300", "600")]
    [InlineData("2 1 100 once", "only pickle", "6 pickle 300", "300")]
    [InlineData("2 1 100", "only pickle", "3 ghee 700", "0")]
    [InlineData("2 1 100", "only pickle", "3 pickle 300, 1 ghee 700", "300, 0")]
    [InlineData("2 1 100", "only pickle", "2 pickle 300, 1 pickle 200", "0, 200")]
    [InlineData("2 1 100", "only pickle", "3 pickle 300, 3 pickle 200", "0, 400")]
    // Buy 2 pickles, get 1 ghee free. The ghee never counts as bought.
    [InlineData("2 1 100 ghee", "only pickle", "2 pickle 300, 1 ghee 700", "0, 700")]
    [InlineData("2 1 100 ghee", "only pickle", "2 pickle 300", "0")]
    [InlineData("2 1 100 ghee", "only pickle", "1 pickle 300, 1 ghee 700", "0, 0")]
    [InlineData("2 1 100 ghee", "only pickle", "4 pickle 300, 3 ghee 700", "0, 1400")]
    [InlineData("2 1 100 ghee once", "only pickle", "4 pickle 300, 3 ghee 700", "0, 700")]
    [InlineData("2 1 100 ghee", "all", "3 ghee 700", "0")]
    [InlineData("2 1 100 ghee", "all", "1 pickle 300, 1 honey 250, 1 ghee 700", "0, 0, 700")]
    [InlineData("2 1 100 ghee", "except honey", "1 pickle 300, 1 honey 250, 1 ghee 700", "0, 0, 0")]
    // Buy 1, get the next at 50% off.
    [InlineData("1 1 50", "only pickle", "2 pickle 300", "150")]
    [InlineData("1 1 50", "all", "1 pickle 300, 1 ghee 700", "150, 0")]
    [InlineData("1 1 33", "all", "2 honey 99.99", "33")]
    // Buy 2, get 2: a set that isn't full gives what goes past the ones to buy.
    [InlineData("2 2 100", "all", "3 pickle 300", "300")]
    [InlineData("2 2 100", "all", "7 pickle 300", "900")]
    // Something that costs nothing, and a prepaid plan, are never bought or given.
    [InlineData("2 1 100", "all", "2 pickle 300, 1 honey 0", "0, 0")]
    [InlineData("2 1 100", "all", "2 pickle 300, 1 plan 800", "0, 0")]
    // What it gives was deleted, or what they buy was. It never widens.
    [InlineData("2 1 100 nothing", "all", "3 pickle 300, 1 ghee 700", "0, 0")]
    [InlineData("2 1 100", "only", "3 pickle 300", "0")]
    [InlineData("2 1 100 ghee", "only", "3 pickle 300, 1 ghee 700", "0, 0")]
    public void ItTakesTheCheapestOff(string offer, string buys, string basket, string off)
    {
        var (rule, items) = (Rule(offer, buys), Basket(basket));
        var expected = off.Split(", ").Select(decimal.Parse).ToList();
        Assert.Equal(expected, rule.BuyGet!.Off(items, rule.Reach));
        Assert.Equal(expected.Sum(), rule.Worth(items));
        Assert.Equal(expected, rule.TakeOff(items).Select(i => i.Amounts.Discount));
    }

    [Theory]
    [InlineData("2 1 100", "only pickle", "2 pickle 300", 0, 1)]
    [InlineData("2 1 100", "only pickle", "1 pickle 300", 1, 1)]
    [InlineData("3 2 100", "only pickle", "3 pickle 300", 0, 2)]
    [InlineData("2 1 100 ghee", "only pickle", "2 pickle 300", 0, 1)]
    [InlineData("2 1 100 ghee", "only pickle", "1 pickle 300, 1 ghee 700", 1, 0)]
    [InlineData("2 1 100 ghee", "only pickle", "1 ghee 700", 2, 0)]
    // Nothing in the basket has to do with it.
    [InlineData("2 1 100", "only pickle", "2 ghee 700", null, null)]
    [InlineData("2 1 100", "all", "1 plan 800", null, null)]
    [InlineData("2 1 100 nothing", "all", "2 pickle 300", null, null)]
    public void ItSaysWhatToAdd(string offer, string buys, string basket, int? buyMore, int? getMore)
    {
        var rule = Rule(offer, buys);
        var items = Basket(basket);
        Assert.Equal(buyMore is null ? null : (buyMore.Value, getMore!.Value), rule.BuyGet!.Missing(items, rule.Reach));
        Assert.Equal(buyMore is not null, items.Any(rule.WorksOn));
    }

    [Theory]
    [InlineData("2 1 100", "Buy 2, get 1 free")]
    [InlineData("1 1 50 ghee once", "Buy 1, get 1 at 50% off")]
    public void ItSaysWhatItIs(string offer, string title) => Assert.Equal(title, Rule(offer, "all").BuyGet!.Title);

    [Fact]
    public void EveryRupeeComesOffAndAddingWhatsMissingAlwaysReachesIt()
    {
        var random = new Random(77);
        string[] names = ["pickle", "ghee", "honey"];
        for (var n = 0; n < 5000; n++)
        {
            var items = Enumerable.Range(0, random.Next(1, 7)).Select(_ => Item(
                names[random.Next(3)], random.Next(1, 12), random.Next(1, 2_000_00) / 100m, random.Next(0, 3) * 6m, random.Next(2) == 0)).ToList();
            var gives = random.Next(2) == 0 ? "" : " ghee";
            var rule = Rule($"{random.Next(1, 5)} {random.Next(1, 4)} {random.Next(1, 101)}{gives}{(random.Next(3) == 0 ? " once" : "")}", "only pickle");

            var off = rule.BuyGet!.Off(items, rule.Reach);
            var after = rule.TakeOff(items);
            Assert.Equal(off, after.Select(i => i.Amounts.Discount));
            Assert.Equal(rule.Worth(items), OrderAmounts.Header(after.Select(i => i.Amounts)).Discount);
            Assert.All(after, i => Assert.InRange(i.Amounts.Discount, 0m, i.Amounts.Gross));
            Assert.All(items.Zip(off).Where(x => Name(x.First) != (gives == "" ? "pickle" : "ghee")), x => Assert.Equal(0m, x.Second));

            if (rule.Worth(items) == 0m && rule.BuyGet.Missing(items, rule.Reach) is { } more)
            {
                var added = items
                    .Append(Item("pickle", more.BuyMore + (gives == "" ? more.GetMore : 0), 500m, 0m, false))
                    .Append(Item("ghee", gives == "" ? 0 : more.GetMore, 500m, 0m, false))
                    .Where(i => i.Quantity > 0).ToList();
                Assert.True(rule.Worth(added) > 0m);
            }
        }
    }

    // Names stand for products, so the cases read like a basket ------------------------------------

    private static readonly Dictionary<string, Guid> Ids = new()
    {
        ["pickle"] = Guid.NewGuid(), ["ghee"] = Guid.NewGuid(), ["honey"] = Guid.NewGuid(),
    };

    private static string Name(OrderItem item) => Ids.Single(i => i.Value == item.ProductId).Key;

    private static CouponRule Rule(string offer, string buys)
    {
        var parts = offer.Split(' ');
        var gives = parts.Skip(3).FirstOrDefault(p => p != "once");
        var reach = buys.Split(' ');
        return new CouponRule(null, null, null, new CouponReach(reach[0], [.. reach.Skip(1).Select(p => Ids[p])]), new BuyGet(
            int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]),
            gives switch { null => null, "nothing" => [], _ => [Ids[gives]] },
            parts.Contains("once") ? 1 : null));
    }

    private static List<OrderItem> Basket(string basket) => [.. basket.Split(", ").Select(line =>
    {
        var parts = line.Split(' ');
        return Item(parts[1], int.Parse(parts[0]), decimal.Parse(parts[2]), 0m, false);
    })];

    private static OrderItem Item(string name, int quantity, decimal price, decimal tax, bool included) => new(
        name == "plan" ? null : Ids[name], "product", name, name, quantity, OrderAmounts.Line(quantity, price, tax, 0m, included), null);
}
