using MicroFarmManager.Api.Endpoints;

namespace MicroFarmManager.Api.Orders;

/// <summary>What a coupon takes off a basket: a percent, an amount, or something that depends on how many are in it.</summary>
/// <param name="Percent">Null for an amount, and for anything in <paramref name="Counted"/>, which has its own numbers.</param>
/// <param name="Reach">The items it takes money off. On a buy X, get Y, the ones that count as bought.</param>
/// <param name="Counted">A buy X, get Y, a set at one price or a free gift. Null for a percent or an amount.</param>
internal sealed record CouponRule(int? Percent, decimal? Amount, decimal? MaxDiscount, CouponReach Reach, CountedOffer? Counted)
{
    public BuyGet? BuyGet => Counted as BuyGet;

    public PriceSet? Set => Counted as PriceSet;

    public FreeGift? Gift => Counted as FreeGift;

    /// <summary>Whether <paramref name="item"/> is one it's about.</summary>
    public bool WorksOn(OrderItem item) => Counted?.IsAbout(item, Reach) ?? Reach.Covers(item);

    /// <summary>What it takes off these items in all.</summary>
    public decimal Worth(IReadOnlyList<OrderItem> items) => Counted is { } offer
        ? offer.Off(items, Reach).Sum()
        : StorefrontCouponPricing.Worth(Percent, Amount, MaxDiscount, items.Where(Reach.Covers).Sum(i => i.Amounts.Gross));

    /// <summary>The items with it taken off. It's the only discount they get.</summary>
    public IReadOnlyList<OrderItem> TakeOff(IReadOnlyList<OrderItem> items) => Counted is { } offer
        ? OrderPlacement.TakeOff(items, offer.Off(items, Reach))
        : OrderPlacement.TakeOff(items, Worth(items), Percent, Reach);

    /// <summary>What it's called when nobody typed a code: "10% off, up to ₹200". The panel says it the same way.</summary>
    public string Title(string currency)
    {
        string Money(decimal amount) => EndpointHelpers.PriceText(amount, currency);
        return Counted?.Title(Money)
            ?? (Percent is { } percent
                ? MaxDiscount is { } most ? $"{percent}% off, up to {Money(most)}" : $"{percent}% off"
                : $"{Money(Amount ?? 0m)} off");
    }
}

/// <summary>An offer that depends on which items are in the basket, and not only on what they cost.</summary>
internal abstract record CountedOffer
{
    /// <summary>What shoppers and the brand read.</summary>
    /// <param name="money">Writes an amount in the brand's currency.</param>
    public abstract string Title(Func<decimal, string> money);

    /// <summary>Whether <paramref name="item"/> has anything to do with it.</summary>
    public abstract bool IsAbout(OrderItem item, CouponReach reach);

    /// <summary>What comes off each item, in their order.</summary>
    public abstract IReadOnlyList<decimal> Off(IReadOnlyList<OrderItem> items, CouponReach reach);

    /// <summary>
    /// How many more to buy, and how many of what they get to add, for a basket that gets nothing yet.
    /// Null when nothing in it has to do with this, or more of it wouldn't help.
    /// </summary>
    public abstract (int BuyMore, int GetMore)? Missing(IReadOnlyList<OrderItem> items, CouponReach reach);

    /// <summary>A prepaid plan isn't a product, and something that costs nothing can't get cheaper.</summary>
    protected static bool IsSold(OrderItem item) => item is { ProductId: not null, Amounts.UnitPrice: > 0m };
}

/// <summary>
/// So many of something at one price: any 3 for ₹500. They can be different products and sizes. It never costs more
/// than it would without, and as many sets are made as the basket holds.
/// </summary>
/// <param name="Count">How many make a set.</param>
/// <param name="Price">What the whole set costs.</param>
/// <param name="TakesCostliest">When prices differ, whether the costliest ones make up the set or the cheapest.</param>
/// <param name="MaxSets">How many sets one order can have. Null means no end.</param>
internal sealed record PriceSet(int Count, decimal Price, bool TakesCostliest, int? MaxSets) : CountedOffer
{
    public override string Title(Func<decimal, string> money) => $"Any {Count} for {money(Price)}";

    public override bool IsAbout(OrderItem item, CouponReach reach) => IsSold(item) && reach.Covers(item);

    public override IReadOnlyList<decimal> Off(IReadOnlyList<OrderItem> items, CouponReach reach)
    {
        var off = new decimal[items.Count];
        foreach (var set in Sets(items, reach))
        {
            // Shared by price, and rounded so that the shares always add up to all of it.
            var (full, soFar, given) = (set.Sum(i => items[i].Amounts.UnitPrice), 0m, 0m);
            foreach (var i in set)
            {
                soFar += items[i].Amounts.UnitPrice;
                var share = OrderAmounts.Money((full - Price) * soFar / full) - given;
                off[i] += share;
                given += share;
            }
        }

        return off;
    }

