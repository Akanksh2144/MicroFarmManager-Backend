using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Percentages, amounts and sets that start by themselves. <c>PriceSetTests</c> has a set's sums; these are everything around them.</summary>
public sealed partial class AppCouponTests
{
    private const string Hundred = "₹100 off";
    private const string AnyThree = "Any 3 for ₹500";

    [IntegrationFact]
    public async Task AnAmountStartsByItselfAndSaysHowMuchMoreToSpend()
    {
        var shop = await ShopAsync("auto-amount", "shiso");
        var (pickle, _) = await PickleAndGheeAsync(shop);
        var small = await ProductAsync(shop, "Small", 880m);
        var exact = await ProductAsync(shop, "Exact", 999m);
        var short1 = await ProductAsync(shop, "Short", 998m);
        await SaveAsync(shop, Automatic("amount", 100m, minAmount: 999m));
        await SaveAsync(shop, Code("SAVE15", 15));
        await SaveAsync(shop, Code("SAME100", null, 100m));
        await SaveAsync(shop, Code("SAVE99", null, 99m));

        // ₹1,200, ₹880, the exact smallest order, and ₹1 under it.
        object Four(string? code) => Cart(shop, code, (pickle.Size, 4));
        Assert.Equal((Hundred, null, 100m, null), await PriceAsync(shop, Four(null)));
        Assert.Equal((null, null, 0m, "spend 119"), await PriceAsync(shop, Cart(shop, null, (small, 1))));
        Assert.Equal((Hundred, null, 100m, null), await PriceAsync(shop, Cart(shop, null, (exact, 1))));
        Assert.Equal((null, null, 0m, "spend 1"), await PriceAsync(shop, Cart(shop, null, (short1, 1))));

        // The bigger one is used, and a tie goes to the code they typed.
        Assert.Equal((null, "SAVE15", 180m, null), await PriceAsync(shop, Four("SAVE15")));
        Assert.Equal((null, "SAME100", 100m, null), await PriceAsync(shop, Four("SAME100")));
        Assert.Equal((Hundred, null, 100m, null), await PriceAsync(shop, Four("SAVE99"), notUsed: "better_offer"));
        // Something is off already, so they aren't told to spend more.
        Assert.Equal((null, "SAVE15", 132m, null), await PriceAsync(shop, Cart(shop, "SAVE15", (small, 1))));

        var placed = await shop.Client.PostExpectingAsync(Place, Cart(shop, null, Guid.NewGuid(), 1100m, (pickle.Size, 4)), HttpStatusCode.Created);
        Assert.Equal((Hundred, 1100m), (placed.Text("appliedOffer"), placed.GetProperty("total").GetDecimal()));
        Assert.Equal($"{Hundred} 100.00", await UsedAsync(placed.GetProperty("orderId").GetGuid()));
    }

