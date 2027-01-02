using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Finding the right customers: filters, the groups a brand saves from them, and tags.</summary>
[Collection(ApiCollection.Name)]
public sealed class CustomerGroupTests(ApiFactory factory)
{
    private const string Customers = "/api/v1/customers";
    private const string List = $"{Customers}/list";
    private const string Groups = $"{Customers}/groups";
    private const string Tags = $"{Customers}/tags";
    private const string Orders = "/api/v1/orders";

    [IntegrationFact]
    public async Task FiltersFindWhoMatchesAllOfThem()
    {
        var brand = await factory.CreateBrandAsync("customer-filters");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var millet = await SizeAsync(brand, "Millet mix", null);
        var asha = await AddAsync(brand, "Asha", "9845012345", "Hyderabad", "500 081", "shop");
        var bala = await AddAsync(brand, "Bala", "9845067890", "Secunderabad", "500003");
        var chitra = await AddAsync(brand, "Chitra", null, "Pune", "411001");
        var devi = await AddAsync(brand, "Devi", "9845011111", "New Hyderabad", "560001");
        await PlaceAsync(brand, asha, honey, 2, 0);
        await PlaceAsync(brand, asha, millet, 1, 10);
        await PlaceAsync(brand, bala, millet, 5, 31);
        // One that was cancelled isn't bought, spent or ordered.
        await brand.Client.PostExpectingAsync($"{Orders}/{await PlaceAsync(brand, chitra, honey, 9, 0, "later")}/cancel", new { reason = "Closed" }, HttpStatusCode.OK);
        var (honeyGroup, milletGroup) = (await GroupOfAsync(honey), await GroupOfAsync(millet));
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Customers}/{devi}/offers", new { agreed = false }, HttpStatusCode.OK);

        foreach (var (query, found) in new (string, Guid[])[]
        {
            ("spentFrom=300", [asha, bala]),
            ("spentFrom=300.01", [bala]),
            ("spentTo=300", [asha, chitra, devi]),
            ("spentFrom=1&spentTo=499.99", [asha]),
            ("spentFrom=500&spentTo=100", []),
            ("ordersFrom=1", [asha, bala]),
            ("ordersFrom=2", [asha]),
            ("ordersTo=0", [chitra, devi]),
            ("orderedWithin=30", [asha]),
            ("orderedWithin=31", [asha, bala]),
            ("notOrderedFor=30", [bala]),
            ("notOrderedFor=31", []),
            ($"productIds={honeyGroup}", [asha]),
            ($"productIds={honeyGroup}&productIds={milletGroup}", [asha, bala]),
            ($"productIds={honeyGroup}&ordersFrom=3", []),
            ("place=hyderabad", [asha, devi]),
            ("place=500", [asha, bala]),
            ("place=500081", [asha]),
            ("place=50 00 03, pune,", [bala, chitra]),
            ("place=%25", []),
            ("place=,%20,", [asha, bala, chitra, devi]),
            ("offers=yes", [asha]),
            ("offers=no", [devi]),
            ("offers=not_asked", [bala, chitra]),
            ("source=staff&place=pune", [chitra]),
            ("q=98450&spentFrom=400", [bala]),
            ("group=new&offers=yes", [asha]),
        })
        {
            var got = await IdsAsync(brand, query);
            Assert.True(found.SequenceEqual(got), query);
        }

        var named = await brand.Client.GetExpectingOkAsync($"{List}?productIds={milletGroup}&productIds={honeyGroup}");
        Assert.Equal(["Forest honey", "Millet mix"], named.GetProperty("products").EnumerateArray().Select(p => p.Text("name")));
        // The boxes above the list say how many there are, whatever it's narrowed by.
        Assert.Equal(4, named.GetProperty("counts").GetProperty("all").GetInt32());

