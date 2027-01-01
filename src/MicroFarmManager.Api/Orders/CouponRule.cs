using MicroFarmManager.Api.Endpoints;

namespace MicroFarmManager.Api.Orders;

/// <summary>What a coupon takes off a basket: a percent, an amount, or some of what's in it for less.</summary>
/// <param name="Percent">Null for an amount, and for a buy X, get Y, which has its own.</param>
/// <param name="Reach">The items it takes money off. On a buy X, get Y, the ones that count as bought.</param>
internal sealed record CouponRule(int? Percent, decimal? Amount, decimal? MaxDiscount, CouponReach Reach, BuyGet? BuyGet)
{
    /// <summary>Whether <paramref name="item"/> is one it's about.</summary>
    public bool WorksOn(OrderItem item) => BuyGet?.IsAbout(item, Reach) ?? Reach.Covers(item);

    /// <summary>What it takes off these items in all.</summary>
    public decimal Worth(IReadOnlyList<OrderItem> items) => BuyGet is { } offer
        ? offer.Off(items, Reach).Sum()
        : StorefrontCouponPricing.Worth(Percent, Amount, MaxDiscount, items.Where(Reach.Covers).Sum(i => i.Amounts.Gross));

    /// <summary>The items with it taken off. It's the only discount they get.</summary>
    public IReadOnlyList<OrderItem> TakeOff(IReadOnlyList<OrderItem> items) => BuyGet is { } offer
        ? OrderPlacement.TakeOff(items, offer.Off(items, Reach))
        : OrderPlacement.TakeOff(items, Worth(items), Percent, Reach);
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
internal sealed record BuyGet(int Buy, int Get, int Percent, IReadOnlyCollection<Guid>? GetProductIds, int? MaxSets)
{
    private readonly HashSet<Guid>? given = GetProductIds is null ? null : [.. GetProductIds];

    /// <summary>What shoppers and the brand read.</summary>
    public string Title => Percent == 100 ? $"Buy {Buy}, get {Get} free" : $"Buy {Buy}, get {Get} at {Percent}% off";

    /// <summary>Bought for it, or given by it. Once what it gives is deleted, it's about nothing.</summary>
    public bool IsAbout(OrderItem item, CouponReach reach) =>
        given is not { Count: 0 } && (CountsAsBought(item, reach) || (IsSold(item) && IsGiven(item)));

    /// <summary>A prepaid plan isn't a product, and something that costs nothing can't get cheaper.</summary>
    public bool CountsAsBought(OrderItem item, CouponReach reach) => IsSold(item) && !IsGiven(item) && reach.Covers(item);

    /// <summary>What comes off each item, in their order.</summary>
    public IReadOnlyList<decimal> Off(IReadOnlyList<OrderItem> items, CouponReach reach)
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

    /// <summary>
    /// How many more to buy, and how many of what they get to add, for a basket that gets nothing yet.
    /// Null when nothing in it has to do with this.
    /// </summary>
    public (int BuyMore, int GetMore)? Missing(IReadOnlyList<OrderItem> items, CouponReach reach)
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

    private static bool IsSold(OrderItem item) => item is { ProductId: not null, Amounts.UnitPrice: > 0m };
}

/// <summary>A buy X, get Y as the apps and the panel read it.</summary>
/// <param name="Percent">What comes off the ones they get. 100 is free.</param>
/// <param name="GetFrom">same: the cheapest of what they buy. other: one of <paramref name="GetProductIds"/>.</param>
/// <param name="GetProductIds">Every size they can get. Empty for same.</param>
/// <param name="MaxPerOrder">How many times one order can get it. Null means no end.</param>
public sealed record BuyGetRule(
    int BuyQuantity, int GetQuantity, int Percent, string GetFrom, IReadOnlyCollection<Guid> GetProductIds, int? MaxPerOrder)
{
    internal static BuyGetRule? Of(BuyGet? offer) => offer is null
        ? null
        : new(offer.Buy, offer.Get, offer.Percent, offer.GetProductIds is null ? "same" : "other", offer.GetProductIds ?? [], offer.MaxSets);
}
