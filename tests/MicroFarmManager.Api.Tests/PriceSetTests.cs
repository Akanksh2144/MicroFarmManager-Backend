using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Orders;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>Any 3 for ₹500: what comes off each item, what's still missing, and what every kind of discount is called.</summary>
public sealed class PriceSetTests
{
    /// <summary>
    /// The panel works out the same sums while staff change an order, and repeats these cases in
    /// <c>change-items-words.test.ts</c>. Change both together.
    /// </summary>
    /// <param name="set">How many, their price together, which ones count, and how many sets one order can have.</param>
    /// <param name="basket">How many of what, at which price.</param>
    /// <param name="off">What comes off each of them.</param>
    [Theory]
    // The costliest 3 of 250, 200, 180 and 150 cost 630, so 130 comes off and they pay 650.
    [InlineData("3 500 costliest", "all", "1 pickle 250, 1 pickle 200, 1 pickle 180, 1 pickle 150", "51.59, 41.27, 37.14, 0")]
    // The cheapest 3 cost 530, so 30 comes off and they pay 750.
    [InlineData("3 500 cheapest", "all", "1 pickle 250, 1 pickle 200, 1 pickle 180, 1 pickle 150", "0, 11.32, 10.19, 8.49")]
    [InlineData("3 500 costliest", "all", "2 pickle 200", "0")]
    [InlineData("3 500 costliest", "all", "3 pickle 200", "100")]
    // A set never costs more than it would without.
    [InlineData("3 500 costliest", "all", "3 pickle 150", "0")]
    [InlineData("3 500 cheapest", "all", "3 pickle 150", "0")]
    [InlineData("3 450 costliest", "all", "3 pickle 150", "0")]
    // 7 at 200 are two sets and one more.
    [InlineData("3 500 costliest", "all", "7 pickle 200", "200")]
    [InlineData("3 500 costliest 1", "all", "7 pickle 200", "100")]
    [InlineData("3 500 costliest 2", "all", "9 pickle 200", "200")]
    // Different products and sizes make one together, and only the chosen ones count.
    [InlineData("3 500 costliest", "all", "1 pickle 200, 1 ghee 700, 1 honey 300", "116.67, 408.33, 175")]
    [InlineData("3 500 costliest", "only pickle", "2 pickle 200, 1 ghee 700", "0, 0")]
    [InlineData("3 500 costliest", "except ghee", "2 pickle 200, 1 ghee 700, 1 honey 300", "114.29, 0, 85.71")]
    // Something small never takes a set away, whichever ones count. It's only passed by.
    [InlineData("3 500 cheapest", "all", "2 pickle 300, 1 honey 100", "171.43, 28.57")]
    [InlineData("3 500 cheapest", "all", "2 pickle 300, 3 honey 100", "171.43, 28.57")]
    [InlineData("3 500 cheapest 1", "all", "4 pickle 300, 3 honey 100", "171.43, 28.57")]
    [InlineData("3 500 cheapest", "all", "4 pickle 300, 3 honey 100", "342.86, 57.14")]
    // A prepaid plan and something free never count.
    [InlineData("3 500 costliest", "all", "2 pickle 300, 1 plan 800", "0, 0")]
    [InlineData("3 500 costliest", "all", "2 pickle 300, 1 honey 0", "0, 0")]
    // What it was for was deleted. It never widens.
    [InlineData("3 500 costliest", "only", "3 pickle 300", "0")]
    public void ASetCostsWhatItSays(string set, string on, string basket, string off)
    {
        var (rule, items) = (Rule(set, on), Basket(basket));
        var expected = off.Split(", ").Select(decimal.Parse).ToList();
        Assert.Equal(expected, rule.Set!.Off(items, rule.Reach));
        Assert.Equal(expected.Sum(), rule.Worth(items));
        Assert.Equal(expected, rule.TakeOff(items).Select(i => i.Amounts.Discount));
    }

    [Theory]
    [InlineData("3 500 costliest", "all", "2 pickle 200", 1)]
    [InlineData("3 500 cheapest", "only pickle", "1 pickle 200, 5 ghee 700", 2)]
    // One more like these would save nothing.
    [InlineData("3 500 costliest", "all", "2 pickle 150", null)]
    // There are enough, and they already cost less.
    [InlineData("3 500 costliest", "all", "3 pickle 150", null)]
    [InlineData("3 500 costliest", "only pickle", "2 ghee 700", null)]
    [InlineData("3 500 costliest", "all", "1 plan 800", null)]
    public void ItSaysHowManyMore(string set, string on, string basket, int? more)
    {
        var rule = Rule(set, on);
        Assert.Equal(more is null ? null : (more.Value, 0), rule.Set!.Missing(Basket(basket), rule.Reach));
    }