        foreach (var bad in new[]
        {
            "spentFrom=-1", "spentFrom=lots", "spentTo=1000000000", "ordersFrom=-1", "orderedWithin=0", "notOrderedFor=3651", "offers=maybe",
            "productIds=honey", $"place={new string('a', 201)}", string.Join('&', Enumerable.Range(0, 101).Select(_ => $"tagIds={Guid.NewGuid()}")),
        })
        {
            await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{List}?{bad}", null, HttpStatusCode.BadRequest);
        }

        // The file holds the same people.
        var file = await brand.Client.PostExpectingAsync(
            $"{Customers}/downloads", new { which = "shown", fileType = "csv", filters = new { place = "500", ordersFrom = 1, productIds = new[] { milletGroup } } }, HttpStatusCode.OK);
        Assert.Equal(["Asha", "Bala"], file.GetProperty("items").EnumerateArray().Select(c => c.Text("name")));
        await brand.Client.PostExpectingAsync(
            $"{Customers}/downloads", new { which = "shown", fileType = "csv", filters = new { offers = "maybe" } }, HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task TheReadyGroupsCountTheRightPeople()
    {
        var brand = await factory.CreateBrandAsync("customer-ready");
        var honey = await SizeAsync(brand, "Forest honey", null);
        // Eleven people who bought, so a tenth of them is two.
        var buyers = new List<Guid>();
        for (var n = 1; n <= 11; n++)
        {
            buyers.Add(await AddAsync(brand, $"Buyer {n:00}", null));
            await PlaceAsync(brand, buyers[^1], honey, n, 0);
        }

        var quiet = await AddAsync(brand, "Quiet", "9845012345", offers: "shop");
        var moved = await AddAsync(brand, "Moved", "9845067890");
        var gone = await AddAsync(brand, "Gone", "9845011111", offers: "shop");
        // Moved bought in another shop before, says the file they came in with.
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.customer_history (organization_id, customer_id, kind, past_orders, past_spent) values (@org, @id, 'past_orders', 4, 900)",
            ("org", brand.OrganizationId), ("id", moved));
        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{Customers}/{gone}", null, HttpStatusCode.NoContent);

        Assert.Equal([quiet], await IdsAsync(brand, "group=never"));
        Assert.Equal([buyers[9], buyers[10]], await IdsAsync(brand, "group=top"));
        Assert.Equal([quiet], await IdsAsync(brand, "group=agreed"));
        var ready = (await brand.Client.GetExpectingOkAsync(Groups)).GetProperty("ready");
        foreach (var group in ready.EnumerateObject())
        {
            Assert.Equal(Count(await brand.Client.GetExpectingOkAsync($"{List}?group={group.Name}"), "total"), group.Value.GetInt32());
        }

        Assert.Equal((13, 11, 1, 2, 1, 1), (Count(ready, "all"), Count(ready, "new"), Count(ready, "never"), Count(ready, "top"), Count(ready, "agreed"), Count(ready, "archived")));
    }

