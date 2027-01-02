using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Who made and changed a discount.</summary>
public sealed partial class AppCouponTests
{
    [IntegrationFact]
    public async Task EverySaveThatChangesACodeAddsALine()
    {
        var shop = await ShopAsync("coupon-history", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Code("HELLO10", 10));
        var id = (await SavedAsync(shop)).Id();

        var made = Assert.Single(await ChangesAsync(shop, id));
        Assert.Equal((JsonValueKind.Null, 10, true), (made.GetProperty("before").ValueKind, Percent(made, "after"), made.GetProperty("byYou").GetBoolean()));
        Assert.Equal("HELLO10", made.GetProperty("after").Text("code"));
        // The day where the brand is, and not where the server is.
        var day = await IntegrationDatabase.ScalarAsync<DateOnly>("select private.brand_today(@id)", shop.Farm.OrganizationId);
        Assert.Equal($"{day:yyyy-MM-dd}", made.Text("day"));

        // Saving it as it was adds nothing, and neither does a save that's refused.
        await PatchAsync(shop, Code("HELLO10", 10));
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{Coupons}/{id}", Code("HELLO10", 0), HttpStatusCode.BadRequest);
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, $"{Coupons}/{Guid.NewGuid()}", Code("HELLO10", 15), HttpStatusCode.NotFound);
        Assert.Single(await ChangesAsync(shop, id));

        // The newest is first, and each one starts from what the one before it left.
        await PatchAsync(shop, Code("HELLO10", 15, minAmount: 499m));
        await PatchAsync(shop, Code("HELLO10", 15, minAmount: 499m, appliesTo: "only", products: [pickle.Group]));
        await PatchAsync(shop, Code("HELLO10", 15, minAmount: 499m, appliesTo: "only", products: [pickle.Group, ghee.Group]));
        var changes = await ChangesAsync(shop, id);
        Assert.Equal(["Ghee, Pickle", "Pickle", "", ""], changes.Select(c => Products(c, "after")));
        Assert.Equal(["Pickle", "", "", null], changes.Select(c => Products(c, "before")));
        Assert.Equal((10, 15), (Percent(changes[2], "before"), Percent(changes[2], "after")));
        AssertJoined(changes);

        // Another brand can't see them, and someone who can only look can.
        var other = await factory.CreateBrandAsync("coupon-history-other");
        using var refused = await other.Client.GetAsync($"{Coupons}/{id}/changes");
        await refused.AssertStatusAsync(HttpStatusCode.NotFound);
        using var viewer = await factory.MemberAsync(shop.Farm, "catalog", "view");
        Assert.Equal(4, (await viewer.GetExpectingOkAsync($"{Coupons}/{id}/changes")).GetArrayLength());