    [Fact]
    public void EveryDiscountSaysWhatItIs()
    {
        var everything = new CouponReach("all", []);
        CouponRule Plain(int? percent, decimal? amount, decimal? most = null) => new(percent, amount, most, everything, null);
        Assert.Equal("10% off", Plain(10, null).Title("INR"));
        Assert.Equal("10% off, up to ₹1,500", Plain(10, null, 1500m).Title("INR"));
        Assert.Equal("₹99.50 off", Plain(null, 99.5m).Title("INR"));
        Assert.Equal("₹1,00,000 off", Plain(null, 100_000m).Title("INR"));
        Assert.Equal("$100,000 off", Plain(null, 100_000m).Title("USD"));
        Assert.Equal("Any 3 for ₹500", Rule("3 500 costliest", "all").Title("INR"));
        // An order keeps it, in 80 letters.
        Assert.InRange(Plain(100, null, 9_999_999_999.99m).Title("INR").Length, 1, 80);
        Assert.InRange(new CouponRule(null, null, null, everything, new PriceSet(999, 9_999_999_999.99m, true, null)).Title("INR").Length, 1, 80);
    }

    [Fact]
    public void EveryRupeeComesOffAndASetNeverCostsMore()
    {
        var random = new Random(78);
        string[] names = ["pickle", "ghee", "honey"];
        for (var n = 0; n < 5000; n++)
        {
            var items = Enumerable.Range(0, random.Next(1, 7)).Select(_ => Item(
                names[random.Next(3)], random.Next(1, 9), random.Next(1, 600_00) / 100m, random.Next(0, 3) * 6m, random.Next(2) == 0)).ToList();
            var (count, price) = (random.Next(2, 6), random.Next(1, 1500_00) / 100m);
            var limit = random.Next(3) == 0 ? random.Next(1, 4) : (int?)null;
            CouponRule With(bool costliest) => new(
                null, null, null, new CouponReach("except", [Ids["ghee"]]), new PriceSet(count, price, costliest, limit));

            foreach (var rule in new[] { With(true), With(false) })
            {
                var off = rule.Set!.Off(items, rule.Reach);
                var after = rule.TakeOff(items);
                Assert.Equal(off, after.Select(i => i.Amounts.Discount));
                Assert.Equal(rule.Worth(items), OrderAmounts.Header(after.Select(i => i.Amounts)).Discount);
                Assert.All(after, i => Assert.InRange(i.Amounts.Discount, 0m, i.Amounts.Gross));
                Assert.All(items.Zip(off).Where(x => x.First.ProductId == Ids["ghee"]), x => Assert.Equal(0m, x.Second));

                // The costliest never save less than the cheapest, and it's the most that so many sets could save.
                Assert.True(With(true).Worth(items) >= rule.Worth(items));
                Assert.Equal(Most(items, count, price, limit), With(true).Worth(items));

                if (rule.Worth(items) == 0m && rule.Set.Missing(items, rule.Reach) is { } more)
                {
                    var dearest = items.Where(rule.WorksOn).Max(i => i.Amounts.UnitPrice);
                    Assert.True(rule.Worth([.. items, Item("honey", more.BuyMore, dearest, 0m, false)]) > 0m);
                }

                // Adding something never takes the whole discount away.
                if (rule.Worth(items) > 0m)
                {
                    Assert.True(rule.Worth([.. items, Item("honey", random.Next(1, 4), random.Next(1, 600_00) / 100m, 0m, false)]) > 0m);
                }
            }
        }
    }

    /// <summary>The most anyone could save: the costliest ones, in as many sets as help.</summary>
    private static decimal Most(List<OrderItem> items, int count, decimal price, int? limit)
    {
        var prices = items.Where(i => i.ProductId != Ids["ghee"]).SelectMany(i => Enumerable.Repeat(i.Amounts.UnitPrice, i.Quantity)).OrderDescending().ToList();
        return Enumerable.Range(0, Math.Min(prices.Count / count, limit ?? int.MaxValue) + 1).Max(sets => prices.Take(sets * count).Sum() - (sets * price));
    }

    [Fact]
    public void ABigBasketIsQuick()
    {
        // 40 lines of 999, the most a basket can hold, on as many offers as a brand can have.
        var items = Enumerable.Range(1, 40).Select(n => Item("pickle", 999, n * 10m, 0m, false)).ToList();
        var rule = Rule("999 200000 cheapest", "all");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        for (var n = 0; n < StorefrontCouponPricing.MaxLive; n++)
        {
            Assert.True(rule.Worth(items) > 0m);
        }

        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"{timer.Elapsed}");
    }

    // Names stand for products, so the cases read like a basket ------------------------------------

    private static readonly Dictionary<string, Guid> Ids = new()
    {
        ["pickle"] = Guid.NewGuid(), ["ghee"] = Guid.NewGuid(), ["honey"] = Guid.NewGuid(),
    };

    private static CouponRule Rule(string set, string on)
    {
        var parts = set.Split(' ');
        var reach = on.Split(' ');
        return new CouponRule(null, null, null, new CouponReach(reach[0], [.. reach.Skip(1).Select(p => Ids[p])]), new PriceSet(
            int.Parse(parts[0]), decimal.Parse(parts[1]), parts[2] == "costliest", parts.Length > 3 ? int.Parse(parts[3]) : null));
    }

    private static List<OrderItem> Basket(string basket) => [.. basket.Split(", ").Select(line =>
    {
        var parts = line.Split(' ');
        return Item(parts[1], int.Parse(parts[0]), decimal.Parse(parts[2]), 0m, false);
    })];

    private static OrderItem Item(string name, int quantity, decimal price, decimal tax, bool included) => new(
        name == "plan" ? null : Ids[name], "product", name, name, quantity, OrderAmounts.Line(quantity, price, tax, 0m, included), null);
}