    [IntegrationFact]
    public async Task APercentStartsByItselfOnWhatItsFor()
    {
        var shop = await ShopAsync("auto-percent", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Automatic("percent", 10m, maxDiscount: 50m, only: pickle.Group));

        const string tenOff = "10% off, up to ₹50";
        Assert.Equal((tenOff, null, 30m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 1), (ghee.Size, 1))));
        Assert.Equal((tenOff, null, 50m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 3))));
        Assert.Equal((null, null, 0m, null), await PriceAsync(shop, Cart(shop, null, (ghee.Size, 1))));

        // The app is told what it is, so it can label products before anything is in the basket.
        var list = await ListAsync(shop);
        Assert.Empty(list.GetProperty("coupons").EnumerateArray());
        var seen = Assert.Single(list.GetProperty("offers").EnumerateArray());
        Assert.Equal((tenOff, 10, 50m, JsonValueKind.Null, JsonValueKind.Null, JsonValueKind.Null, pickle.Size),
            (seen.Text("title"), seen.GetProperty("percent").GetInt32(), seen.GetProperty("maxDiscount").GetDecimal(), seen.GetProperty("amount").ValueKind,
             seen.GetProperty("buyGet").ValueKind, seen.GetProperty("set").ValueKind, Assert.Single(seen.GetProperty("productIds").EnumerateArray()).GetGuid()));
    }

    [IntegrationFact]
    public async Task AnyThreeCostFiveHundred()
    {
        var shop = await ShopAsync("set-sums", "shiso");
        var sizes = new List<Guid>();
        foreach (var price in new[] { 250m, 200m, 180m, 150m })
        {
            sizes.Add(await ProductAsync(shop, $"Jar {price}", price));
        }

        object Jars(int at, int count, string? code = null) => Cart(shop, code, (sizes[at], count));
        object All(string? code = null) => Cart(shop, code, [.. sizes.Select(size => (size, 1))]);
        // For the jars. Small baskets pay for delivery too.
        async Task<decimal> PaysAsync(object cart)
        {
            var quote = await shop.Client.PostExpectingAsync(Quote, cart, HttpStatusCode.OK);
            return quote.GetProperty("total").GetDecimal() - quote.GetProperty("deliveryFee").GetDecimal();
        }

        await SaveAsync(shop, Set(3, 500m, "costliest"));
        Assert.Equal((AnyThree, null, 130m, null), await PriceAsync(shop, All()));
        Assert.Equal(650m, await PaysAsync(All()));
        Assert.Equal((null, null, 0m, "1 0"), await PriceAsync(shop, Jars(1, 2)));
        Assert.Equal(450m, await PaysAsync(Jars(3, 3)));
        Assert.Equal(1200m, await PaysAsync(Jars(1, 7)));

        // Each item keeps its part of it, so a bill or a return adds up to what they paid.
        var placed = await shop.Client.PostExpectingAsync(Place, All(), HttpStatusCode.Created);
        var id = placed.GetProperty("orderId").GetGuid();
        Assert.Equal("150.00,142.86,158.73,198.41", await LineTotalsAsync(id));
        Assert.Equal($"{AnyThree} 130.00", await UsedAsync(id));

        await PatchAsync(shop, Set(3, 500m, "cheapest", maxPerOrder: 1));
        Assert.Equal(750m, await PaysAsync(All()));
        Assert.Equal(1300m, await PaysAsync(Jars(1, 7)));

        // With a code, it says why not.
        await PatchAsync(shop, Set(3, 500m, "costliest", code: "ANY3"));
        Assert.Equal((null, "ANY3", 130m, null), await PriceAsync(shop, All("any3")));
        Assert.Equal((null, null, 0m, null), await PriceAsync(shop, Jars(1, 2)));
        await AssertCouponError(shop.Client, Quote, Jars(1, 2, "ANY3"), "quantity");
        await AssertCouponError(shop.Client, Quote, Jars(3, 3, "ANY3"), "no_saving");
    }

    [IntegrationFact]
    public async Task TheNearestOfferIsSuggestedFirst()
    {
        var shop = await ShopAsync("auto-next", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        async Task<string?> NextAsync(params (Guid, int)[] lines) =>
            (await shop.Client.PostExpectingAsync(Quote, Cart(shop, null, lines), HttpStatusCode.OK)).GetProperty("nextOffer") is { ValueKind: JsonValueKind.Object } next
                ? $"{next.Text("title")}: {next.GetProperty("buyMore")} {next.GetProperty("getMore")} {next.GetProperty("spendMore").GetDecimal():0.##}"
                : null;

        await SaveAsync(shop, Automatic("amount", 200m, minAmount: 3000m));
        await SaveAsync(shop, Automatic("amount", 100m, minAmount: 999m));
        Assert.Equal($"{Hundred}: 0 0 399", await NextAsync((pickle.Size, 2)));

        // Adding one more is easier than spending more, whatever it costs.
        await SaveAsync(shop, Set(3, 500m, "costliest", only: pickle.Group));
        Assert.Equal($"{AnyThree}: 1 0 0", await NextAsync((pickle.Size, 2)));
        Assert.Equal($"{Hundred}: 0 0 299", await NextAsync((ghee.Size, 1)));
        // Nothing to add once something is off.
        Assert.Null(await NextAsync((pickle.Size, 3)));
        Assert.Null(await NextAsync((ghee.Size, 2)));

        // One that needs more items and more spent isn't a step away.
        await EndAsync(shop);
        await SaveAsync(shop, Set(3, 500m, "costliest", minAmount: 2000m));
        Assert.Null(await NextAsync((pickle.Size, 2)));
        Assert.Equal($"{AnyThree}: 0 0 1100", await NextAsync((pickle.Size, 3)));

        // Nobody is told to spend more for something they can't have.
        await EndAsync(shop);
        await SaveAsync(shop, Automatic("amount", 100m, minAmount: 999m, eligibility: "existing"));
        await SaveAsync(shop, Automatic("amount", 100m, minAmount: 999m, paymentMethod: "online"));
        await SaveAsync(shop, Automatic("amount", 100m, minAmount: 999m, only: ghee.Group));
        Assert.Null(await NextAsync((pickle.Size, 2)));
        Assert.Equal($"{Hundred}: 0 0 299", await NextAsync((ghee.Size, 1)));
    }

    [IntegrationFact]
    public async Task OnlyOnePersonGetsTheLastUseOfAnAutomaticAmount()
    {
        var shop = await ShopAsync("auto-last", "shiso");
        var (pickle, _) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Automatic("amount", 100m, maxUses: 1));
        Shop[] people = [shop, await SecondCustomerAsync(shop), await SecondCustomerAsync(shop)];

        var answers = await Task.WhenAll(people.Select(who => who.Client.PostAsJsonAsync(Place, Cart(who, null, Guid.NewGuid(), 800m, (pickle.Size, 3)))));
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.Created);
        foreach (var late in answers.Where(a => a.StatusCode != HttpStatusCode.Created))
        {
            Assert.Equal(("total_changed", HttpStatusCode.Conflict), ((await late.Content.ReadFromJsonAsync<JsonElement>()).Text("code"), late.StatusCode));
        }

        Assert.Equal(1L, await OrdersAsync(shop));
        Assert.Equal((null, null, 0m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 3))));
    }

    [IntegrationFact]
    public async Task APrepaidPlanGetsWhatACodeWouldTakeOff()
    {
        var shop = await ShopAsync("auto-plan", "shiso");
        var variantId = await CreatePrepaidCardAsync(shop, price: 800m, deliveryFee: 25m);
        await ConnectRazorpayAsync(shop);
        const string quotePath = "/api/v1/app/prepaid-quote";
        const string placePath = "/api/v1/app/prepaid-checkout";
        async Task<(string? Offer, decimal Total, JsonValueKind Next)> PlanAsync()
        {
            var quote = await shop.Client.PostExpectingAsync(quotePath, PrepaidQuote(shop, variantId, 1), HttpStatusCode.OK);
            return (quote.GetProperty("appliedOffer").GetString(), quote.GetProperty("total").GetDecimal(), quote.GetProperty("nextOffer").ValueKind);
        }

        // There's nothing to add to a plan, so it's never told to spend more. A set needs products.
        await SaveAsync(shop, Automatic("amount", 100m, minAmount: 999m));
        await SaveAsync(shop, Set(2, 100m, "costliest"));
        Assert.Equal((null, 825m, JsonValueKind.Null), await PlanAsync());

        await SaveAsync(shop, Automatic("percent", 10m));
        Assert.Equal(("10% off", 745m, JsonValueKind.Null), await PlanAsync());

        // It ends while they check out. They're told, and nothing is placed until they agree.
        await EndAsync(shop);
        var late = await shop.Client.PostExpectingAsync(placePath, Plan(745m), HttpStatusCode.Conflict);
        Assert.Equal(("total_changed", 825m), (late.Text("code"), late.GetProperty("total").GetDecimal()));
        Assert.Equal(0L, await OrdersAsync(shop));
        var placed = await shop.Client.PostExpectingAsync(placePath, Plan(825m), HttpStatusCode.Created);
        Assert.Equal(825m, placed.GetProperty("total").GetDecimal());

        object Plan(decimal expectedTotal) => new
        {
            scope = shop.Scope,
            organizationId = shop.Farm.OrganizationId,
            variantId,
            addressId = shop.AddressId,
            deliveryWeekday = 1,
            varieties = new[] { "Basil" },
            clientRequestId = Guid.NewGuid(),
            method = "online",
            expectedTotal,
        };
    }

    [IntegrationFact]
    public async Task SetsAndAutomaticOnesAreSavedAndOlderPagesCantChangeThem()
    {
        var shop = await ShopAsync("set-save", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);

        async Task RefusedAsync(string field, object body)
        {
            var problem = await shop.Farm.Client.PostExpectingAsync(Coupons, body, HttpStatusCode.BadRequest);
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), $"{field}: {problem}");
        }

        await RefusedAsync("Set", new { kind = "set", publishShiso = true });
        await RefusedAsync("Set.Quantity", Set(1, 500m, "costliest"));
        await RefusedAsync("Set.Quantity", Set(1000, 500m, "costliest"));
        await RefusedAsync("Set.Price", Set(3, 0m, "costliest"));
        await RefusedAsync("Set.Takes", Set(3, 500m, "any"));
        await RefusedAsync("Set.MaxPerOrder", Set(3, 500m, "costliest", maxPerOrder: 0));
        await RefusedAsync("Set", new { kind = "set", percent = 10, set = new { quantity = 3, price = 500, takes = "costliest" }, publishShiso = true });
        Assert.Empty((await shop.Farm.Client.GetExpectingOkAsync(Coupons)).EnumerateArray());

        await SaveAsync(shop, Set(3, 499.5m, "cheapest", only: pickle.Group, maxPerOrder: 2));
        var saved = await SavedAsync(shop);
        var set = saved.GetProperty("set");
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, JsonValueKind.Null, JsonValueKind.Null, "only"),
            (saved.GetProperty("code").ValueKind, saved.GetProperty("percent").ValueKind, saved.GetProperty("amount").ValueKind, saved.GetProperty("buyGet").ValueKind, saved.Text("appliesTo")));
        Assert.Equal((3, 499.5m, "cheapest", 2),
            (set.GetProperty("quantity").GetInt32(), set.GetProperty("price").GetDecimal(), set.Text("takes"), set.GetProperty("maxPerOrder").GetInt32()));
        var seen = Assert.Single((await ListAsync(shop)).GetProperty("offers").EnumerateArray());
        Assert.Equal(("Any 3 for ₹499.50", set.ToString()), (seen.Text("title"), seen.GetProperty("set").ToString()));

        // A page from before offers existed only knows percents and amounts with a code.
        var path = $"{Coupons}/{saved.Id()}";
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, path, Code("TEN", 10), HttpStatusCode.Conflict);
        Assert.Equal(set.ToString(), (await SavedAsync(shop)).GetProperty("set").ToString());
        await PatchAsync(shop, Automatic("percent", 10m));
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, path, Code("TEN", 10), HttpStatusCode.Conflict);
        saved = await SavedAsync(shop);
        Assert.Equal((JsonValueKind.Null, 10, JsonValueKind.Null), (saved.GetProperty("code").ValueKind, saved.GetProperty("percent").GetInt32(), saved.GetProperty("set").ValueKind));

        // Each kind can become another one, and nothing of the old one stays.
        await PatchAsync(shop, Offer(2, 1, gives: ghee));
        await PatchAsync(shop, Set(4, 800m, "costliest"));
        Assert.Equal(0L, await GivenAsync(shop));
        Assert.Equal((4, JsonValueKind.Null), ((await SavedAsync(shop)).GetProperty("set").GetProperty("quantity").GetInt32(), (await SavedAsync(shop)).GetProperty("buyGet").ValueKind));
        await PatchAsync(shop, Automatic("amount", 50m));
        saved = await SavedAsync(shop);
        Assert.Equal((50m, JsonValueKind.Null), (saved.GetProperty("amount").GetDecimal(), saved.GetProperty("set").ValueKind));
        // With a code again, the older page can save it.
        await PatchAsync(shop, new { kind = "amount", code = "FIFTY", amount = 50, publishShiso = true });
        await PatchAsync(shop, Code("SIXTY", null, 60m));
        Assert.Equal(60m, (await SavedAsync(shop)).GetProperty("amount").GetDecimal());
    }

    // Discounts --------------------------------------------------------------------------------

    /// <param name="kind">percent or amount.</param>
    private static object Automatic(
        string kind, decimal value, decimal? minAmount = null, decimal? maxDiscount = null, Guid? only = null, int? maxUses = null,
        string? eligibility = null, string? paymentMethod = null) => new
    {
        kind,
        percent = kind == "percent" ? (int?)value : null,
        amount = kind == "amount" ? value : (decimal?)null,
        minAmount,
        maxDiscount,
        appliesTo = only is null ? "all" : "only",
        productIds = only is { } group ? new[] { group } : null,
        maxUses,
        customerEligibility = eligibility,
        paymentMethod,
        publishShiso = true,
    };

    private static object Set(
        int quantity, decimal price, string takes, int? maxPerOrder = null, string? code = null, Guid? only = null, decimal? minAmount = null) => new
    {
        kind = "set",
        code,
        set = new { quantity, price, takes, maxPerOrder },
        appliesTo = only is null ? "all" : "only",
        productIds = only is { } group ? new[] { group } : null,
        minAmount,
        publishShiso = true,
    };

    /// <summary>Something else to buy, without tax.</summary>
    private static async Task<Guid> ProductAsync(Shop shop, string name, decimal price)
    {
        var id = await shop.Farm.CreateProductAsync(await shop.Farm.CreateCropAsync(), name, price);
        await IntegrationDatabase.ExecuteAsync("update public.product_groups set publish_shiso = true where id = @id", ("id", await GroupOfAsync(id)));
        await IntegrationDatabase.ExecuteAsync("update public.products set publish_shiso = true, tax_rate_percent = 0 where id = @id", ("id", id));
        return id;
    }
}