    public override (int BuyMore, int GetMore)? Missing(IReadOnlyList<OrderItem> items, CouponReach reach)
    {
        var mine = items.Where(i => IsAbout(i, reach)).ToList();
        var more = Count - mine.Sum(i => (long)i.Quantity);
        // Any 3 for ₹500 saves nothing on three that cost ₹150 each, so it isn't worth telling them about.
        return mine.Count > 0 && more > 0 && mine.Sum(i => i.Amounts.Gross) + (more * mine.Max(i => i.Amounts.UnitPrice)) > Price
            ? ((int)more, 0)
            : null;
    }

    /// <summary>Whether there are enough for a set, even if it saves nothing.</summary>
    public bool IsFull(IReadOnlyList<OrderItem> items, CouponReach reach) => items.Where(i => IsAbout(i, reach)).Sum(i => (long)i.Quantity) >= Count;

    /// <summary>
    /// Goes through them by price, and makes a set as soon as the last ones it passed cost more than the set does.
    /// Ones too cheap for that are passed by, so adding something small never takes a set away.
    /// </summary>
    private List<int[]> Sets(IReadOnlyList<OrderItem> items, CouponReach reach)
    {
        var mine = Enumerable.Range(0, items.Count).Where(i => IsAbout(items[i], reach));
        var byPrice = TakesCostliest
            ? mine.OrderByDescending(i => items[i].Amounts.UnitPrice)
            : mine.OrderBy(i => items[i].Amounts.UnitPrice);
        var sets = new List<int[]>();
        var passed = new List<(int Item, decimal SoFar)>();
        foreach (var i in byPrice)
        {
            for (var unit = 0; unit < items[i].Quantity && sets.Count < (MaxSets ?? int.MaxValue); unit++)
            {
                passed.Add((i, (passed.Count > 0 ? passed[^1].SoFar : 0m) + items[i].Amounts.UnitPrice));
                var first = passed.Count - Count;
                if (first >= 0 && passed[^1].SoFar - (first > 0 ? passed[first - 1].SoFar : 0m) > Price)
                {
                    sets.Add([.. passed.Skip(first).Select(p => p.Item)]);
                    passed.RemoveRange(first, Count);
                }
            }
        }

        return sets;
    }
}

/// <summary>
/// Buy some and get some more for less: buy 2 pickles, get 1 free. The shopper adds the free one too.
/// It always comes off the cheapest, and as often as the basket reaches it.
/// </summary>
/// <param name="Percent">What comes off the ones they get. 100 is free.</param>
/// <param name="GetProductIds">
/// Every size they can get, when that isn't one of what they buy. These never count as bought. Null when it's more of the same.
/// </param>
/// <param name="MaxSets">How many times one order can get it. Null means no end.</param>
internal sealed record BuyGet(int Buy, int Get, int Percent, IReadOnlyCollection<Guid>? GetProductIds, int? MaxSets) : CountedOffer
{
    private readonly HashSet<Guid>? given = GetProductIds is null ? null : [.. GetProductIds];

    public override string Title(Func<decimal, string> money) =>
        Percent == 100 ? $"Buy {Buy}, get {Get} free" : $"Buy {Buy}, get {Get} at {Percent}% off";

    /// <summary>Bought for it, or given by it. Once what it gives is deleted, it's about nothing.</summary>
    public override bool IsAbout(OrderItem item, CouponReach reach) =>
        given is not { Count: 0 } && (CountsAsBought(item, reach) || (IsSold(item) && IsGiven(item)));

    public bool CountsAsBought(OrderItem item, CouponReach reach) => IsSold(item) && !IsGiven(item) && reach.Covers(item);

    public override IReadOnlyList<decimal> Off(IReadOnlyList<OrderItem> items, CouponReach reach)
    {
        var (bought, had) = Count(items, reach);
        var left = given is null ? OfTheSame(bought) : Math.Min(Sets(bought / Buy) * Get, had);
        var off = new decimal[items.Count];
        foreach (var i in Enumerable.Range(0, items.Count)
            .Where(i => given is null ? CountsAsBought(items[i], reach) : IsSold(items[i]) && IsGiven(items[i]))
            .OrderBy(i => items[i].Amounts.UnitPrice))
        {
            var cheaper = Math.Min(left, items[i].Quantity);
            off[i] = OrderAmounts.Money(cheaper * items[i].Amounts.UnitPrice * Percent / 100m);
            left -= cheaper;
        }

        return off;
    }

