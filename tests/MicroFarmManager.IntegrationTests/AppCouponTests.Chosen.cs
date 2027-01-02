using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Discounts only for chosen customers: by name, by a tag, or by a saved group.</summary>
public sealed partial class AppCouponTests
{
    private const string PanelCustomers = "/api/v1/customers";

    [IntegrationFact]
    public async Task ADiscountForOnePersonIsOnlyForThem()
    {
        var asha = await ShopAsync("chosen-person", "shiso");
        var ravi = await SecondCustomerAsync(asha);
        var (ashaId, _) = (await JoinBrandAsync(asha), await JoinBrandAsync(ravi));
        var (pickle, _) = await PickleAndGheeAsync(asha);
        await SaveAsync(asha, For("SORRY", 20, [Person(ashaId)], minAmount: 500m));
        await SaveAsync(asha, For(null, 5, [Person(ashaId)]));

        // 20% off two pickles at 300 is more than the 5% that comes off by itself.
        await AssertOffAsync(asha, "SORRY", pickle, 2, 120m);
        await AssertOffAsync(asha, null, pickle, 2, 30m);
        await AssertOffAsync(ravi, null, pickle, 2, 0m);
        // Said before anything about the basket, so nobody fills one for nothing.
        await AssertCouponError(ravi.Client, Quote, Cart(ravi, "SORRY", (pickle.Size, 1)), "eligibility");
        await AssertCouponError(ravi.Client, "/api/v1/app/checkout", Cart(ravi, "SORRY", (pickle.Size, 2)), "eligibility");
        await AssertCouponError(asha.Client, Quote, Cart(asha, "SORRY", (pickle.Size, 1)), "min_amount");

        // Only Asha sees them in the app.
        var hers = await ListAsync(asha);
        Assert.Equal(["SORRY"], Codes(hers));
        Assert.Equal("chosen", Assert.Single(hers.GetProperty("offers").EnumerateArray()).Text("customerEligibility"));
        var his = await ListAsync(ravi);
        Assert.Equal((0, 0), (his.GetProperty("coupons").GetArrayLength(), his.GetProperty("offers").GetArrayLength()));

        // Someone who never joined the brand isn't one of its customers.
        var stranger = await SecondCustomerAsync(asha);
        await AssertCouponError(stranger.Client, Quote, Cart(stranger, "SORRY", (pickle.Size, 2)), "eligibility");

        // It's saved on the order, and the archive takes it away.
        var placed = await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Cart(asha, "SORRY", (pickle.Size, 2)), HttpStatusCode.Created);
        Assert.Equal((120m, "SORRY"), (placed.GetProperty("discount").GetDecimal(), placed.Text("appliedCouponCode")));
        await asha.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{PanelCustomers}/{ashaId}", new { isActive = false }, HttpStatusCode.OK);
        await AssertCouponError(asha.Client, Quote, Cart(asha, "SORRY", (pickle.Size, 2)), "eligibility");
        Assert.True(Chosen(await CouponAsync(asha, "SORRY")).Single().GetProperty("isGone").GetBoolean());
    }

    [IntegrationFact]
    public async Task ATagAlwaysMeansWhoHasItNow()
    {
        var shop = await ShopAsync("chosen-tag", "shiso");
        var customer = await JoinBrandAsync(shop);
        var (pickle, _) = await PickleAndGheeAsync(shop);
        var someone = await AddCustomerAsync(shop, "Someone else");
        var tag = (await TagAsync(shop, someone, add: true, name: "VIP")).GetProperty("undo")[0].GetProperty("tagId").GetGuid();
        await SaveAsync(shop, For("VIP20", 20, [new { kind = "tag", id = tag }]));

        await AssertCouponError(shop.Client, Quote, Cart(shop, "VIP20", (pickle.Size, 1)), "eligibility");
        await TagAsync(shop, customer, add: true, tag);
        await AssertOffAsync(shop, "VIP20", pickle, 1, 60m);
        await TagAsync(shop, customer, add: false, tag);
        await AssertCouponError(shop.Client, Quote, Cart(shop, "VIP20", (pickle.Size, 1)), "eligibility");
        await TagAsync(shop, customer, add: true, tag);

        // A deleted tag is for nobody, never for everybody. Bringing it back brings the discount back.
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{PanelCustomers}/tags/{tag}", new { removed = true }, HttpStatusCode.NoContent);
        await AssertCouponError(shop.Client, Quote, Cart(shop, "VIP20", (pickle.Size, 1)), "eligibility");
        Assert.Equal(0, (await ListAsync(shop)).GetProperty("coupons").GetArrayLength());
        var gone = Assert.Single(Chosen(await SavedAsync(shop)));
        Assert.Equal(("tag", "VIP", true), (gone.Text("kind"), gone.Text("name"), gone.GetProperty("isGone").GetBoolean()));
        // The rest of it can still change, and it stays for the tag.
        await PatchAsync(shop, For("VIP20", 25, [new { kind = "tag", id = tag }]));
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{PanelCustomers}/tags/{tag}", new { removed = false }, HttpStatusCode.NoContent);
        await AssertOffAsync(shop, "VIP20", pickle, 1, 75m);
    }

    [IntegrationFact]
    public async Task ASavedGroupIsLookedAtWhenTheyShop()
    {
        var asha = await ShopAsync("chosen-group", "shiso");
        var ravi = await SecondCustomerAsync(asha);
        await JoinBrandAsync(asha);
        await JoinBrandAsync(ravi);
        var (pickle, ghee) = await PickleAndGheeAsync(asha);
        var buyers = await GroupAsync(asha, "Bought ghee", new { productIds = new[] { ghee.Group }, ordersFrom = 1 });
        var never = await GroupAsync(asha, "Never ordered", new { group = "never" });
        var top = await GroupAsync(asha, "Best customers", new { group = "top" });
        await SaveAsync(asha, For("GHEE10", 10, [buyers]));
        await SaveAsync(asha, For("FIRST", 10, [never]));
        await SaveAsync(asha, For("BEST", 10, [top]));
        await SaveAsync(asha, For("EITHER", 10, [buyers, never]));

        Assert.Equal(["EITHER", "FIRST"], Codes(await ListAsync(asha)));
        await AssertCouponError(asha.Client, Quote, Cart(asha, "GHEE10", (pickle.Size, 1)), "eligibility");

        // Ravi buys pickle and Asha buys more, with ghee. Both are paid for.
        await ravi.Client.PostExpectingAsync("/api/v1/app/checkout", Cart(ravi, null, (pickle.Size, 1)), HttpStatusCode.Created);
        await asha.Client.PostExpectingAsync("/api/v1/app/checkout", Cart(asha, null, (ghee.Size, 1)), HttpStatusCode.Created);
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set payment_status = 'paid' where organization_id = @id", ("id", asha.Farm.OrganizationId));
        Assert.Equal(["BEST", "EITHER", "GHEE10"], Codes(await ListAsync(asha)));
        Assert.Equal(0, (await ListAsync(ravi)).GetProperty("coupons").GetArrayLength());
        await AssertOffAsync(asha, "BEST", pickle, 1, 30m);
        await AssertCouponError(ravi.Client, Quote, Cart(ravi, "BEST", (pickle.Size, 1)), "eligibility");
        await AssertCouponError(ravi.Client, Quote, Cart(ravi, "GHEE10", (pickle.Size, 1)), "eligibility");

        // Other filters for the group count from the next basket, and a deleted group is for nobody.
        var saved = $"{PanelCustomers}/groups/{((dynamic)buyers).id}";
        await asha.Farm.Client.SendExpectingAsync(HttpMethod.Patch, saved, new { filters = new { ordersFrom = 1 } }, HttpStatusCode.NoContent);
        await AssertOffAsync(ravi, "GHEE10", pickle, 1, 30m);
        await asha.Farm.Client.SendExpectingAsync(HttpMethod.Patch, saved, new { removed = true }, HttpStatusCode.NoContent);
        await AssertCouponError(asha.Client, Quote, Cart(asha, "GHEE10", (pickle.Size, 1)), "eligibility");
        Assert.Equal(["BEST"], Codes(await ListAsync(asha)));
    }

    [IntegrationFact]
    public async Task ChosenCustomersAreCheckedWhenItsSaved()
    {
        var shop = await ShopAsync("chosen-saving", "shiso");
        var other = await factory.CreateBrandAsync("chosen-saving-other");
        var (asha, again) = (await AddCustomerAsync(shop, "Asha Rao"), await AddCustomerAsync(shop, "Asha R"));
        var theirs = await other.CreateCustomerAsync();
        var login = await JoinBrandAsync(shop);

        // Nobody, someone who isn't there and another brand's customer are refused, and nothing is saved.
        foreach (var refused in new object?[] { null, Array.Empty<object>(), new[] { Person(Guid.NewGuid()) }, new[] { Person(asha), Person(theirs) }, new[] { new { kind = "city", id = asha } } })
        {
            await shop.Farm.Client.PostExpectingAsync(Coupons, For("SORRY", 20, (object[]?)refused), HttpStatusCode.BadRequest);
        }

        Assert.Equal(0, (await shop.Farm.Client.GetExpectingOkAsync(Coupons)).GetArrayLength());

        // The same person twice is saved once. Joining two records keeps the discount, for the login of the one that is kept.
        await SaveAsync(shop, For("SORRY", 20, [Person(again), Person(again)]));
        Assert.Equal(["Asha R"], Chosen(await SavedAsync(shop)).Select(c => c.Text("name")));
        await shop.Farm.Client.PostExpectingAsync($"{PanelCustomers}/{login}/join", new { otherId = again }, HttpStatusCode.OK);
        await AssertOffAsync(shop, "SORRY", (shop.ProductId, default), 1, 20m);

        // A page that doesn't know about them leaves them as they are, and so does ending it.
        await PatchAsync(shop, For("SORRY", 25, null));
        Assert.Equal([login], Chosen(await SavedAsync(shop)).Select(c => c.Id()));

        // Someone who can't see customers can see the discount, but not who it's for.
        using var looks = await factory.MemberAsync(shop.Farm, "catalog", "edit");
        var hidden = Assert.Single(Chosen(Assert.Single((await looks.GetExpectingOkAsync(Coupons)).EnumerateArray())));
        Assert.Equal((login, JsonValueKind.Null), (hidden.Id(), hidden.GetProperty("name").ValueKind));

        // For everyone again. Its history says who was chosen without keeping anyone's name.
        var tag = (await TagAsync(shop, asha, add: true, name: "VIP")).GetProperty("undo")[0].GetProperty("tagId").GetGuid();
        var id = (await SavedAsync(shop)).Id();
        await PatchAsync(shop, For("SORRY", 25, [Person(login), new { kind = "tag", id = tag }]));
        await PatchAsync(shop, For("SORRY", 25, null, eligibility: "all"));
        Assert.Empty(Chosen(await SavedAsync(shop)));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.storefront_coupon_customers where organization_id = @id", shop.Farm.OrganizationId));
        var changes = await ChangesAsync(shop, id);
        Assert.Equal(["", "person , tag VIP", "person ", "person "], changes.Select(c => Who(c.GetProperty("after"))));
        Assert.Equal("person , tag VIP", Who(changes[0].GetProperty("before")));

        static string Who(JsonElement rules) => string.Join(", ", Chosen(rules).Select(c => $"{c.Text("kind")} {c.GetProperty("name").GetString()}").Order());
    }

    /// <summary>The login's customer at this brand, as opening the brand in the app makes it.</summary>
    private static Task<Guid> JoinBrandAsync(Shop shop) => IntegrationDatabase.ScalarAsync<Guid>($"""
        select private.ensure_app_farm_customer((select user_id from public.app_customer_addresses where id = '{shop.AddressId}'), @id)
        """, shop.Farm.OrganizationId);

    private static async Task<Guid> AddCustomerAsync(Shop shop, string name) => await IntegrationDatabase.ScalarAsync<Guid>($"""
        insert into public.customers (organization_id, name, currency, customer_type, delivery_address_line1, delivery_city, delivery_postal_code, delivery_country)
        values (@id, '{name}', 'INR', 'direct_consumer', '', '', '', 'IN') returning id
        """, shop.Farm.OrganizationId);

    private static Task<JsonElement> TagAsync(Shop shop, Guid customer, bool add, Guid? tag = null, string? name = null) => shop.Farm.Client.PostExpectingAsync(
        $"{PanelCustomers}/tags/changes", new { changes = new[] { new { tagId = tag, name, customerIds = new[] { customer }, add } } }, HttpStatusCode.OK);

    private static async Task<object> GroupAsync(Shop shop, string name, object filters) => new
    {
        kind = "group",
        id = (await shop.Farm.Client.PostExpectingAsync($"{PanelCustomers}/groups", new { name, filters }, HttpStatusCode.Created)).Id(),
    };

    private static object Person(Guid id) => new { kind = "person", id };

    private static object For(string? code, int percent, object[]? chosen, decimal? minAmount = null, string eligibility = "chosen") => new
    {
        kind = "percent", code, percent, minAmount, customerEligibility = eligibility, chosenCustomers = chosen, publishShiso = true, publishBranded = false,
    };

    private static async Task<JsonElement> CouponAsync(Shop shop, string code) =>
        (await shop.Farm.Client.GetExpectingOkAsync(Coupons)).EnumerateArray().Single(c => c.GetProperty("code").GetString() == code);

    private static IEnumerable<JsonElement> Chosen(JsonElement coupon) => coupon.GetProperty("chosenCustomers").EnumerateArray();

    private static async Task AssertOffAsync(Shop shop, string? code, (Guid Size, Guid Group) item, int quantity, decimal off) => Assert.Equal(
        off, (await shop.Client.PostExpectingAsync(Quote, Cart(shop, code, (item.Size, quantity)), HttpStatusCode.OK)).GetProperty("discount").GetDecimal());
}