        // One that was never used can still go, and takes its lines along.
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Delete, $"{Coupons}/{id}", null, HttpStatusCode.NoContent);
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.storefront_coupon_changes where organization_id = @id", shop.Farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task AutomaticDiscountsKeepWhatTheyGive()
    {
        var shop = await ShopAsync("offer-history", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Offer(2, 1, buys: pickle, gives: ghee));
        var offer = (await SavedAsync(shop)).Id();
        await PatchAsync(shop, Offer(2, 1, percent: 50, buys: pickle, gives: pickle with { Group = await GroupOfAsync((await GiftsAsync(shop)).Honey) }));

        var changes = await ChangesAsync(shop, offer);
        Assert.Equal(["Honey", "Ghee"], changes.Select(c => c.GetProperty("after").GetProperty("buyGet").GetProperty("getProducts")[0].Text("name")));
        Assert.Equal([50, 100], changes.Select(c => c.GetProperty("after").GetProperty("buyGet").GetProperty("percent").GetInt32()));
        Assert.Equal(JsonValueKind.Null, changes[0].GetProperty("after").GetProperty("code").ValueKind);
        AssertJoined(changes);
        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Delete, $"{Coupons}/{offer}", null, HttpStatusCode.NoContent);

        // A gift, where only what it gives changes.
        var (gheeJar, honey) = (await SizeAsync(shop.Farm, "Cow ghee", "100 g"), await SizeAsync(shop.Farm, "Wild honey", "50 g"));
        await SaveAsync(shop, Gift(500m, [gheeJar]));
        await PatchAsync(shop, Gift(500m, [gheeJar]));
        await PatchAsync(shop, Gift(500m, [gheeJar, honey]));
        var gifts = await ChangesAsync(shop, (await SavedAsync(shop)).Id());
        Assert.Equal([2, 1], gifts.Select(c => c.GetProperty("after").GetProperty("gift").GetProperty("products").GetArrayLength()));
        AssertJoined(gifts);
    }

    [IntegrationFact]
    public async Task ALineKeepsTheirNameAndSaysWhenItWasYou()
    {
        var brand = await factory.CreateBrandAsync("coupon-who");
        using var ravi = await factory.MemberAsync(brand, "catalog", "edit", "Ravi");
        // Made before changes were kept, so its first line is its next change.
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.storefront_coupons (organization_id, code, percent, publish_shiso, publish_branded)
            values (@id, 'OLD10', 10, true, false)
            """, ("id", brand.OrganizationId));
        var id = await IntegrationDatabase.ScalarAsync<Guid>("select id from public.storefront_coupons where organization_id = @id", brand.OrganizationId);
        var path = $"{Coupons}/{id}";
        Assert.Equal(0, (await brand.Client.GetExpectingOkAsync($"{path}/changes")).GetArrayLength());

        await ravi.SendExpectingAsync(HttpMethod.Patch, path, Code("OLD10", 15), HttpStatusCode.NoContent);
        var line = Assert.Single((await brand.Client.GetExpectingOkAsync($"{path}/changes")).EnumerateArray());
        Assert.Equal(("Ravi", false, 10, 15),
            (line.Text("byName"), line.GetProperty("byYou").GetBoolean(), Percent(line, "before"), Percent(line, "after")));
        Assert.True(Assert.Single((await ravi.GetExpectingOkAsync($"{path}/changes")).EnumerateArray()).GetProperty("byYou").GetBoolean());

        // The name stays once their login is gone.
        await IntegrationDatabase.ExecuteAsync(
            "update public.storefront_coupon_changes set actor_user_id = null where organization_id = @id", ("id", brand.OrganizationId));
        line = Assert.Single((await ravi.GetExpectingOkAsync($"{path}/changes")).EnumerateArray());
        Assert.Equal(("Ravi", false), (line.Text("byName"), line.GetProperty("byYou").GetBoolean()));
    }

    [IntegrationFact]
    public async Task PeopleSavingAtOnceTakeTurns()
    {
        var shop = await ShopAsync("coupon-race", "shiso");
        var (pickle, ghee) = await PickleAndGheeAsync(shop);
        await SaveAsync(shop, Code("RACE", 10));
        var id = (await SavedAsync(shop)).Id();

        var answers = await Task.WhenAll(Enumerable.Range(11, 8).Select(percent => shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"{Coupons}/{id}",
            Code("RACE", percent, appliesTo: "only", products: percent % 2 == 0 ? [pickle.Group] : [pickle.Group, ghee.Group]),
            HttpStatusCode.NoContent)));
        Assert.Equal(8, answers.Length);

        var changes = await ChangesAsync(shop, id);
        Assert.Equal(9, changes.Count);
        Assert.Equal(Enumerable.Range(10, 9), changes.Select(c => Percent(c, "after")).Order());
        AssertJoined(changes);
        Assert.Equal((await SavedAsync(shop)).GetProperty("percent").GetInt32(), Percent(changes[0], "after"));
    }

    private static async Task<List<JsonElement>> ChangesAsync(Shop shop, Guid id) =>
        [.. (await shop.Farm.Client.GetExpectingOkAsync($"{Coupons}/{id}/changes")).EnumerateArray()];

    private static int Percent(JsonElement change, string side) => change.GetProperty(side).GetProperty("percent").GetInt32();

    private static string? Products(JsonElement change, string side) => change.GetProperty(side) is { ValueKind: not JsonValueKind.Null } rules
        ? string.Join(", ", rules.GetProperty("products").EnumerateArray().Select(p => p.Text("name")).Order())
        : null;

    /// <summary>Each line starts from exactly what the one before it left, and the oldest is where it was made.</summary>
    private static void AssertJoined(List<JsonElement> changes)
    {
        foreach (var (later, earlier) in changes.Zip(changes.Skip(1)))
        {
            Assert.True(JsonElement.DeepEquals(earlier.GetProperty("after"), later.GetProperty("before")), $"{earlier} then {later}");
        }

        Assert.Equal(JsonValueKind.Null, changes[^1].GetProperty("before").ValueKind);
    }
}
