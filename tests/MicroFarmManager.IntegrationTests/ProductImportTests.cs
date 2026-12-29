using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Many products at once, from a spreadsheet or Shopify, one saved after the other.</summary>
[Collection(ApiCollection.Name)]
public sealed class ProductImportTests(ApiFactory factory)
{
    private const string Path = "/api/v1/product-imports";
    private const string Products = "/api/v1/product-groups";

    private static async Task<Guid> StartAsync(TestFarm brand, string source = "spreadsheet") =>
        (await brand.Client.PostExpectingAsync(Path, new { source, fileName = "products.xlsx" }, HttpStatusCode.Created)).Id();

    private static object Product(string name, decimal price = 299m, string? version = null) =>
        new { name, version, sizes = new[] { new { unitPrice = price } } };

    private static Task<JsonElement> SaveAsync(TestFarm brand, Guid import, object body, HttpStatusCode expected = HttpStatusCode.OK) =>
        brand.Client.PostExpectingAsync($"{Path}/{import}/products", body, expected);

    [IntegrationFact]
    public async Task APhotoLinkOnlyEverReachesAPublicHttpsAddress()
    {
        var brand = await factory.CreateFarmAsync("photo-link");
        foreach (var link in new[] { "", "photo.jpg", "http://example.com/a.jpg", "https://example.com:8080/a.jpg", "file:///etc/passwd" })
        {
            await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Path}/photo?url={Uri.EscapeDataString(link)}", null, HttpStatusCode.BadRequest);
        }

