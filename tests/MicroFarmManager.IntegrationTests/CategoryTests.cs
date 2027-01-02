using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Categories with a picture and a few words, and the two kinds that fill themselves.</summary>
[Collection(ApiCollection.Name)]
public sealed class CategoryTests(ApiFactory factory)
{
    private const string Path = "/api/v1/storefront/categories";
    private const string Products = "/api/v1/product-groups";

    private static Task<JsonElement> ProductAsync(TestFarm brand, string name, decimal price, decimal? salePrice = null, string? from = null, string? to = null) =>
        brand.Client.PostExpectingAsync(Products, new
        {
            name,
            sizes = new[] { new { unitPrice = price, salePrice, saleStartsOn = from, saleEndsOn = to, openingStock = 5 } },
        }, HttpStatusCode.Created);

    private static async Task<Guid> AddAsync(TestFarm brand, object body) => (await brand.Client.PostExpectingAsync(Path, body, HttpStatusCode.OK)).Id();

    private static async Task<JsonElement> ReadAsync(TestFarm brand, Guid id) =>
        (await brand.Client.GetExpectingOkAsync(Path)).EnumerateArray().Single(c => c.Id() == id);

    private static string[] Names(JsonElement category) => [.. category.GetProperty("products").EnumerateArray().Select(p => p.Text("name"))];

    private static string Day(int fromToday) => DateOnly.FromDateTime(DateTime.UtcNow).AddDays(fromToday).ToString("yyyy-MM-dd");

    [IntegrationFact]
    public async Task APictureAndAFewWordsAreKeptUntilTheyAreChanged()
    {
        var brand = await factory.CreateBrandAsync("category-words");
        var picture = new { publicUrl = "https://example.com/gifts.jpg", storagePath = $"{brand.OrganizationId}/gifts.jpg" };
        var id = await AddAsync(brand, new { name = "Gifts", publishShiso = true, description = "  For festivals ", picture });

        var saved = await ReadAsync(brand, id);
        Assert.Equal("For festivals", saved.Text("description"));
        Assert.Equal(picture.publicUrl, saved.GetProperty("picture").Text("publicUrl"));
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("rule").ValueKind);

