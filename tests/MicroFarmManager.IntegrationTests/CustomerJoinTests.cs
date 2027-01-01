using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>One person saved twice: finding them, saying they're two people, and joining them.</summary>
[Collection(ApiCollection.Name)]
public sealed class CustomerJoinTests(ApiFactory factory)
{
    private const string Customers = "/api/v1/customers";
    private const string Twins = $"{Customers}/twins";

    [IntegrationFact]
    public async Task PeopleWhoMayBeHereTwiceAreShownUntilSomeoneSaysOtherwise()
    {
        var brand = await factory.CreateBrandAsync("twins");
        var honey = await SizeAsync(brand, "Forest honey", null);
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync(Twins)).GetProperty("total").GetInt32());
        var asha = await AddAsync(brand, "Asha Rao", "+919848012345", null, "Hyderabad");
        var ashaAgain = await AddAsync(brand, "Asha", "98480 12345", "asha@example.com", null);
        var bala = await AddAsync(brand, "Bala", null, "bala@example.com", null);
        var balaAgain = await AddAsync(brand, "Bala K", "9000011111", "BALA@example.com", null);
        await AddAsync(brand, "Chitra", "9000022222", null, null);
        await OrderAsync(brand, ashaAgain, (honey, 2));

        var list = await brand.Client.GetExpectingOkAsync(Twins);
        Assert.Equal((2, 2), (list.GetProperty("total").GetInt32(), list.GetProperty("items").GetArrayLength()));
        var first = list.GetProperty("items")[0];
        // The one who ordered is the one to keep.
        Assert.Equal((ashaAgain, asha, true, false), Pair(first));
        Assert.Equal((1, "Asha", "Hyderabad"), (
            first.GetProperty("keep").GetProperty("orders").GetInt32(), first.GetProperty("keep").Text("name"), first.GetProperty("other").Text("city")));
        Assert.Equal((bala, balaAgain, false, true), Pair(list.GetProperty("items")[1]));
        var counted = await brand.Client.GetExpectingOkAsync($"{Twins}?limit=0");
        Assert.Equal((2, 0), (counted.GetProperty("total").GetInt32(), counted.GetProperty("items").GetArrayLength()));
        Assert.Equal((bala, balaAgain, false, true), Pair((await brand.Client.GetExpectingOkAsync($"{Twins}?offset=1&limit=1")).GetProperty("items")[0]));

        await ApartAsync(brand, asha, ashaAgain, true, HttpStatusCode.NoContent);
        Assert.Equal((bala, balaAgain, false, true), Pair(Assert.Single((await brand.Client.GetExpectingOkAsync(Twins)).GetProperty("items").EnumerateArray())));
        await ApartAsync(brand, ashaAgain, asha, false, HttpStatusCode.NoContent);
        Assert.Equal(2, (await brand.Client.GetExpectingOkAsync(Twins)).GetProperty("total").GetInt32());

        // Any two can be put side by side.
        var beside = await brand.Client.GetExpectingOkAsync($"{Customers}/{bala}/beside/{asha}");
        Assert.Equal((bala, asha), (beside.GetProperty("keep").Id(), beside.GetProperty("other").Id()));

        var other = await factory.CreateBrandAsync("twins-b");
        Assert.Equal(0, (await other.Client.GetExpectingOkAsync(Twins)).GetProperty("total").GetInt32());
        await ApartAsync(other, asha, ashaAgain, true, HttpStatusCode.NotFound);
        await other.Client.SendExpectingAsync(HttpMethod.Get, $"{Customers}/{asha}/beside/{bala}", null, HttpStatusCode.NotFound);
        await other.Client.PostExpectingAsync($"{Customers}/{asha}/join", new { otherId = ashaAgain }, HttpStatusCode.NotFound);

        using var viewer = await factory.MemberAsync(brand, "customers", "view");
        await viewer.SendExpectingAsync(HttpMethod.Get, Twins, null, HttpStatusCode.Forbidden);
        await viewer.PostExpectingAsync($"{Customers}/{asha}/join", new { otherId = ashaAgain }, HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task JoiningKeepsEverythingOnOneRecord()
    {
        var brand = await factory.CreateBrandAsync("join");
        var honey = await SizeAsync(brand, "Forest honey", null);
        var keep = await AddAsync(brand, "Asha", "9848012345", null, null);
        var other = await AddAsync(brand, "Asha Rao", "9848012345", "asha@example.com", "Hyderabad");
        await OrderAsync(brand, keep, (honey, 1));
        var theirs = (await OrderAsync(brand, other, (honey, 2))).Id();
        await brand.Client.PostExpectingAsync($"{Customers}/{other}/notes", new { body = "Likes it cold" }, HttpStatusCode.Created);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Customers}/{keep}/offers", new { agreed = true, how = "shop" }, HttpStatusCode.OK);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Customers}/{other}/offers", new { agreed = false }, HttpStatusCode.OK);

        await brand.Client.PostExpectingAsync($"{Customers}/{keep}/join", new { otherId = keep }, HttpStatusCode.BadRequest);
        await brand.Client.PostExpectingAsync($"{Customers}/{keep}/join", new { otherId = other, take = new[] { "shoes" } }, HttpStatusCode.BadRequest);
        Assert.Equal(keep, (await brand.Client.PostExpectingAsync(
            $"{Customers}/{keep}/join", new { otherId = other, take = new[] { "name" } }, HttpStatusCode.OK)).Id());

        var list = await brand.Client.GetExpectingOkAsync($"{Customers}/list");
        var one = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal((keep, "Asha Rao", "asha@example.com", "Hyderabad", 2), (one.Id(), one.Text("name"), one.Text("email"), one.Text("city"), one.GetProperty("orders").GetInt32()));
        Assert.Equal(0, list.GetProperty("counts").GetProperty("archived").GetInt32());
        Assert.Equal(keep, await IntegrationDatabase.ScalarAsync<Guid>("select customer_id from public.sales_orders where id = @id", theirs));
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync(Twins)).GetProperty("total").GetInt32());

        // An old link opens the one that was kept, and a note from a page left open lands there too.
        await brand.Client.PostExpectingAsync($"{Customers}/{other}/notes", new { body = "From an open page" }, HttpStatusCode.Created);
        var page = await brand.Client.GetExpectingOkAsync($"{Customers}/{other}/page");
        Assert.Equal(keep, page.GetProperty("customer").Id());
        var entries = page.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal("Asha Rao", entries.Single(e => e.Text("kind") == "joined").Text("body"));
        Assert.Equal(["From an open page", "Likes it cold"], entries.Where(e => e.Text("kind") == "note").Select(e => e.Text("body")));
        Assert.False(page.GetProperty("offers").GetProperty("agreed").GetBoolean());

        await brand.Client.PostExpectingAsync($"{Customers}/{keep}/join", new { otherId = other }, HttpStatusCode.NotFound);
        await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Customers}/{other}", null, HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task TwoPeopleWithTheirOwnLoginStayApart()
    {
        var brand = await factory.CreateBrandAsync("join-logins");
        var one = await AddAsync(brand, "Asha", "9848012345", null, null);
        var two = await AddAsync(brand, "Asha Rao", "9848012345", null, null);
        foreach (var id in new[] { one, two })
        {
            var user = await IntegrationDatabase.CreateAuthUserAsync($"login-{Guid.NewGuid():N}@example.com");
            await IntegrationDatabase.ExecuteAsync("""
                insert into public.shiso_customers (user_id, name, phone, email) values (@user, 'Asha', @phone, 'asha@example.com');
                insert into public.app_customer_farm_links (user_id, organization_id, customer_id) values (@user, @org, @id);
                """,
                ("user", user), ("org", brand.OrganizationId), ("id", id), ("phone", $"+919{Random.Shared.NextInt64(0, 1_000_000_000):000000000}"));
        }

        var beside = await brand.Client.GetExpectingOkAsync($"{Customers}/{one}/beside/{two}");
        Assert.True(beside.GetProperty("keep").GetProperty("hasLogin").GetBoolean() && beside.GetProperty("other").GetProperty("hasLogin").GetBoolean());
        Assert.Equal("two_logins", (await brand.Client.PostExpectingAsync($"{Customers}/{one}/join", new { otherId = two }, HttpStatusCode.Conflict)).Text("code"));
        Assert.Equal(2, (await brand.Client.GetExpectingOkAsync($"{Customers}/list")).GetProperty("total").GetInt32());
    }

    private static Task ApartAsync(TestFarm brand, Guid customerId, Guid otherId, bool apart, HttpStatusCode expected) =>
        brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Twins}/apart", new { customerId, otherId, apart }, expected);

    private static async Task<Guid> AddAsync(TestFarm brand, string name, string? phone, string? email, string? deliveryCity) =>
        (await brand.Client.PostExpectingAsync(
            Customers, new { name, phone, email, deliveryCity, customerType = "direct_consumer", currency = "INR", deliveryCountry = "IN" }, HttpStatusCode.Created)).Id();

    private static (Guid Keep, Guid Other, bool SamePhone, bool SameEmail) Pair(JsonElement twins) => (
        twins.GetProperty("keep").Id(), twins.GetProperty("other").Id(), twins.GetProperty("samePhone").GetBoolean(), twins.GetProperty("sameEmail").GetBoolean());
}