    public override (int BuyMore, int GetMore)? Missing(IReadOnlyList<OrderItem> items, CouponReach reach)
    {
        var (bought, had) = Count(items, reach);
        if (bought + had == 0 || given is { Count: 0 })
        {
            return null;
        }

        var buyMore = (int)Math.Max(0, Buy - bought);
        var getMore = (int)Math.Max(0, Get - (given is null ? Math.Max(0, bought - Buy) : had));
        return buyMore + getMore == 0 ? null : (buyMore, getMore);
    }

    private (long Bought, long Given) Count(IReadOnlyList<OrderItem> items, CouponReach reach) => (
        items.Where(i => CountsAsBought(i, reach)).Sum(i => (long)i.Quantity),
        items.Where(i => IsSold(i) && IsGiven(i)).Sum(i => (long)i.Quantity));

    /// <summary>Of 3, buy 2 get 1 makes 1 cheaper. A set that isn't full still gives what goes past the ones to buy.</summary>
    private long OfTheSame(long count)
    {
        var size = (long)Buy + Get;
        var full = count / size;
        return MaxSets <= full ? MaxSets.Value * (long)Get : (full * Get) + Math.Max(0, (count % size) - Buy);
    }

    private long Sets(long reached) => Math.Min(reached, MaxSets ?? reached);

    private bool IsGiven(OrderItem item) => given is not null && item.ProductId is { } id && given.Contains(id);
}

/// <summary>
/// A free gift once the whole basket comes to an amount: spend ₹999, get a ghee. Unlike the others it puts the item in
/// itself, as one more line with <see cref="OrderItem.IsGift"/>. See <see cref="StorefrontCouponPricing.GiftPick"/>.
/// </summary>
/// <param name="ProductIds">The sizes to choose from, in the brand's order.</param>
internal sealed record FreeGift(IReadOnlyList<Guid> ProductIds) : CountedOffer
{
    public override string Title(Func<decimal, string> money) => "Free gift";

    public override bool IsAbout(OrderItem item, CouponReach reach) => IsSold(item);

    public override IReadOnlyList<decimal> Off(IReadOnlyList<OrderItem> items, CouponReach reach) => Off(items);

    /// <summary>All of the gift, and nothing of what they buy.</summary>
    public static IReadOnlyList<decimal> Off(IReadOnlyList<OrderItem> items) => [.. items.Select(i => i.IsGift ? i.Amounts.Gross : 0m)];

    /// <summary>It's about what they spend, and never about how many they buy.</summary>
    public override (int BuyMore, int GetMore)? Missing(IReadOnlyList<OrderItem> items, CouponReach reach) => null;
}

/// <summary>A buy X, get Y as the apps and the panel read it.</summary>
/// <param name="Percent">What comes off the ones they get. 100 is free.</param>
/// <param name="GetFrom">same: the cheapest of what they buy. other: one of <paramref name="GetProductIds"/>.</param>
/// <param name="GetProductIds">The sizes they can get. Empty for same.</param>
/// <param name="MaxPerOrder">How many times one order can get it. Null means no end.</param>
public sealed record BuyGetRule(
    int BuyQuantity, int GetQuantity, int Percent, string GetFrom, IReadOnlyCollection<Guid> GetProductIds, int? MaxPerOrder)
{
    internal static BuyGetRule? Of(BuyGet? offer) => offer is null
        ? null
        : new(offer.Buy, offer.Get, offer.Percent, offer.GetProductIds is null ? "same" : "other", offer.GetProductIds ?? [], offer.MaxSets);
}

/// <summary>A set at one price as the apps and the panel read it: any 3 for ₹500.</summary>
/// <param name="Quantity">How many make a set. Different products and sizes can be mixed.</param>
/// <param name="Price">What the whole set costs.</param>
/// <param name="Takes">When prices differ, which ones make up the set: costliest or cheapest.</param>
/// <param name="MaxPerOrder">How many sets one order can have. Null means no end.</param>
public sealed record PriceSetRule(int Quantity, decimal Price, string Takes, int? MaxPerOrder)
{
    internal const string Costliest = "costliest";
    internal const string Cheapest = "cheapest";

    internal static PriceSetRule? Of(PriceSet? set) => set is null
        ? null
        : new(set.Count, set.Price, set.TakesCostliest ? Costliest : Cheapest, set.MaxSets);
}

/// <summary>A free gift as the apps read it. What to spend is the coupon's smallest order.</summary>
/// <param name="ProductIds">The sizes they can choose from. The first one in stock goes in by itself.</param>
public sealed record FreeGiftRule(IReadOnlyList<Guid> ProductIds)
{
    internal static FreeGiftRule? Of(FreeGift? gift) => gift is null ? null : new(gift.ProductIds);
}