        // A page opened before this was added doesn't know about them, so it leaves them out.
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Path}/{id}", new { name = "Gift boxes", publishShiso = true }, HttpStatusCode.NoContent);
        saved = await ReadAsync(brand, id);
        Assert.Equal(("Gift boxes", "For festivals"), (saved.Text("name"), saved.Text("description")));
        Assert.Equal(JsonValueKind.Object, saved.GetProperty("picture").ValueKind);

        await brand.Client.SendExpectingAsync(
            HttpMethod.Patch, $"{Path}/{id}", new { name = "Gift boxes", description = "", removePicture = true }, HttpStatusCode.NoContent);
        saved = await ReadAsync(brand, id);
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("description").ValueKind);
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("picture").ValueKind);

        foreach (var wrong in new object[]
        {
            new { name = "A", description = new string('x', 301) },
            new { name = "A", picture = new { publicUrl = "javascript:x", picture.storagePath } },
            new { name = "A", picture = new { picture.publicUrl, storagePath = $"{Guid.NewGuid()}/theirs.jpg" } },
        })
        {
            await brand.Client.PostExpectingAsync(Path, wrong, HttpStatusCode.BadRequest);
        }
    }

    [IntegrationFact]
    public async Task OnOfferFillsItselfEverywhere()
    {
        var brand = await factory.CreateBrandAsync("category-offer");
        await ProductAsync(brand, "Honey", 300, 270);
        await ProductAsync(brand, "Ghee", 800, 400, to: Day(3));
        // A day that's still ahead wherever the brand is, and one that's over.
        var rice = await ProductAsync(brand, "Rice", 200, 150, from: Day(2));
        await ProductAsync(brand, "Dal", 100, 90, from: Day(-9), to: Day(-2));
        var offers = await AddAsync(brand, new { name = "Deals", publishShiso = true, rule = "on_offer" });

        var category = await ReadAsync(brand, offers);
        Assert.Equal("on_offer", category.Text("rule"));
        Assert.Equal(["Ghee", "Honey"], Names(category));

        // The list, Stock and the counter say the same.
        Assert.Equal(["Ghee", "Honey"], await NamesAsync(brand, $"{Products}?categoryId={offers}", "name"));
        var stock = await brand.Client.GetExpectingOkAsync($"/api/v1/stock?categoryId={offers}");
        Assert.Equal(["Ghee", "Honey"], stock.GetProperty("items").EnumerateArray().Select(p => p.Text("name")));
        Assert.Equal("Deals", Assert.Single(stock.GetProperty("categories").EnumerateArray()).Text("name"));

        // It starts, and is there.
        await IntegrationDatabase.ExecuteAsync("update public.products set sale_starts_on = null where group_id = @id", ("id", rice.Id()));
        Assert.Equal(["Ghee", "Rice", "Honey"], Names(await ReadAsync(brand, offers)));
    }

    [IntegrationFact]
    public async Task TheCounterShowsOneOnlyWhileSomethingIsInIt()
    {
        var desk = await factory.DeskAsync("category-counter");
        var offers = await AddAsync(desk.Brand, new { name = "Deals", publishShiso = true, rule = "on_offer" });
        Assert.Empty((await desk.Device.GetExpectingOkAsync("/api/v1/pos/products")).GetProperty("categories").EnumerateArray());

        var product = await ProductAsync(desk.Brand, "Honey", 300, 270);
        var shown = await desk.Device.GetExpectingOkAsync("/api/v1/pos/products");
        Assert.Equal(offers, Assert.Single(shown.GetProperty("categories").EnumerateArray()).Id());
        var item = shown.GetProperty("items").EnumerateArray().Single(p => p.Id() == product.Id());
        Assert.Equal(offers, Assert.Single(item.GetProperty("categoryIds").EnumerateArray()).GetGuid());
    }

    [IntegrationFact]
    public async Task NewHoldsWhatWasAddedInTheLastThirtyDays()
    {
        var brand = await factory.CreateBrandAsync("category-new");
        var old = await ProductAsync(brand, "Honey", 300);
        await ProductAsync(brand, "Ghee", 800);
        var id = await AddAsync(brand, new { name = "Just in", rule = "new" });
        Assert.Equal(["Ghee", "Honey"], Names(await ReadAsync(brand, id)));

        await IntegrationDatabase.ExecuteAsync(
            "update public.product_groups set created_at = now() - interval '31 days' where id = @id", ("id", old.Id()));
        Assert.Equal(["Ghee"], Names(await ReadAsync(brand, id)));
    }

    [IntegrationFact]
    public async Task NobodyCanPutAProductInOneThatFillsItself()
    {
        var brand = await factory.CreateBrandAsync("category-closed");
        var honey = (await ProductAsync(brand, "Honey", 300)).Id();
        var offers = await AddAsync(brand, new { name = "Deals", rule = "on_offer" });
        var gifts = await AddAsync(brand, new { name = "Gifts" });

        await brand.Client.PostExpectingAsync(Path, new { name = "More deals", rule = "on_offer" }, HttpStatusCode.BadRequest);
        await brand.Client.PostExpectingAsync(Path, new { name = "Cheap", rule = "cheap" }, HttpStatusCode.BadRequest);
        await brand.Client.PostExpectingAsync(Path, new { name = "Just in", rule = "new", groupIds = new[] { honey } }, HttpStatusCode.BadRequest);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Path}/{gifts}", new { name = "Gifts", rule = "new" }, HttpStatusCode.BadRequest);
        await brand.Client.SendExpectingAsync(HttpMethod.Patch, $"{Path}/{offers}", new { name = "Deals", groupIds = new[] { honey } }, HttpStatusCode.BadRequest);
        await brand.Client.PostExpectingAsync(
            $"{Products}/changes", new { changes = new[] { new { ids = new[] { honey }, addCategoryId = offers } } }, HttpStatusCode.BadRequest);
        await brand.Client.PostExpectingAsync(
            Products, new { name = "Ghee", categoryIds = new[] { offers }, sizes = new[] { new { unitPrice = 1m } } }, HttpStatusCode.BadRequest);
        Assert.Empty(Names(await ReadAsync(brand, offers)));

        // Its name can still change, and a page that sends its empty list isn't stopped.
        await brand.Client.SendExpectingAsync(
            HttpMethod.Patch, $"{Path}/{offers}", new { name = "Offers", groupIds = Array.Empty<Guid>() }, HttpStatusCode.NoContent);
        Assert.Equal(("Offers", "on_offer"), ((await ReadAsync(brand, offers)).Text("name"), (await ReadAsync(brand, offers)).Text("rule")));
    }

    private static async Task<string[]> NamesAsync(TestFarm brand, string path, string key) =>
        [.. (await brand.Client.GetExpectingOkAsync(path)).GetProperty("items").EnumerateArray().Select(p => p.Text(key))];
}