        foreach (var link in new[] { "https://127.0.0.1/a.jpg", "https://localhost/a.jpg", "https://169.254.169.254/latest/meta-data", "https://[::1]/a.jpg" })
        {
            await brand.Client.SendExpectingAsync(HttpMethod.Get, $"{Path}/photo?url={Uri.EscapeDataString(link)}", null, HttpStatusCode.UnprocessableEntity);
        }
    }

    [IntegrationFact]
    public async Task AnImportCountsWhatItAddedAndChangedAndUndoTakesOutOnlyWhatItAdded()
    {
        var brand = await factory.CreateFarmAsync("import");
        var old = await brand.Client.PostExpectingAsync(Products, Product("Turmeric", 120m), HttpStatusCode.Created);
        var import = await StartAsync(brand);
        Assert.Empty((await brand.Client.GetExpectingOkAsync(Path)).EnumerateArray());

        var honey = await SaveAsync(brand, import, new { product = Product("Forest honey") });
        var chilli = await SaveAsync(brand, import, new { product = Product("Chilli") });
        var changed = await SaveAsync(brand, import, new { groupId = old.Id(), product = Product("Turmeric", 140m, old.Text("version")) });
        Assert.True(honey.GetProperty("added").GetBoolean());
        Assert.True(honey.GetProperty("needsPhoto").GetBoolean());
        Assert.False(changed.GetProperty("added").GetBoolean());

        // Someone orders the chilli before the import is undone.
        var size = (await brand.Client.GetExpectingOkAsync($"{Products}/{chilli.Id()}")).GetProperty("sizes")[0].Id();
        await brand.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = await brand.CreateCustomerAsync(),
            facilityId = brand.RequireFacility(),
            targetDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3)),
            lines = new[] { new { productId = size, quantityOrdered = 1 } },
        }, HttpStatusCode.Created);

        var listed = Assert.Single((await brand.Client.GetExpectingOkAsync(Path)).EnumerateArray());
        Assert.Equal("products.xlsx", listed.Text("fileName"));
        Assert.Equal((2, 1, 2), (listed.GetProperty("added").GetInt32(), listed.GetProperty("updated").GetInt32(), listed.GetProperty("stillHere").GetInt32()));

        var undone = await brand.Client.PostExpectingAsync($"{Path}/{import}/undo", new { }, HttpStatusCode.OK);

        Assert.Equal(1, undone.GetProperty("removed").GetInt32());
        var kept = Assert.Single(undone.GetProperty("kept").EnumerateArray());
        Assert.Equal(("Chilli", "ordered"), (kept.Text("name"), kept.Text("reason")));
        var left = (await brand.Client.GetExpectingOkAsync(Products)).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Chilli", "Turmeric"], left.Select(p => p.Text("name")));
        Assert.Equal(140m, left[1].GetProperty("priceFrom").GetDecimal());

        // Once undone it takes nothing more, and can't be undone again.
        await SaveAsync(brand, import, new { product = Product("Pepper") }, HttpStatusCode.Conflict);
        await brand.Client.PostExpectingAsync($"{Path}/{import}/undo", new { }, HttpStatusCode.Conflict);
        Assert.Equal(2, (await brand.Client.GetExpectingOkAsync(Products)).GetProperty("total").GetInt32());
    }

    [IntegrationFact]
    public async Task AProductThatFailsLeavesTheOthersAndIsNotCounted()
    {
        var brand = await factory.CreateFarmAsync("import-bad");
        var import = await StartAsync(brand);
        await SaveAsync(brand, import, new { product = Product("Forest honey") });

        var twice = await SaveAsync(brand, import, new { product = Product("forest HONEY") }, HttpStatusCode.BadRequest);
        Assert.Equal("You already have a product called forest HONEY.", twice.GetProperty("errors").GetProperty("Name")[0].GetString());
        await SaveAsync(brand, import, new { product = new { name = "Ghee", sizes = new[] { new { unitPrice = 700m, mrp = 650m } } } }, HttpStatusCode.BadRequest);
        await SaveAsync(brand, import, new { }, HttpStatusCode.BadRequest);
        await SaveAsync(brand, import, new { groupId = Guid.NewGuid(), product = Product("Ghee", 700m, "x") }, HttpStatusCode.NotFound);

        var listed = Assert.Single((await brand.Client.GetExpectingOkAsync(Path)).EnumerateArray());
        Assert.Equal((1, 0), (listed.GetProperty("added").GetInt32(), listed.GetProperty("updated").GetInt32()));
        await brand.Client.PostExpectingAsync(Path, new { source = "fax" }, HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task SendingTheSameProductAgainAfterALostConnectionSavesItOnce()
    {
        var brand = await factory.CreateFarmAsync("import-retry");
        var import = await StartAsync(brand);
        var key = Guid.NewGuid().ToString();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{Path}/{import}/products")
            {
                Content = JsonContent.Create(new { product = Product("Forest honey") }),
            };
            request.Headers.Add("Idempotency-Key", key);
            using var response = await brand.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(1, Assert.Single((await brand.Client.GetExpectingOkAsync(Path)).EnumerateArray()).GetProperty("added").GetInt32());
    }

    [IntegrationFact]
    public async Task OneBrandCantUseOrUndoAnothersImport()
    {
        var brand = await factory.CreateFarmAsync("import-mine");
        var other = await factory.CreateFarmAsync("import-theirs");
        var import = await StartAsync(brand);
        var honey = await SaveAsync(brand, import, new { product = Product("Forest honey") });

        await SaveAsync(other, import, new { product = Product("Pepper") }, HttpStatusCode.NotFound);
        await other.Client.PostExpectingAsync($"{Path}/{import}/undo", new { }, HttpStatusCode.NotFound);
        await other.Client.PostExpectingAsync($"{Path}/{import}/finish", new { }, HttpStatusCode.NotFound);
        var theirs = await StartAsync(other);
        await SaveAsync(other, theirs, new { groupId = honey.Id(), product = Product("Mine now", 1m, "x") }, HttpStatusCode.NotFound);

        Assert.Empty((await other.Client.GetExpectingOkAsync(Path)).EnumerateArray());
        Assert.Equal(0, (await other.Client.GetExpectingOkAsync(Products)).GetProperty("total").GetInt32());
        Assert.Equal(1, (await brand.Client.GetExpectingOkAsync(Products)).GetProperty("total").GetInt32());
    }

    [IntegrationFact]
    public async Task TheFullListHasEverythingAboutEachProduct()
    {
        var brand = await factory.CreateFarmAsync("full-list");
        foreach (var name in new[] { "Turmeric", "chilli", "Forest honey" })
        {
            await brand.Client.PostExpectingAsync(Products, new
            {
                name,
                description = $"About {name}",
                hsnSacCode = "0409",
                food = new { ingredients = name },
                sizes = new[] { new { unitPrice = 100m, mrp = 120m, barcode = $"890{name.Length}" } },
            }, HttpStatusCode.Created);
        }

        var first = await brand.Client.GetExpectingOkAsync($"{Products}/full?pageSize=2");
        var second = await brand.Client.GetExpectingOkAsync($"{Products}/full?page=2&pageSize=2");

        Assert.Equal(3, first.GetProperty("total").GetInt32());
        var all = first.GetProperty("items").EnumerateArray().Concat(second.GetProperty("items").EnumerateArray()).ToList();
        Assert.Equal(["chilli", "Forest honey", "Turmeric"], all.Select(p => p.Text("name")));
        Assert.All(all, product =>
        {
            Assert.Equal($"About {product.Text("name")}", product.Text("description"));
            Assert.Equal(product.Text("name"), product.GetProperty("food").Text("ingredients"));
            Assert.Equal(120m, Assert.Single(product.GetProperty("sizes").EnumerateArray()).GetProperty("mrp").GetDecimal());
        });
        var alone = await brand.Client.GetExpectingOkAsync($"{Products}/{all[1].Id()}");
        Assert.Equal(alone.Text("version"), all[1].Text("version"));
    }
}
