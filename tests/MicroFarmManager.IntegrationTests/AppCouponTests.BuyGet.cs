using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Buy X, get Y. Pickle is 300 and ghee is 700. <c>BuyGetTests</c> has the sums; these are everything around them.</summary>
public sealed partial class AppCouponTests
{
    private const string Quote = "/api/v1/app/quote";
    private const string Place = "/api/v1/app/checkout";
    private const string ThirdFree = "Buy 2, get 1 free";

    [IntegrationFact]
    public async Task AnOfferStartsByItselfAndSaysWhatToAdd()
    {
        var shop = await ShopAsync("offer-auto", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Offer(2, 1, buys: pickle));

        Assert.Equal((ThirdFree, null, 300m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 3))));
        Assert.Equal((ThirdFree, null, 600m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 6))));
        Assert.Equal((null, null, 0m, "0 1"), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 2))));
        Assert.Equal((null, null, 0m, "1 1"), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 1), (ghee.Size, 2))));
        Assert.Equal((null, null, 0m, null), await PriceAsync(shop, Cart(shop, null, (ghee.Size, 3))));

        // The order keeps what it said, and the discount sits on the pickle.
        var placed = await shop.Client.PostExpectingAsync(Place, Cart(shop, null, (ghee.Size, 1), (pickle.Size, 3)), HttpStatusCode.Created);
        var id = placed.GetProperty("orderId").GetGuid();
        Assert.Equal((ThirdFree, JsonValueKind.Null, 300m, 1300m),
            (placed.Text("appliedOffer"), placed.GetProperty("appliedCouponCode").ValueKind, placed.GetProperty("discount").GetDecimal(), placed.GetProperty("total").GetDecimal()));
        Assert.Equal("600.00,700.00", await LineTotalsAsync(id));
        Assert.Equal($"{ThirdFree} 300.00", await UsedAsync(id));

        // Once per order, at half off.
        await PatchAsync(shop, Offer(1, 1, 50, buys: pickle, maxPerOrder: 1));
        Assert.Equal(("Buy 1, get 1 at 50% off", null, 150m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 6))));
        // That order still says what it was placed with.
        Assert.Equal($"{ThirdFree} 300.00", await UsedAsync(id));
    }

    [IntegrationFact]
    public async Task AnOfferCanGiveSomethingElse()
    {
        var shop = await ShopAsync("offer-other", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Offer(2, 1, buys: pickle, gives: ghee));

        Assert.Equal((ThirdFree, null, 700m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 2), (ghee.Size, 1))));
        Assert.Equal((ThirdFree, null, 700m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 2), (ghee.Size, 3))));
        Assert.Equal((null, null, 0m, "0 1"), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 3))));
        Assert.Equal((null, null, 0m, "2 0"), await PriceAsync(shop, Cart(shop, null, (ghee.Size, 1))));
        var placed = await shop.Client.PostExpectingAsync(Place, Cart(shop, null, (pickle.Size, 2), (ghee.Size, 1)), HttpStatusCode.Created);
        Assert.Equal("600.00,0.00", await LineTotalsAsync(placed.GetProperty("orderId").GetGuid()));

        // Buying anything counts, but never the ghee itself.
        await PatchAsync(shop, Offer(2, 1, gives: ghee));
        Assert.Equal((null, null, 0m, "2 0"), await PriceAsync(shop, Cart(shop, null, (ghee.Size, 3))));
        Assert.Equal((ThirdFree, null, 700m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 2), (ghee.Size, 1))));

        // Once the ghee is deleted it stops. It never gives something else.
        var unused = await shop.Farm.CreateProductAsync(await shop.Farm.CreateCropAsync(), "Honey", 250m);
        var honey = (Size: unused, Group: await GroupOfAsync(unused));
        await PatchAsync(shop, Offer(2, 1, gives: honey));
        Assert.Equal((null, null, 0m, "0 1"), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 6))));
        await IntegrationDatabase.ExecuteAsync("delete from public.products where id = @id", ("id", honey.Size));
        await IntegrationDatabase.ExecuteAsync("delete from public.product_groups where id = @id", ("id", honey.Group));
        Assert.Equal((null, null, 0m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 6))));
        Assert.Equal(0, (await SavedAsync(shop)).GetProperty("buyGet").GetProperty("getProducts").GetArrayLength());

        // It can still be ended, by leaving its products out. Only one that already gives other products can do that.
        object Ended(string getFrom) => new
        {
            kind = "buy_get", buyGet = new { buyQuantity = 2, getQuantity = 1, percent = 100, getFrom }, publishShiso = true, endsOn = Today.AddDays(-1),
        };
        await PatchAsync(shop, Ended("other"));
        Assert.Equal((Today.AddDays(-1).ToString("yyyy-MM-dd"), "other"),
            ((await SavedAsync(shop)).Text("endsOn"), (await SavedAsync(shop)).GetProperty("buyGet").Text("getFrom")));
        await PatchAsync(shop, Ended("same"));
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{Coupons}/{(await SavedAsync(shop)).Id()}", Ended("other"), HttpStatusCode.BadRequest);
        await shop.Farm.Client.PostExpectingAsync(Coupons, Ended("other"), HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task ACodeCanGiveItInstead()
    {
        var shop = await ShopAsync("offer-code", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Offer(2, 1, buys: pickle, code: "third"));

        Assert.Equal((null, "THIRD", 300m, null), await PriceAsync(shop, Cart(shop, "third", (pickle.Size, 3))));
        // Nobody hears about it without the code.
        Assert.Equal((null, null, 0m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 3))));
        Assert.Equal((null, null, 0m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 2))));
        await AssertCouponError(shop.Client, Quote, Cart(shop, "THIRD", (pickle.Size, 2)), "quantity");
        await AssertCouponError(shop.Client, Quote, Cart(shop, "THIRD", (ghee.Size, 3)), "products");

        await PatchAsync(shop, Offer(2, 1, buys: pickle, gives: ghee, code: "THIRD"));
        await AssertCouponError(shop.Client, Quote, Cart(shop, "THIRD", (pickle.Size, 2)), "quantity");
        await AssertCouponError(shop.Client, Quote, Cart(shop, "THIRD", (ghee.Size, 1)), "quantity");
        var placed = await shop.Client.PostExpectingAsync(Place, Cart(shop, "THIRD", (pickle.Size, 2), (ghee.Size, 1)), HttpStatusCode.Created);
        Assert.Equal(("THIRD", JsonValueKind.Null), (placed.Text("appliedCouponCode"), placed.GetProperty("appliedOffer").ValueKind));
        Assert.Equal("THIRD 700.00", await UsedAsync(placed.GetProperty("orderId").GetGuid()));
    }

    [IntegrationFact]
    public async Task TheBiggestOneWinsAndAnOrderNeverGetsTwo()
    {
        var shop = await ShopAsync("offer-biggest", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Offer(2, 1, buys: pickle));
        await SaveAsync(shop, Offer(1, 1, 50, buys: ghee));
        foreach (var (code, amount) in new[] { ("SAVE50", 50m), ("SAVE350", 350m), ("SAVE400", 400m) })
        {
            await SaveAsync(shop, Code(code, null, amount));
        }

        // 300 off the pickle or 350 off the ghee, never 650.
        const string halfOff = "Buy 1, get 1 at 50% off";
        object Both(string? code) => Cart(shop, code, (pickle.Size, 3), (ghee.Size, 2));
        Assert.Equal((halfOff, null, 350m, null), await PriceAsync(shop, Both(null)));
        Assert.Equal((ThirdFree, null, 300m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 3), (ghee.Size, 1))));

        // A code worth more is used, and so is one that's worth the same.
        foreach (var (code, off) in new[] { ("SAVE400", 400m), ("SAVE350", 350m) })
        {
            Assert.Equal((null, code, off, null), await PriceAsync(shop, Both(code), notUsed: null));
        }

        Assert.Equal((halfOff, null, 350m, null), await PriceAsync(shop, Both("SAVE50"), notUsed: "better_offer"));
        await AssertCouponError(shop.Client, Quote, Both("SAVE5O"), "not_found");

        // The code that lost isn't used up, and the order doesn't claim it was.
        var key = Guid.NewGuid();
        var placed = await shop.Client.PostExpectingAsync(Place, Cart(shop, "SAVE50", key, 1950m, (pickle.Size, 3), (ghee.Size, 2)), HttpStatusCode.Created);
        var again = await shop.Client.PostExpectingAsync(Place, Cart(shop, "SAVE50", key, 1950m, (pickle.Size, 3), (ghee.Size, 2)), HttpStatusCode.OK);
        foreach (var answer in new[] { placed, again })
        {
            Assert.Equal((halfOff, JsonValueKind.Null, 1950m),
                (answer.Text("appliedOffer"), answer.GetProperty("appliedCouponCode").ValueKind, answer.GetProperty("total").GetDecimal()));
        }

        Assert.Equal($"{halfOff} 350.00", await UsedAsync(placed.GetProperty("orderId").GetGuid()));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.storefront_coupon_redemptions where organization_id = @id", shop.Farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task NobodyPaysMoreThanTheySaw()
    {
        var shop = await ShopAsync("offer-ends", "shiso");
        var (pickle, _) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Offer(2, 1, buys: pickle));
        var quote = await shop.Client.PostExpectingAsync(Quote, Cart(shop, null, (pickle.Size, 3)), HttpStatusCode.OK);
        Assert.Equal(600m, quote.GetProperty("total").GetDecimal());

        var key = Guid.NewGuid();
        var placed = await shop.Client.PostExpectingAsync(Place, Cart(shop, null, key, 600m, (pickle.Size, 3)), HttpStatusCode.Created);
        await EndAsync(shop);

        // A second tap on that order finds it, at the price it was placed at.
        var again = await shop.Client.PostExpectingAsync(Place, Cart(shop, null, key, 600m, (pickle.Size, 3)), HttpStatusCode.OK);
        Assert.Equal((placed.GetProperty("orderId").GetGuid(), 600m, ThirdFree),
            (again.GetProperty("orderId").GetGuid(), again.GetProperty("total").GetDecimal(), again.Text("appliedOffer")));

        // A new one is told the new total, and nothing is placed until they agree to it.
        var next = Guid.NewGuid();
        var changed = await shop.Client.PostExpectingAsync(Place, Cart(shop, null, next, 600m, (pickle.Size, 3)), HttpStatusCode.Conflict);
        Assert.Equal(("total_changed", 900m), (changed.Text("code"), changed.GetProperty("total").GetDecimal()));
        Assert.Equal(1L, await OrdersAsync(shop));
        var agreed = await shop.Client.PostExpectingAsync(Place, Cart(shop, null, next, 900m, (pickle.Size, 3)), HttpStatusCode.Created);
        Assert.Equal((900m, JsonValueKind.Null), (agreed.GetProperty("total").GetDecimal(), agreed.GetProperty("appliedOffer").ValueKind));

        // An app that doesn't say what it showed still works.
        await shop.Client.PostExpectingAsync(Place, Cart(shop, null, (pickle.Size, 3)), HttpStatusCode.Created);
    }

    [IntegrationFact]
    public async Task OnlyOnePersonGetsTheLastUse()
    {
        var shop = await ShopAsync("offer-last", "shiso");
        var (pickle, _) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Offer(2, 1, buys: pickle, maxUses: 1));
        Shop[] people = [shop, await SecondCustomerAsync(shop), await SecondCustomerAsync(shop), await SecondCustomerAsync(shop)];

        var answers = await Task.WhenAll(people.Select(who => who.Client.PostAsJsonAsync(Place, Cart(who, null, Guid.NewGuid(), 600m, (pickle.Size, 3)))));
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.Created);
        foreach (var late in answers.Where(a => a.StatusCode != HttpStatusCode.Created))
        {
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
            Assert.Equal("total_changed", (await late.Content.ReadFromJsonAsync<JsonElement>()).Text("code"));
        }

        Assert.Equal(1L, await OrdersAsync(shop));
        Assert.Equal((null, null, 0m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 3))));
        Assert.Equal((null, null, 0m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 2))));
        Assert.Empty((await ListAsync(shop)).GetProperty("offers").EnumerateArray());

        // Once for each person.
        await PatchAsync(shop, Offer(2, 1, buys: pickle, maxUsesPerUser: 1));
        foreach (var who in people)
        {
            var got = await IntegrationDatabase.ScalarAsync<long>("""
                select count(*) from public.sales_orders where organization_id = @org and consumer_user_id =
                    (select user_id from public.app_customer_addresses where id = @address)
                """, ("org", shop.Farm.OrganizationId), ("address", who.AddressId));
            Assert.Equal(got == 0 ? 300m : 0m, (await PriceAsync(who, Cart(who, null, (pickle.Size, 3)))).Off);
        }
    }

    [IntegrationFact]
    public async Task ItFollowsTheSameRulesAsACode()
    {
        var shop = await ShopAsync("offer-rules", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        var three = (pickle.Size, 3);
        async Task GivesAsync(decimal off, object cart) => Assert.Equal(off, (await PriceAsync(shop, cart)).Off);

        // Cash only: it isn't counted until they pick cash, so the total never goes up.
        await SaveAsync(shop, Offer(2, 1, buys: pickle, paymentMethod: "cod"));
        Assert.Equal((null, null, 0m, null), await PriceAsync(shop, Cart(shop, null, null, three)));
        Assert.Equal((null, null, 0m, null), await PriceAsync(shop, Cart(shop, null, "online", three)));
        await GivesAsync(300m, Cart(shop, null, "cod", three));
        await shop.Client.PostExpectingAsync(Place, Cart(shop, null, Guid.NewGuid(), 600m, three), HttpStatusCode.Created);

        // Three pickles are 900. With a ghee it's enough, and that isn't even what the offer is about.
        await PatchAsync(shop, Offer(2, 1, buys: pickle, minAmount: 1000m));
        Assert.Equal((null, null, 0m, "spend 100"), await PriceAsync(shop, Cart(shop, null, three)));
        await GivesAsync(300m, Cart(shop, null, three, (ghee.Size, 1)));

        // New customers, and then not any more.
        await PatchAsync(shop, Offer(2, 1, buys: pickle, eligibility: "new"));
        await GivesAsync(300m, Cart(shop, null, three));
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set payment_status = 'paid' where organization_id = @id", ("id", shop.Farm.OrganizationId));
        await GivesAsync(0m, Cart(shop, null, three));
        await PatchAsync(shop, Offer(2, 1, buys: pickle, eligibility: "existing"));
        await GivesAsync(300m, Cart(shop, null, three));

        // Nobody hears about it early.
        await PatchAsync(shop, Offer(2, 1, buys: pickle, startsOn: Today.AddDays(1)));
        Assert.Equal((null, null, 0m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 2))));
        Assert.Empty((await ListAsync(shop)).GetProperty("offers").EnumerateArray());

        // A pickle already on offer at 200 comes off at 200.
        await PatchAsync(shop, Offer(2, 1, buys: pickle));
        await IntegrationDatabase.ExecuteAsync("""
            update public.products set sale_price = 200, sale_starts_on = @day, sale_ends_on = @day + 7 where id = @id
            """, ("id", pickle.Size), ("day", Today.AddDays(-1)));
        await GivesAsync(200m, Cart(shop, null, three));
    }

    [IntegrationFact]
    public async Task APrepaidPlanNeverCountsForBuyAndGet()
    {
        var shop = await ShopAsync("offer-plan", "shiso");
        var variantId = await CreatePrepaidCardAsync(shop, price: 800m, deliveryFee: 25m);
        await ConnectRazorpayAsync(shop);
        await SaveAsync(shop, Offer(1, 1));
        await SaveAsync(shop, Offer(1, 1, code: "PAIR"));

        var quote = await shop.Client.PostExpectingAsync("/api/v1/app/prepaid-quote", PrepaidQuote(shop, variantId, 1), HttpStatusCode.OK);
        Assert.Equal((0m, JsonValueKind.Null, JsonValueKind.Null),
            (quote.GetProperty("discount").GetDecimal(), quote.GetProperty("appliedOffer").ValueKind, quote.GetProperty("nextOffer").ValueKind));
        await AssertCouponError(shop.Client, "/api/v1/app/prepaid-quote", PrepaidQuote(shop, variantId, 1, "PAIR"), "products");
    }

    [IntegrationFact]
    public async Task OffersAreSavedListedAndNeverWiden()
    {
        var shop = await ShopAsync("offer-save", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        var other = await factory.CreateFarmAsync("offer-save-other");
        var theirs = (Guid.Empty, await GroupOfAsync(await other.CreateProductAsync(await other.CreateCropAsync())));

        async Task RefusedAsync(string field, object body)
        {
            var problem = await shop.Farm.Client.PostExpectingAsync(Coupons, body, HttpStatusCode.BadRequest);
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), $"{field}: {problem}");
        }

        await RefusedAsync("BuyGet.BuyQuantity", Offer(0, 1));
        await RefusedAsync("BuyGet.BuyQuantity", Offer(1000, 1));
        await RefusedAsync("BuyGet.GetQuantity", Offer(1, 0));
        await RefusedAsync("BuyGet.Percent", Offer(1, 1, 101));
        await RefusedAsync("BuyGet.MaxPerOrder", Offer(1, 1, maxPerOrder: 0));
        await RefusedAsync("BuyGet.GetProductIds", Offer(1, 1, gives: theirs));
        await RefusedAsync("ProductIds", Offer(1, 1, buys: theirs));
        // Giving only what they buy could never be reached, because what it gives doesn't count as bought.
        await RefusedAsync("BuyGet.GetProductIds", Offer(1, 1, buys: pickle, gives: pickle));
        await RefusedAsync("BuyGet", new { kind = "buy_get", publishShiso = true });
        await RefusedAsync("BuyGet", new { kind = "buy_get", percent = 10, buyGet = new { buyQuantity = 1, getQuantity = 1, percent = 100, getFrom = "same" }, publishShiso = true });
        await RefusedAsync("Kind", new { kind = "shipping", code = "X", percent = 10, publishShiso = true });
        // A page from before offers existed doesn't say the kind, and has no way to start one by itself.
        await RefusedAsync("Code", new { percent = 10, publishShiso = true });
        await RefusedAsync("Code", Offer(1, 1, code: "TWO WORDS"));
        Assert.Empty((await shop.Farm.Client.GetExpectingOkAsync(Coupons)).EnumerateArray());

        await SaveAsync(shop, Offer(2, 1, buys: pickle, gives: ghee, maxPerOrder: 3, minAmount: 500m));
        var saved = await SavedAsync(shop);
        var offer = saved.GetProperty("buyGet");
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, JsonValueKind.Null, "only", 500m),
            (saved.GetProperty("code").ValueKind, saved.GetProperty("percent").ValueKind, saved.GetProperty("amount").ValueKind, saved.Text("appliesTo"), saved.GetProperty("minAmount").GetDecimal()));
        Assert.Equal((2, 1, 100, "other", 3, "Ghee"),
            (offer.GetProperty("buyQuantity").GetInt32(), offer.GetProperty("getQuantity").GetInt32(), offer.GetProperty("percent").GetInt32(), offer.Text("getFrom"),
             offer.GetProperty("maxPerOrder").GetInt32(), Assert.Single(offer.GetProperty("getProducts").EnumerateArray()).Text("name")));

        // The apps get offers in a list of their own, so an app that only knows codes never shows an empty one.
        var list = await ListAsync(shop);
        Assert.Empty(list.GetProperty("coupons").EnumerateArray());
        var seen = Assert.Single(list.GetProperty("offers").EnumerateArray());
        Assert.Equal((saved.Id(), ThirdFree, "only", pickle.Size, ghee.Size, "other"),
            (seen.Id(), seen.Text("title"), seen.Text("appliesTo"), seen.GetProperty("productIds")[0].GetGuid(),
             seen.GetProperty("buyGet").GetProperty("getProductIds")[0].GetGuid(), seen.GetProperty("buyGet").Text("getFrom")));

        // A page from before offers existed can't turn it into something else.
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{Coupons}/{saved.Id()}", Code("TEN", 10), HttpStatusCode.Conflict);
        Assert.Equal(offer.ToString(), (await SavedAsync(shop)).GetProperty("buyGet").ToString());

        // With a code it's listed as one, and then back.
        await PatchAsync(shop, Offer(2, 1, buys: pickle, code: "THIRD"));
        list = await ListAsync(shop);
        Assert.Empty(list.GetProperty("offers").EnumerateArray());
        seen = Assert.Single(list.GetProperty("coupons").EnumerateArray());
        Assert.Equal(("THIRD", "same", 0), (seen.Text("code"), seen.GetProperty("buyGet").Text("getFrom"), seen.GetProperty("buyGet").GetProperty("getProductIds").GetArrayLength()));
        Assert.Equal(0L, await GivenAsync(shop));
        await PatchAsync(shop, Offer(2, 1, buys: pickle, gives: ghee));

        // It can become a plain code, which leaves nothing of the offer behind.
        await PatchAsync(shop, new { kind = "percent", code = "TEN", percent = 10, appliesTo = "all", publishShiso = true });
        saved = await SavedAsync(shop);
        Assert.Equal(("TEN", 10, JsonValueKind.Null), (saved.Text("code"), saved.GetProperty("percent").GetInt32(), saved.GetProperty("buyGet").ValueKind));
        Assert.Equal(0L, await GivenAsync(shop));
        // And an older page still saves plain codes.
        await PatchAsync(shop, Code("TEN", 15));
        Assert.Equal(JsonValueKind.Null, (await ListAsync(shop)).GetProperty("coupons")[0].GetProperty("buyGet").ValueKind);

        // Two that start by themselves can run at once, and deleting one clears its products.
        await SaveAsync(shop, Offer(2, 1, buys: pickle, gives: ghee));
        await SaveAsync(shop, Offer(3, 1));
        Assert.Equal(2, (await ListAsync(shop)).GetProperty("offers").GetArrayLength());
        foreach (var row in (await shop.Farm.Client.GetExpectingOkAsync(Coupons)).EnumerateArray())
        {
            await shop.Farm.Client.SendExpectingAsync(HttpMethod.Delete, $"{Coupons}/{row.Id()}", null, HttpStatusCode.NoContent);
        }

        Assert.Equal(0L, await GivenAsync(shop));
    }

    // Offers and baskets ------------------------------------------------------------------------

    private static object Offer(
        int buy, int get, int percent = 100, (Guid Size, Guid Group)? buys = null, (Guid Size, Guid Group)? gives = null, int? maxPerOrder = null,
        string? code = null, decimal? minAmount = null, string? paymentMethod = null, string? eligibility = null, int? maxUses = null,
        int? maxUsesPerUser = null, DateOnly? startsOn = null) => new
    {
        kind = "buy_get",
        code,
        buyGet = new
        {
            buyQuantity = buy,
            getQuantity = get,
            percent,
            getFrom = gives is null ? "same" : "other",
            getProductIds = gives is { } given ? new[] { given.Group } : null,
            maxPerOrder,
        },
        appliesTo = buys is null ? "all" : "only",
        productIds = buys is { } bought ? new[] { bought.Group } : null,
        minAmount,
        paymentMethod,
        customerEligibility = eligibility,
        maxUses,
        maxUsesPerUser,
        startsOn,
        publishShiso = true,
        publishBranded = false,
    };

    private static Task SaveAsync(Shop shop, object body) => shop.Farm.Client.PostExpectingAsync(Coupons, body, HttpStatusCode.NoContent);

    private static async Task PatchAsync(Shop shop, object body) =>
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{Coupons}/{(await SavedAsync(shop)).Id()}", body, HttpStatusCode.NoContent);

    private static async Task<JsonElement> SavedAsync(Shop shop) => Assert.Single((await shop.Farm.Client.GetExpectingOkAsync(Coupons)).EnumerateArray());

    private static Task<JsonElement> ListAsync(Shop shop) => shop.Client.GetExpectingOkAsync($"/api/v1/app/{shop.Farm.OrganizationId}/coupons?scope=shiso");

    private static Task EndAsync(Shop shop) => IntegrationDatabase.ExecuteAsync(
        "update public.storefront_coupons set ends_on = @day where organization_id = @id", ("id", shop.Farm.OrganizationId), ("day", Today.AddDays(-1)));

    private static object Cart(Shop shop, string? code, params (Guid Size, int Quantity)[] lines) => Cart(shop, code, "cod", Guid.NewGuid(), null, lines);

    /// <param name="method">Null while they haven't picked how to pay.</param>
    private static object Cart(Shop shop, string? code, string? method, params (Guid Size, int Quantity)[] lines) => Cart(shop, code, method, Guid.NewGuid(), null, lines);

    /// <param name="expectedTotal">What the app showed them.</param>
    private static object Cart(Shop shop, string? code, Guid key, decimal expectedTotal, params (Guid Size, int Quantity)[] lines) =>
        Cart(shop, code, "cod", key, expectedTotal, lines);

    private static object Cart(Shop shop, string? code, string? method, Guid key, decimal? expectedTotal, (Guid Size, int Quantity)[] lines) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        addressId = shop.AddressId,
        deliveryDate = Today.AddDays(1),
        couponCode = code,
        lines = lines.Select(l => new { productId = l.Size, quantity = l.Quantity }),
        method,
        clientRequestId = key,
        expectedTotal,
    };

    /// <summary>
    /// What a basket is told: the offer, the code, what comes off, and what the next offer needs. That's how many more to
    /// buy and to get, or "spend 119".
    /// </summary>
    private static async Task<(string? Offer, string? Code, decimal Off, string? Next)> PriceAsync(Shop shop, object cart, string? notUsed = null)
    {
        var quote = await shop.Client.PostExpectingAsync(Quote, cart, HttpStatusCode.OK);
        Assert.Equal(notUsed, quote.GetProperty("couponNotUsed").GetString());
        Assert.Equal(
            quote.GetProperty("subtotal").GetDecimal() - quote.GetProperty("discount").GetDecimal() + quote.GetProperty("deliveryFee").GetDecimal(),
            quote.GetProperty("total").GetDecimal());
        var next = quote.GetProperty("nextOffer");
        return (
            quote.GetProperty("appliedOffer").GetString(),
            quote.GetProperty("appliedCouponCode").GetString(),
            quote.GetProperty("discount").GetDecimal(),
            next.ValueKind == JsonValueKind.Null ? null
                : next.GetProperty("spendMore").GetDecimal() is > 0m and var spend ? $"spend {spend:0.##}"
                : $"{next.GetProperty("buyMore")} {next.GetProperty("getMore")}");
    }

    private static Task<string> LineTotalsAsync(Guid orderId) => IntegrationDatabase.ScalarAsync<string>("""
        select string_agg(round(line_total, 2)::text, ',' order by unit_price)
        from public.sales_order_lines where sales_order_id = @id and line_kind = 'product'
        """, orderId);

    private static Task<string> UsedAsync(Guid orderId) => IntegrationDatabase.ScalarAsync<string>(
        "select concat_ws(' ', code, offer, round(discount_amount, 2)) from public.storefront_coupon_redemptions where sales_order_id = @id", orderId);

    private static Task<long> OrdersAsync(Shop shop) =>
        IntegrationDatabase.ScalarAsync<long>("select count(*) from public.sales_orders where organization_id = @id", shop.Farm.OrganizationId);

    private static Task<long> GivenAsync(Shop shop) => IntegrationDatabase.ScalarAsync<long>(
        "select count(*) from public.storefront_coupon_get_products where organization_id = @id", shop.Farm.OrganizationId);
}
