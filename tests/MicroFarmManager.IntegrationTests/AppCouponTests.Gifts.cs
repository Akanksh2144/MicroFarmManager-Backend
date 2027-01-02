using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>A free gift over an amount. The first choice is ghee 100 g, which costs 150, and then honey 50 g at 80.</summary>
public sealed partial class AppCouponTests
{
    private const string FreeGift = "Free gift";

    [IntegrationFact]
    public async Task AGiftGoesInByItselfOnceTheySpendEnough()
    {
        var shop = await ShopAsync("gift-auto", "shiso");
        var (ghee, honey) = await GiftsAsync(shop);
        await SaveAsync(shop, Gift(999m, [ghee, honey]));
        async Task<Guid> CostsAsync(decimal price) => await ProductAsync(shop, $"Costs {price}", price);

        // They still pay for what they bought, and nothing for the gift.
        var big = await CostsAsync(1050m);
        var quote = await shop.Client.PostExpectingAsync(Quote, Cart(shop, null, (big, 1)), HttpStatusCode.OK);
        Assert.Equal((1050m, 0m, 1050m, FreeGift, JsonValueKind.Null),
            (quote.GetProperty("subtotal").GetDecimal(), quote.GetProperty("discount").GetDecimal(), quote.GetProperty("total").GetDecimal(),
             quote.Text("appliedOffer"), quote.GetProperty("giftNotUsed").ValueKind));
        var gift = quote.GetProperty("gift");
        Assert.Equal((ghee, "A2 ghee, 100 g"), (gift.GetProperty("productId").GetGuid(), gift.Text("name")));
        Assert.Equal([(ghee, 150m), (honey, 80m)], gift.GetProperty("choices").EnumerateArray().Select(c => (c.GetProperty("productId").GetGuid(), c.GetProperty("price").GetDecimal())));

        // The exact amount is enough, and ₹1 less isn't.
        Assert.Equal((ghee, null), await GiftAsync(shop, Cart(shop, null, (await CostsAsync(999m), 1))));
        Assert.Equal((null, "spend 1"), await GiftAsync(shop, Cart(shop, null, (await CostsAsync(998m), 1))));
        Assert.Equal((null, "spend 59"), await GiftAsync(shop, Cart(shop, null, (await CostsAsync(940m), 1))));

        // The order has it as a line of its own, at its price with all of it off.
        var placed = await shop.Client.PostExpectingAsync(Place, Cart(shop, null, Guid.NewGuid(), 1050m, (big, 1)), HttpStatusCode.Created);
        var id = placed.GetProperty("orderId").GetGuid();
        Assert.Equal((1050m, 0m, 1050m, FreeGift, ghee, "A2 ghee, 100 g"),
            (placed.GetProperty("subtotal").GetDecimal(), placed.GetProperty("discount").GetDecimal(), placed.GetProperty("total").GetDecimal(),
             placed.Text("appliedOffer"), placed.GetProperty("gift").GetProperty("productId").GetGuid(), placed.GetProperty("gift").Text("name")));
        Assert.Equal("0.00,1050.00", await LineTotalsAsync(id));
        Assert.Equal($"{FreeGift} 150.00", await UsedAsync(id));
        Assert.Equal(["False", "True"], await SeenAsync(id));

        // It's the brand's to send, so it's on the order they see too.
        var order = await shop.Farm.Client.GetExpectingOkAsync($"/api/v1/orders/{id}");
        Assert.Equal([(1050m, 0m, false), (150m, 100m, true)], order.GetProperty("lines").EnumerateArray().Select(l => (
            l.GetProperty("unitPrice").GetDecimal(), l.GetProperty("discountPercent").GetDecimal(), l.GetProperty("isGift").GetBoolean())));

        async Task<IEnumerable<string>> SeenAsync(Guid order) => (await shop.Client.GetExpectingOkAsync($"/api/v1/app/orders/{order}?scope=shiso"))
            .GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("isGift").GetBoolean().ToString());
    }

    [IntegrationFact]
    public async Task TheyCanChangeTheGiftOrTakeItOut()
    {
        var shop = await ShopAsync("gift-pick", "shiso");
        var (ghee, honey) = await GiftsAsync(shop);
        var (pickle, _) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Gift(600m, [ghee, honey]));
        object Two(Guid? gift = null, bool noGift = false, string? code = null) => GiftCart(shop, code, gift, noGift, null, (pickle.Size, 2));

        Assert.Equal((honey, null), await GiftAsync(shop, Two(honey)));
        // Something that isn't on the list, and one they'd have to buy, give the first one.
        Assert.Equal((ghee, null), await GiftAsync(shop, Two(pickle.Size)));
        // Taken out, it stays out, and isn't offered again.
        Assert.Equal((null, null), await GiftAsync(shop, Two(noGift: true)));
        var without = await shop.Client.PostExpectingAsync(Place, Two(noGift: true), HttpStatusCode.Created);
        Assert.Equal((600m, JsonValueKind.Null), (without.GetProperty("total").GetDecimal(), without.GetProperty("gift").ValueKind));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.sales_order_lines where is_gift and organization_id = @id", shop.Farm.OrganizationId));

        // Then the next best one is used. The cheaper gift still counts as what the first one is worth.
        await SaveAsync(shop, Automatic("amount", 100m));
        Assert.Equal((Hundred, null, 100m, null), await PriceAsync(shop, Two(noGift: true)));
        Assert.Equal((honey, null), await GiftAsync(shop, Two(honey)));

        // A gift with a code comes with the code, and goes when the code does.
        await SaveAsync(shop, Gift(600m, [honey], code: "SWEET"));
        await IntegrationDatabase.ExecuteAsync("delete from public.storefront_coupons where organization_id = @id and code is null", ("id", shop.Farm.OrganizationId));
        var typed = await shop.Client.PostExpectingAsync(Quote, Two(noGift: true, code: "sweet"), HttpStatusCode.OK);
        Assert.Equal(("SWEET", honey, 0m), (typed.Text("appliedCouponCode"), typed.GetProperty("gift").GetProperty("productId").GetGuid(), typed.GetProperty("discount").GetDecimal()));
        Assert.Equal((null, null), await GiftAsync(shop, Two()));
        await AssertCouponError(shop.Client, Quote, Cart(shop, "SWEET", (pickle.Size, 1)), "min_amount");
    }

    [IntegrationFact]
    public async Task TheBiggerOfAGiftAndACodeIsUsed()
    {
        var shop = await ShopAsync("gift-code", "shiso");
        var (ghee, honey) = await GiftsAsync(shop);
        var (pickle, _) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Gift(600m, [ghee, honey]));
        foreach (var amount in new[] { 149m, 150m, 210m })
        {
            await SaveAsync(shop, Code($"OFF{amount}", null, amount));
        }

        async Task<(string? Code, decimal Off, Guid? Gift, string? CodeNotUsed, string? GiftNotUsed)> WithAsync(string code, Guid? gift = null, bool noGift = false)
        {
            var quote = await shop.Client.PostExpectingAsync(Quote, GiftCart(shop, code, gift, noGift, null, (pickle.Size, 2)), HttpStatusCode.OK);
            return (quote.GetProperty("appliedCouponCode").GetString(), quote.GetProperty("discount").GetDecimal(), GiftOf(quote),
                quote.GetProperty("couponNotUsed").GetString(), quote.GetProperty("giftNotUsed").GetString());
        }

        // The code is worth more, so the gift is out and they're told. A tie goes to the code too.
        Assert.Equal(("OFF210", 210m, null, null, "better_code"), await WithAsync("OFF210"));
        Assert.Equal(("OFF150", 150m, null, null, "better_code"), await WithAsync("OFF150"));
        Assert.Equal((null, 0m, ghee, "better_offer", null), await WithAsync("OFF149"));
        // Picking the cheaper gift doesn't lose it to the code.
        Assert.Equal((null, 0m, honey, "better_offer", null), await WithAsync("OFF149", honey));
        // Nothing to tell them about once they took it out themselves.
        Assert.Equal(("OFF149", 149m, null, null, null), await WithAsync("OFF149", noGift: true));
    }

    [IntegrationFact]
    public async Task TheFirstGiftInStockIsGiven()
    {
        var shop = await ShopAsync("gift-stock", "shiso");
        var (ghee, honey) = await GiftsAsync(shop);
        var (pickle, _) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Gift(600m, [ghee, honey]));
        object Two(params (Guid, int)[] more) => Cart(shop, null, [(pickle.Size, 2), .. more]);

        // One ghee is left. Whoever buys it can't have it as a gift too.
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/organization/modules/farm", new { enabled = false }, HttpStatusCode.OK);
        await ReceiveAsync(shop.Farm, ghee, 1);
        await IntegrationDatabase.ExecuteAsync("update public.products set publish_shiso = true where id = @id", ("id", ghee));
        Assert.Equal((ghee, null), await GiftAsync(shop, Two()));
        Assert.Equal((honey, null), await GiftAsync(shop, Two((ghee, 1))));

        // The order takes it, and the next person gets the honey.
        var key = Guid.NewGuid();
        var placed = await shop.Client.PostExpectingAsync(Place, GiftCart(shop, null, ghee, false, key, (pickle.Size, 2)), HttpStatusCode.Created);
        Assert.Equal(1, await IntegrationDatabase.ScalarAsync<int>(
            "select quantity_allocated from public.sales_order_lines where is_gift and sales_order_id = @id", placed.GetProperty("orderId").GetGuid()));
        var other = await SecondCustomerAsync(shop);
        Assert.Equal((honey, null), await GiftAsync(other, Cart(other, null, (pickle.Size, 2))));

        // Tapping again finds the same order, and the same tap can't ask for another gift.
        Assert.Equal(placed.GetProperty("orderId").GetGuid(),
            (await shop.Client.PostExpectingAsync(Place, GiftCart(shop, null, ghee, false, key, (pickle.Size, 2)), HttpStatusCode.OK)).GetProperty("orderId").GetGuid());
        await shop.Client.PostExpectingAsync(Place, GiftCart(shop, null, honey, false, key, (pickle.Size, 2)), HttpStatusCode.UnprocessableEntity);

        // It ran out while they were paying, so they see the other one first and nothing is placed.
        var next = Guid.NewGuid();
        var changed = await other.Client.PostExpectingAsync(Place, GiftCart(other, null, ghee, false, next, (pickle.Size, 2)), HttpStatusCode.Conflict);
        Assert.Equal(("gift_changed", honey), (changed.Text("code"), changed.GetProperty("giftProductId").GetGuid()));
        Assert.Equal(1L, await OrdersAsync(shop));
        var agreed = await other.Client.PostExpectingAsync(Place, GiftCart(other, null, honey, false, next, (pickle.Size, 2)), HttpStatusCode.Created);
        Assert.Equal(honey, agreed.GetProperty("gift").GetProperty("productId").GetGuid());

        // With both gone there's no gift, and nobody is told to spend more for one. A code for it says why.
        await IntegrationDatabase.ExecuteAsync("update public.products set sold_out = true where id = @id", ("id", honey));
        Assert.Equal((null, null), await GiftAsync(other, Cart(other, null, (pickle.Size, 2))));
        Assert.Equal((null, null), await GiftAsync(other, Cart(other, null, (pickle.Size, 1))));
        changed = await other.Client.PostExpectingAsync(Place, GiftCart(other, null, honey, false, Guid.NewGuid(), (pickle.Size, 2)), HttpStatusCode.Conflict);
        Assert.Equal(("gift_changed", JsonValueKind.Null), (changed.Text("code"), changed.GetProperty("giftProductId").ValueKind));
        await SaveAsync(shop, Gift(600m, [honey], code: "SWEET"));
        await AssertCouponError(other.Client, Quote, Cart(other, "SWEET", (pickle.Size, 2)), "gift_sold_out");
    }

    [IntegrationFact]
    public async Task AGiftNeverHelpsReachFreeDeliveryAndFollowsTheSameRules()
    {
        var shop = await ShopAsync("gift-rules", "shiso");
        var (ghee, _) = await GiftsAsync(shop);
        var basket = await ProductAsync(shop, "Basket", 450m);
        await SaveAsync(shop, Gift(400m, [ghee], maxUses: 1));

        // Delivery is free from 500. 450 and a gift of 150 isn't 500.
        var quote = await shop.Client.PostExpectingAsync(Quote, Cart(shop, null, (basket, 1)), HttpStatusCode.OK);
        Assert.Equal((ghee, 40m, 490m), (GiftOf(quote), quote.GetProperty("deliveryFee").GetDecimal(), quote.GetProperty("total").GetDecimal()));

        // The last use goes to one of them. The others see that the gift is gone before they order.
        Shop[] people = [shop, await SecondCustomerAsync(shop), await SecondCustomerAsync(shop)];
        var answers = await Task.WhenAll(people.Select(who => who.Client.PostAsJsonAsync(Place, GiftCart(who, null, ghee, false, Guid.NewGuid(), (basket, 1)))));
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.Created);
        foreach (var late in answers.Where(a => a.StatusCode != HttpStatusCode.Created))
        {
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
            Assert.Contains((await late.Content.ReadFromJsonAsync<JsonElement>()).Text("code"), new[] { "gift_changed", "total_changed" });
        }

        Assert.Equal(1L, await OrdersAsync(shop));
        Assert.Equal((null, null), await GiftAsync(shop, Cart(shop, null, (basket, 1))));

        // A prepaid plan isn't something they put in a basket.
        await PatchAsync(shop, Gift(100m, [ghee]));
        var plan = await CreatePrepaidCardAsync(shop, 800m, 0m);
        var prepaid = await shop.Client.PostExpectingAsync("/api/v1/app/prepaid-quote", PrepaidQuote(shop, plan, 1), HttpStatusCode.OK);
        Assert.Equal((null, 800m), (GiftOf(prepaid), prepaid.GetProperty("total").GetDecimal()));
    }

    [IntegrationFact]
    public async Task GiftsAreSavedListedAndNeverWiden()
    {
        var shop = await ShopAsync("gift-save", "shiso");
        var (ghee, honey) = await GiftsAsync(shop);
        var other = await factory.CreateFarmAsync("gift-save-other");
        var theirs = await other.CreateProductAsync(await other.CreateCropAsync());
        var unpriced = await ProductAsync(shop, "No price", 0m);

        async Task RefusedAsync(string field, object body)
        {
            var problem = await shop.Farm.Client.PostExpectingAsync(Coupons, body, HttpStatusCode.BadRequest);
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), $"{field}: {problem}");
        }

        await RefusedAsync("Gift.SizeIds", Gift(999m, []));
        await RefusedAsync("Gift.SizeIds", Gift(999m, null));
        await RefusedAsync("Gift.SizeIds", Gift(999m, [ghee, theirs]));
        await RefusedAsync("Gift.SizeIds", Gift(999m, [ghee, unpriced]));
        await RefusedAsync("Gift.SizeIds", new { kind = "gift", minAmount = 999, publishShiso = true });
        await RefusedAsync("MinAmount", Gift(null, [ghee]));
        await RefusedAsync("MinAmount", Gift(0m, [ghee]));
        await RefusedAsync("Gift", new { kind = "gift", percent = 10, minAmount = 999, gift = new { sizeIds = new[] { ghee } }, publishShiso = true });
        await RefusedAsync("AppliesTo", new { kind = "gift", minAmount = 999, gift = new { sizeIds = new[] { ghee } }, appliesTo = "only", productIds = new[] { await GroupOfAsync(ghee) }, publishShiso = true });
        Assert.Empty((await shop.Farm.Client.GetExpectingOkAsync(Coupons)).EnumerateArray());

        // The order they're in is the brand's.
        await SaveAsync(shop, Gift(999m, [honey, ghee, honey]));
        var saved = await SavedAsync(shop);
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, JsonValueKind.Null, JsonValueKind.Null, "all", 999m),
            (saved.GetProperty("code").ValueKind, saved.GetProperty("percent").ValueKind, saved.GetProperty("amount").ValueKind, saved.GetProperty("buyGet").ValueKind,
             saved.Text("appliesTo"), saved.GetProperty("minAmount").GetDecimal()));
        Assert.Equal([("Honey", "50 g", honey), ("A2 ghee", "100 g", ghee)], Gifts(saved));
        var seen = Assert.Single((await ListAsync(shop)).GetProperty("offers").EnumerateArray());
        Assert.Equal((FreeGift, 999m), (seen.Text("title"), seen.GetProperty("minAmount").GetDecimal()));
        Assert.Equal([honey, ghee], seen.GetProperty("gift").GetProperty("productIds").EnumerateArray().Select(p => p.GetGuid()));

        // A page from before offers existed can't change it, even when it has a code.
        foreach (var code in new[] { null, "SWEET" })
        {
            await PatchAsync(shop, Gift(999m, [honey, ghee], code: code));
            await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{Coupons}/{saved.Id()}", Code("TEN", 10), HttpStatusCode.Conflict);
        }

        Assert.Equal(2, Gifts(await SavedAsync(shop)).Count());

        // Leaving the gifts out keeps them, so one whose gifts were deleted can still be ended.
        await PatchAsync(shop, Gift(500m, null));
        Assert.Equal(["Honey", "A2 ghee"], Gifts(await SavedAsync(shop)).Select(g => g.Name));
        await IntegrationDatabase.ExecuteAsync("delete from public.products where id in (@a, @b)", ("a", ghee), ("b", honey));
        Assert.Equal((null, null), await GiftAsync(shop, Cart(shop, null, (await ProductAsync(shop, "Plain", 1000m), 1))));
        await PatchAsync(shop, Gift(500m, null, endsOn: Today.AddDays(-1)));
        Assert.Empty(Gifts(await SavedAsync(shop)));

        // Changing what kind it is leaves nothing behind, whichever way.
        var (pickle, _) = await PickleAndGheeAsync(shop);
        await PatchAsync(shop, Automatic("percent", 10m, only: pickle.Group));
        Assert.Equal((JsonValueKind.Null, 10), ((await SavedAsync(shop)).GetProperty("gift").ValueKind, (await SavedAsync(shop)).GetProperty("percent").GetInt32()));
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{Coupons}/{saved.Id()}", Gift(500m, null), HttpStatusCode.BadRequest);
        await PatchAsync(shop, Gift(500m, [pickle.Size]));
        saved = await SavedAsync(shop);
        Assert.Equal(("all", 0, JsonValueKind.Null), (saved.Text("appliesTo"), saved.GetProperty("products").GetArrayLength(), saved.GetProperty("percent").ValueKind));
        Assert.Equal(1L, await GivenAsync(shop));
    }

    [IntegrationFact]
    public async Task BuyAndGetCanGiveOneExactSize()
    {
        var shop = await ShopAsync("offer-size", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        var small = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.products (organization_id, group_id, name, sku, product_type, option1, size_order, unit_price, currency, tax_rate_percent, publish_shiso)
            select organization_id, group_id, 'Ghee, 100 g', 'ghee-100', 'other', '100 g', 1, 150, currency, 0, true from public.products where id = @id
            returning id
            """, ghee.Size);
        object GivesSize(params Guid[] sizes) => new
        {
            kind = "buy_get", buyGet = new { buyQuantity = 2, getQuantity = 1, percent = 100, getFrom = "other", getProductIds = Array.Empty<Guid>(), getSizeIds = sizes },
            appliesTo = "only", productIds = new[] { pickle.Group, ghee.Group }, publishShiso = true,
        };

        // Only the 100 g jar is free. The big one counts as something they buy.
        await SaveAsync(shop, GivesSize(small));
        Assert.Equal((ThirdFree, null, 150m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 2), (small, 1))));
        Assert.Equal((null, null, 0m, "0 1"), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 1), (ghee.Size, 1))));
        Assert.Equal((ThirdFree, null, 150m, null), await PriceAsync(shop, Cart(shop, null, (ghee.Size, 2), (small, 1))));
        Assert.Equal([small], Assert.Single((await ListAsync(shop)).GetProperty("offers").EnumerateArray())
            .GetProperty("buyGet").GetProperty("getProductIds").EnumerateArray().Select(p => p.GetGuid()));
        var given = Assert.Single((await SavedAsync(shop)).GetProperty("buyGet").GetProperty("getProducts").EnumerateArray());
        Assert.Equal((ghee.Group, "Ghee", small, "100 g"), (given.Id(), given.Text("name"), given.GetProperty("sizeId").GetGuid(), given.Text("size")));

        // A page that was open since before this would make every size free, so it has to be reloaded.
        var id = (await SavedAsync(shop)).Id();
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{Coupons}/{id}", Offer(2, 1, buys: pickle, gives: ghee), HttpStatusCode.Conflict);
        // Left out, they stay.
        await PatchAsync(shop, new { kind = "buy_get", buyGet = new { buyQuantity = 3, getQuantity = 1, percent = 100, getFrom = "other" }, publishShiso = true });
        Assert.Equal(small, (await SavedAsync(shop)).GetProperty("buyGet").GetProperty("getProducts")[0].GetProperty("sizeId").GetGuid());

        // It can be every size again. Then it gives everything that it says to buy, unless there's something else.
        object Every(params Guid[] buys) => new
        {
            kind = "buy_get", buyGet = new { buyQuantity = 2, getQuantity = 1, percent = 100, getFrom = "other", getProductIds = new[] { ghee.Group }, getSizeIds = Array.Empty<Guid>() },
            appliesTo = "only", productIds = buys, publishShiso = true,
        };
        await PatchAsync(shop, Every(pickle.Group));
        Assert.Equal(JsonValueKind.Null, (await SavedAsync(shop)).GetProperty("buyGet").GetProperty("getProducts")[0].GetProperty("sizeId").ValueKind);
        Assert.Equal((ThirdFree, null, 700m, null), await PriceAsync(shop, Cart(shop, null, (pickle.Size, 2), (ghee.Size, 1))));
        foreach (var body in new[] { Every(ghee.Group), new
        {
            kind = "buy_get", buyGet = new { buyQuantity = 2, getQuantity = 1, percent = 100, getFrom = "other", getSizeIds = new[] { small, ghee.Size } },
            appliesTo = "only", productIds = new[] { ghee.Group }, publishShiso = true,
        } })
        {
            var refused = await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{Coupons}/{id}", body, HttpStatusCode.BadRequest);
            Assert.True(refused.GetProperty("errors").TryGetProperty("BuyGet.GetProductIds", out _));
        }

        // What was refused changed nothing.
        Assert.Equal(pickle.Group, Assert.Single((await SavedAsync(shop)).GetProperty("products").EnumerateArray()).Id());
    }

    // Gifts ------------------------------------------------------------------------------------

    /// <summary>Ghee 100 g at 150 and honey 50 g at 80. Neither is in the app, because a brand can give away what it doesn't sell there.</summary>
    private static async Task<(Guid Ghee, Guid Honey)> GiftsAsync(Shop shop)
    {
        var (ghee, honey) = (await SizeAsync(shop.Farm, "A2 ghee", "100 g"), await SizeAsync(shop.Farm, "Honey", "50 g"));
        await IntegrationDatabase.ExecuteAsync(
            "update public.products set unit_price = case when id = @ghee then 150 else 80 end, publish_shiso = false where id in (@ghee, @honey)",
            ("ghee", ghee), ("honey", honey));
        return (ghee, honey);
    }

    private static object Gift(decimal? minAmount, Guid[]? sizes, string? code = null, int? maxUses = null, DateOnly? endsOn = null) => new
    {
        kind = "gift", code, minAmount, gift = new { sizeIds = sizes }, maxUses, endsOn, publishShiso = true,
    };

    private static object GiftCart(Shop shop, string? code, Guid? gift, bool noGift, Guid? key, params (Guid Size, int Quantity)[] lines) => new
    {
        scope = shop.Scope,
        organizationId = shop.Farm.OrganizationId,
        addressId = shop.AddressId,
        deliveryDate = Today.AddDays(1),
        couponCode = code,
        lines = lines.Select(l => new { productId = l.Size, quantity = l.Quantity }),
        method = "cod",
        clientRequestId = key ?? Guid.NewGuid(),
        giftProductId = gift,
        noGift,
    };

    /// <summary>The gift a basket gets, and what the next offer needs. Whatever it is, they pay for what they bought and for delivery.</summary>
    private static async Task<(Guid? Gift, string? Next)> GiftAsync(Shop shop, object cart)
    {
        var (_, _, off, next) = await PriceAsync(shop, cart);
        Assert.Equal(0m, off);
        return (GiftOf(await shop.Client.PostExpectingAsync(Quote, cart, HttpStatusCode.OK)), next);
    }

    private static Guid? GiftOf(JsonElement quote) =>
        quote.GetProperty("gift") is { ValueKind: JsonValueKind.Object } gift ? gift.GetProperty("productId").GetGuid() : null;

    private static IEnumerable<(string Name, string Size, Guid Id)> Gifts(JsonElement saved) => saved.GetProperty("gift").GetProperty("products")
        .EnumerateArray().Select(p => (p.Text("name"), p.Text("size"), p.GetProperty("sizeId").GetGuid()));
}