    [IntegrationFact]
    public async Task ASavedGroupKeepsItselfUpToDate()
    {
        var brand = await factory.CreateBrandAsync("customer-saved");
        var honey = await SizeAsync(brand, "Forest honey", null);
        var asha = await AddAsync(brand, "Asha", "9845012345", "Hyderabad");
        var bala = await AddAsync(brand, "Bala", "9845067890", "Hyderabad");
        await PlaceAsync(brand, asha, honey, 5, 0);

        var saved = await SaveAsync(brand, " Big  spenders ", new { spentFrom = 500, place = "hyderabad", group = "all" });
        Assert.Equal("Big spenders", saved.Text("name"));
        var quiet = (await SaveAsync(brand, "అరుదుగా కొనేవారు", new { notOrderedFor = 45 })).Id();
        var found = Assert.Single(await SavedAsync(brand), g => g.Id() == saved.Id());
        Assert.Equal((1, 500m, "hyderabad"), (Count(found, "customers"), found.GetProperty("filters").GetProperty("spentFrom").GetDecimal(), found.GetProperty("filters").Text("place")));
        Assert.Equal(JsonValueKind.Null, found.GetProperty("filters").GetProperty("group").ValueKind);
        await PlaceAsync(brand, bala, honey, 6, 0);
        Assert.Equal(2, Count((await SavedAsync(brand)).Single(g => g.Id() == saved.Id()), "customers"));

        // One name once, however it's typed, and a group needs a filter.
        Assert.Equal("name_taken", (await SaveAsync(brand, "BIG SPENDERS", new { spentFrom = 1 }, HttpStatusCode.Conflict)).Text("code"));
        await SaveAsync(brand, "Everyone", new { }, HttpStatusCode.BadRequest);
        await SaveAsync(brand, "Everyone", new { group = "all", q = " ", place = ",", tagIds = Array.Empty<Guid>() }, HttpStatusCode.BadRequest);
        await SaveAsync(brand, "Old ones", new { group = "archived" }, HttpStatusCode.BadRequest);
        await SaveAsync(brand, " ", new { spentFrom = 1 }, HttpStatusCode.BadRequest);
        await SaveAsync(brand, new string('a', 61), new { spentFrom = 1 }, HttpStatusCode.BadRequest);
        await SaveAsync(brand, "Lucky", new { spentFrom = -1 }, HttpStatusCode.BadRequest);

        var url = $"{Groups}/{saved.Id()}";
        await PatchAsync(brand, url, new { filters = new { spentFrom = 600 } });
        await PatchAsync(brand, url, new { name = "Best buyers" });
        found = (await SavedAsync(brand)).Single(g => g.Id() == saved.Id());
        Assert.Equal(("Best buyers", 1, JsonValueKind.Null), (found.Text("name"), Count(found, "customers"), found.GetProperty("filters").GetProperty("place").ValueKind));
        await PatchAsync(brand, url, new { filters = new { } }, HttpStatusCode.BadRequest);
        await PatchAsync(brand, $"{Groups}/{quiet}", new { name = "best BUYERS" }, HttpStatusCode.Conflict);

        // Deleted, its name taken by another one, and back once the name is free.
        await PatchAsync(brand, url, new { removed = true });
        Assert.DoesNotContain(await SavedAsync(brand), g => g.Id() == saved.Id());
        var second = (await SaveAsync(brand, "Best buyers", new { ordersFrom = 9 })).Id();
        await PatchAsync(brand, url, new { removed = false }, HttpStatusCode.Conflict);
        await PatchAsync(brand, $"{Groups}/{second}", new { removed = true });
        await PatchAsync(brand, url, new { removed = false });
        Assert.Equal(["Best buyers", "అరుదుగా కొనేవారు"], (await SavedAsync(brand)).Select(g => g.Text("name")));
        await PatchAsync(brand, $"{Groups}/{Guid.NewGuid()}", new { name = "Nobody" }, HttpStatusCode.NotFound);

        var other = await factory.CreateBrandAsync("customer-saved-b");
        Assert.Empty(await SavedAsync(other));
        await PatchAsync(other, url, new { removed = true }, HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task TagsGoOnSeveralPeopleAtOnceAndComeOffAgain()
    {
        var brand = await factory.CreateBrandAsync("customer-tags");
        var asha = await AddAsync(brand, "Asha", "9845012345");
        var bala = await AddAsync(brand, "Bala", "9845067890");
        var chitra = await AddAsync(brand, "Chitra", null);

        await TagAsync(brand, new { name = "VIP", customerIds = new[] { asha }, add = true });
        var vip = Assert.Single(await TagsAsync(brand)).Id();
        // The same tag in small letters, and only Bala is new to it.
        var both = await TagAsync(brand, new { name = " vip ", customerIds = new[] { asha, bala, bala }, add = true }, new { name = "Wholesale", customerIds = new[] { bala }, add = true });
        Assert.Equal(1, Count(both, "customers"));
        Assert.Equal([("VIP", 2), ("Wholesale", 1)], (await TagsAsync(brand)).Select(t => (t.Text("name"), Count(t, "customers"))));
        Assert.Equal([asha, bala], await IdsAsync(brand, $"tagIds={vip}"));
        Assert.Equal(["VIP", "Wholesale"], Named((await ListAsync(brand, "q=bala")).GetProperty("items")[0]));
        Assert.Equal(["VIP", "Wholesale"], Named(await brand.Client.GetExpectingOkAsync($"{Customers}/{bala}/page")));
        Assert.Empty(Named(await brand.Client.GetExpectingOkAsync($"{Customers}/{chitra}/page")));
        var file = await brand.Client.PostExpectingAsync($"{Customers}/downloads", new { which = "picked", fileType = "csv", customerIds = new[] { bala } }, HttpStatusCode.OK);
        Assert.Equal(["VIP", "Wholesale"], file.GetProperty("items")[0].GetProperty("tags").EnumerateArray().Select(t => t.GetString()));

        // Undo puts back just what changed: Asha had VIP before. A tag nobody has isn't listed.
        await TagAsync(brand, [.. both.GetProperty("undo").EnumerateArray().Select(c => (object)c)]);
        Assert.Equal([("VIP", 1)], (await TagsAsync(brand)).Select(t => (t.Text("name"), Count(t, "customers"))));
        var off = await TagAsync(brand, new { tagId = vip, customerIds = new[] { asha, chitra }, add = false });
        Assert.Equal(1, Count(off, "customers"));
        Assert.Empty(await TagsAsync(brand));
        await TagAsync(brand, [.. off.GetProperty("undo").EnumerateArray().Select(c => (object)c)]);
        Assert.Equal([asha], await IdsAsync(brand, $"tagIds={vip}"));

        // Renamed, then taken off everyone, unless a group needs it.
        await PatchAsync(brand, $"{Tags}/{vip}", new { name = "Regular" });
        await TagAsync(brand, new { name = "Wholesale", customerIds = new[] { chitra }, add = true });
        await PatchAsync(brand, $"{Tags}/{vip}", new { name = "WHOLESALE" }, HttpStatusCode.Conflict);
        var group = (await SaveAsync(brand, "Regulars", new { tagIds = new[] { vip } })).Id();
        Assert.Contains("Regulars", (await PatchAsync(brand, $"{Tags}/{vip}", new { removed = true }, HttpStatusCode.Conflict)).Text("detail"));
        await PatchAsync(brand, $"{Groups}/{group}", new { removed = true });
        await PatchAsync(brand, $"{Tags}/{vip}", new { removed = true });
        Assert.Equal(["Wholesale"], (await TagsAsync(brand)).Select(t => t.Text("name")));
        Assert.Empty(await IdsAsync(brand, $"tagIds={vip}"));
        Assert.Empty(Named(await brand.Client.GetExpectingOkAsync($"{Customers}/{asha}/page")));
        await TagAsync(brand, HttpStatusCode.NotFound, new { tagId = vip, customerIds = new[] { asha }, add = true });
        await PatchAsync(brand, $"{Tags}/{vip}", new { removed = false });
        Assert.Equal([asha], await IdsAsync(brand, $"tagIds={vip}"));

        // Someone in the archive keeps their tags and isn't counted.
        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"{Customers}/{asha}", null, HttpStatusCode.NoContent);
        Assert.Equal([("Regular", 0), ("Wholesale", 1)], (await TagsAsync(brand)).Select(t => (t.Text("name"), Count(t, "customers"))));

        foreach (var bad in new object[]
        {
            new { name = "", customerIds = new[] { bala }, add = true }, new { name = new string('a', 41), customerIds = new[] { bala }, add = true },
            new { name = "VIP", customerIds = Array.Empty<Guid>(), add = true }, new { name = "VIP", add = true },
            new { name = "VIP", customerIds = Enumerable.Range(0, 1001).Select(_ => Guid.NewGuid()), add = true },
        })
        {
            await TagAsync(brand, HttpStatusCode.BadRequest, bad);
        }

        await brand.Client.PostExpectingAsync($"{Tags}/changes", new { changes = Array.Empty<object>() }, HttpStatusCode.BadRequest);

        // Joining keeps the tags of both, and an old page's tag follows.
        await brand.Client.PostExpectingAsync($"{Customers}/{bala}/join", new { otherId = chitra, take = Array.Empty<string>() }, HttpStatusCode.OK);
        Assert.Equal(["Wholesale"], Named(await brand.Client.GetExpectingOkAsync($"{Customers}/{bala}/page")));
        var late = await TagAsync(brand, new { tagId = vip, customerIds = new[] { chitra }, add = true });
        Assert.Equal(bala, late.GetProperty("undo")[0].GetProperty("customerIds")[0].GetGuid());
        Assert.Equal(["Regular", "Wholesale"], Named(await brand.Client.GetExpectingOkAsync($"{Customers}/{bala}/page")));
    }

    [IntegrationFact]
    public async Task EachBrandAndPersonOnlyReachesTheirOwn()
    {
        var brand = await factory.CreateBrandAsync("customer-group-access");
        var honey = await SizeAsync(brand, "Forest honey", null);
        var asha = await AddAsync(brand, "Asha", "9845012345", "Hyderabad", offers: "shop");
        await PlaceAsync(brand, asha, honey, 2, 0);
        await TagAsync(brand, new { name = "VIP", customerIds = new[] { asha }, add = true });
        var vip = (await TagsAsync(brand)).Single().Id();
        await SaveAsync(brand, "Spenders", new { spentFrom = 100 });
        await SaveAsync(brand, "In Hyderabad", new { place = "Hyderabad" });

        var other = await factory.CreateBrandAsync("customer-group-access-b");
        var theirs = await AddAsync(other, "Theirs", "9845012345");
        Assert.Equal(0, Count(await TagAsync(other, new { name = "VIP", customerIds = new[] { asha }, add = true }), "customers"));
        await TagAsync(other, HttpStatusCode.NotFound, new { tagId = vip, customerIds = new[] { theirs }, add = true });
        await PatchAsync(other, $"{Tags}/{vip}", new { removed = true }, HttpStatusCode.NotFound);
        Assert.Empty(await IdsAsync(other, $"tagIds={vip}"));
        Assert.Empty(await IdsAsync(other, $"productIds={await GroupOfAsync(honey)}"));
        Assert.Equal(0, (await ListAsync(other, $"productIds={await GroupOfAsync(honey)}")).GetProperty("products").GetArrayLength());
        Assert.Empty(await TagsAsync(other));
        Assert.Equal(["VIP"], Named(await brand.Client.GetExpectingOkAsync($"{Customers}/{asha}/page")));

        // Without Orders, nothing says who ordered, what or for how much.
        using var viewer = await factory.MemberAsync(brand, "customers", "view");
        var seen = await viewer.GetExpectingOkAsync(Groups);
        Assert.Equal(["agreed", "all", "archived"], seen.GetProperty("ready").EnumerateObject().Select(g => g.Name).Order());
        Assert.Equal(["In Hyderabad"], seen.GetProperty("saved").EnumerateArray().Select(g => g.Text("name")));
        Assert.Equal(["VIP"], seen.GetProperty("tags").EnumerateArray().Select(t => t.Text("name")));
        foreach (var query in new[]
        {
            "group=never", "group=top", "group=repeat", "spentFrom=1", "spentTo=9000", "ordersFrom=1", "ordersTo=5", "orderedWithin=30", "notOrderedFor=1",
            "source=staff", $"productIds={await GroupOfAsync(honey)}",
        })
        {
            Assert.True(Count(await viewer.GetExpectingOkAsync($"{List}?{query}"), "total") == 0, query);
        }

        Assert.Equal(1, Count(await viewer.GetExpectingOkAsync($"{List}?tagIds={vip}&place=hyd&offers=yes"), "total"));
        await viewer.PostExpectingAsync(Groups, new { name = "Mine", filters = new { place = "Pune" } }, HttpStatusCode.Forbidden);
        await viewer.PostExpectingAsync($"{Tags}/changes", new { changes = new[] { new { name = "Mine", customerIds = new[] { asha }, add = true } } }, HttpStatusCode.Forbidden);
        await viewer.SendExpectingAsync(HttpMethod.Patch, $"{Tags}/{vip}", new { removed = true }, HttpStatusCode.Forbidden);

        using var packer = await factory.MemberAsync(brand, "inventory", "view");
        await packer.SendExpectingAsync(HttpMethod.Get, Groups, null, HttpStatusCode.Forbidden);
    }

    private static async Task<Guid> AddAsync(
        TestFarm brand, string name, string? phone, string city = "", string postalCode = "", string? offers = null) =>
        (await brand.Client.PostExpectingAsync(Customers, new
        {
            name, phone, customerType = "direct_consumer", currency = "INR", deliveryCountry = "IN", deliveryCity = city, deliveryPostalCode = postalCode, offersAgreed = offers,
        }, HttpStatusCode.Created)).Id();

    /// <summary>An order of ₹100 each that was paid for, this many days ago.</summary>
    private static async Task<Guid> PlaceAsync(TestFarm brand, Guid customerId, Guid productId, int quantity, int daysAgo, string method = "by_hand")
    {
        var order = (await brand.Client.PostExpectingAsync(Orders, new
        {
            customerId,
            status = "confirmed",
            targetDeliveryDate = Today.AddDays(1),
            paymentMethod = method,
            paidBy = method == "by_hand" ? "upi" : null,
            lines = new[] { new { productId, quantityOrdered = quantity } },
        }, HttpStatusCode.Created)).Id();
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set order_date = @day, target_delivery_date = @day where id = @id", ("day", Today.AddDays(-daysAgo)), ("id", order));
        return order;
    }

    private static Task<Guid> GroupOfAsync(Guid productId) =>
        IntegrationDatabase.ScalarAsync<Guid>("select group_id from public.products where id = @id", ("id", productId));

    private static Task<JsonElement> ListAsync(TestFarm brand, string query) => brand.Client.GetExpectingOkAsync($"{List}?{query}");

    private static async Task<Guid[]> IdsAsync(TestFarm brand, string query) =>
        [.. (await ListAsync(brand, $"sort=name&{query}")).GetProperty("items").EnumerateArray().Select(c => c.Id())];

    private static async Task<JsonElement[]> SavedAsync(TestFarm brand) => [.. (await brand.Client.GetExpectingOkAsync(Groups)).GetProperty("saved").EnumerateArray()];

    private static async Task<JsonElement[]> TagsAsync(TestFarm brand) => [.. (await brand.Client.GetExpectingOkAsync(Groups)).GetProperty("tags").EnumerateArray()];

    private static Task<JsonElement> SaveAsync(TestFarm brand, string name, object filters, HttpStatusCode expected = HttpStatusCode.Created) =>
        brand.Client.PostExpectingAsync(Groups, new { name, filters }, expected);

    private static Task<JsonElement> PatchAsync(TestFarm brand, string url, object body, HttpStatusCode expected = HttpStatusCode.NoContent) =>
        brand.Client.SendExpectingAsync(HttpMethod.Patch, url, body, expected);

    private static Task<JsonElement> TagAsync(TestFarm brand, params object[] changes) => TagAsync(brand, HttpStatusCode.OK, changes);

    private static Task<JsonElement> TagAsync(TestFarm brand, HttpStatusCode expected, params object[] changes) =>
        brand.Client.PostExpectingAsync($"{Tags}/changes", new { changes }, expected);

    private static string[] Named(JsonElement customer) => [.. customer.GetProperty("tags").EnumerateArray().Select(t => t.Text("name"))];

    private static int Count(JsonElement of, string name) => of.GetProperty(name).GetInt32();
}
