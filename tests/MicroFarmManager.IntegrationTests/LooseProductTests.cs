using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Products sold loose, by weight or volume: priced per kg, counted in grams, and only sold at the counter.</summary>
[Collection(ApiCollection.Name)]
public sealed class LooseProductTests(ApiFactory factory)
{
    private const string Path = "/api/v1/product-groups";
    private const string Telangana = "36ABCDE1234F1Z1";

    [IntegrationFact]
    public async Task ItsPriceAndCostArePerKgAndItsStockIsInGrams()
    {
        var brand = await factory.CreateBrandAsync("loose-add");
        // What only a pack has is left out, wherever it came from.
        var dal = await AddAsync(brand, new
        {
            name = "Toor dal, loose",
            looseUnit = "g",
            publishShiso = true,
            images = new[] { new { publicUrl = "https://example.com/dal.jpg", storagePath = "dal.jpg" } },
            sizes = new[] { new { unitPrice = 128m, mrp = 150m, barcode = "8901234567894", netAmount = 500, netUnit = "g", parcelWeightGrams = 600, unitCost = 96.50m, openingStock = 25_000 } },
        });
        var size = dal.GetProperty("sizes")[0];
        Assert.Equal("g", dal.Text("looseUnit"));
        Assert.False(dal.GetProperty("publishShiso").GetBoolean());
        foreach (var left in new[] { "mrp", "barcode", "netAmount", "netUnit", "parcelWeightGrams" })
        {
            Assert.Equal(JsonValueKind.Null, size.GetProperty(left).ValueKind);
        }

        Assert.Equal((128m, 96.50m), (size.GetProperty("unitPrice").GetDecimal(), size.GetProperty("unitCost").GetDecimal()));
        var stock = await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{size.Id()}");
        AssertNumbers(stock.GetProperty("size"), 25_000, 0, 25_000);
        Assert.Equal("g", stock.GetProperty("size").Text("looseUnit"));
        Assert.Equal(96.50m, stock.GetProperty("deliveries")[0].GetProperty("unitCost").GetDecimal());

        // A delivery's cost is per kg too, and it's the newest, so it's the cost now.
        await ReceiveAsync(brand, size.Id(), 10_000, 104m);
        Assert.Equal(104m, (await ReadAsync(brand, dal)).GetProperty("sizes")[0].GetProperty("unitCost").GetDecimal());

        // 25 kg would turn into 25,000 packs.
        Assert.True((await ReadAsync(brand, dal)).GetProperty("wasUsed").GetBoolean());
        var refused = await SaveAsync(brand, dal, "none", HttpStatusCode.Conflict);
        Assert.Equal(("product_was_used", "This was already sold or counted. Add a new product instead."), (refused.Text("code"), refused.Text("detail")));
        // A screen that doesn't know about loose products leaves it as it is.
        Assert.Equal("g", (await SaveAsync(brand, dal, null, HttpStatusCode.OK)).Text("looseUnit"));
        Assert.Equal("g", (await brand.Client.GetExpectingOkAsync(Path)).GetProperty("items")[0].Text("looseUnit"));
    }

    [IntegrationFact]
    public async Task ItCanSwitchUntilItWasCounted()
    {
        var brand = await factory.CreateBrandAsync("loose-switch");
        var oil = await AddAsync(brand, new { name = "Groundnut oil", sizes = new[] { new { unitPrice = 240m, mrp = 260m } } });
        Assert.Equal(JsonValueKind.Null, oil.GetProperty("looseUnit").ValueKind);
        Assert.False(oil.GetProperty("wasUsed").GetBoolean());
        oil = await SaveAsync(brand, oil, "ml", HttpStatusCode.OK);
        Assert.Equal("ml", oil.Text("looseUnit"));
        Assert.Equal(JsonValueKind.Null, (await SaveAsync(brand, oil, "none", HttpStatusCode.OK)).GetProperty("looseUnit").ValueKind);
        await SaveAsync(brand, oil, "kg", HttpStatusCode.BadRequest);

        var (most, tooMuch) = (100_000_000, 100_000_001);
        await AddAsync(brand, new { name = "Sesame oil", looseUnit = "ml", sizes = new[] { new { unitPrice = 400m, openingStock = most } } });
        var refused = await brand.Client.PostExpectingAsync(
            Path, new { name = "Coconut oil", looseUnit = "ml", sizes = new[] { new { unitPrice = 400m, openingStock = tooMuch } } }, HttpStatusCode.BadRequest);
        Assert.Equal("Enter how much you have, from 0 to 100,000 litres.", Error(refused, "Sizes[0].OpeningStock"));
    }

    [IntegrationFact]
    public async Task ABrandThatChargesGstSaysItsRate()
    {
        var brand = await factory.CreateBrandAsync("loose-gst");
        await brand.Client.SendExpectingAsync(
            HttpMethod.Put, "/api/v1/gst-settings", new { gstType = "registered", gstNumber = Telangana, usualTaxRatePercent = 5m }, HttpStatusCode.OK);
        object Dal(decimal? rate) => new { name = "Toor dal, loose", looseUnit = "g", taxRatePercent = rate, sizes = new[] { new { unitPrice = 128m } } };
        Assert.Equal("Choose its GST rate.", Error(await brand.Client.PostExpectingAsync(Path, Dal(null), HttpStatusCode.BadRequest), "TaxRatePercent"));
        var dal = await AddAsync(brand, Dal(0m));
        Assert.Equal(0m, dal.GetProperty("taxRatePercent").GetDecimal());

        // Changing many at once can't put it online or back on the brand's usual rate.
        async Task<string?> ChangeAsync(object change)
        {
            var done = await brand.Client.PostExpectingAsync($"{Path}/changes", new { changes = new[] { change } }, HttpStatusCode.OK);
            return done.GetProperty("skipped") is var skipped && skipped.GetArrayLength() > 0 ? skipped[0].Text("reason") : null;
        }

        var ids = new[] { dal.Id() };
        Assert.Equal("It's sold loose, so it needs its own GST rate.", await ChangeAsync(new { ids, useDefaultTaxRate = true }));
        Assert.Equal("It's sold loose, only at the counter.", await ChangeAsync(new { ids, publishShiso = true }));
        Assert.Null(await ChangeAsync(new { ids, taxRatePercent = 5m }));

        // One added before the brand charged GST shows up as needing a rate, even with a usual one.
        await IntegrationDatabase.ExecuteAsync("update public.product_groups set tax_rate_percent = null where id = @id", ("id", dal.Id()));
        Assert.Equal(1, (await brand.Client.GetExpectingOkAsync($"{Path}?needsTaxRate=true")).GetProperty("total").GetInt32());
    }

    [IntegrationFact]
    public async Task OnlyTheCounterCanSellIt()
    {
        var desk = await factory.DeskAsync("loose-online", "unregistered");
        var brand = desk.Brand;
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var dal = (await AddAsync(brand, new { name = "Toor dal, loose", looseUnit = "g", sizes = new[] { new { unitPrice = 128m, openingStock = 5_000 } } })).GetProperty("sizes")[0].Id();
        foreach (var (client, list) in new[] { (brand.Client, "/api/v1/orders/products"), (brand.Client, "/api/v1/products"), (desk.Device, "/api/v1/pos/products") })
        {
            var answer = (await client.GetExpectingOkAsync(list)).GetRawText();
            Assert.Contains(honey.ToString(), answer, StringComparison.Ordinal);
            Assert.DoesNotContain(dal.ToString(), answer, StringComparison.Ordinal);
        }

        // It needs no photo, and there is no pack for a barcode to be on.
        var needPhotos = await brand.Client.GetExpectingOkAsync($"{Path}?needsPhoto=true");
        Assert.Equal((1, 1), (needPhotos.GetProperty("total").GetInt32(), needPhotos.GetProperty("counts").GetProperty("needsPhoto").GetInt32()));
        var refused = await brand.Client.SendExpectingAsync(HttpMethod.Put, $"/api/v1/stock/sizes/{dal}/barcode", new { barcode = "8901234567890" }, HttpStatusCode.BadRequest);
        Assert.Equal("Toor dal, loose is sold loose, so it has no barcode.", Error(refused, "Barcode"));

        var customer = await brand.CreateCustomerAsync();
        await brand.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = customer,
            status = "confirmed",
            targetDeliveryDate = Today.AddDays(1),
            lines = new[] { new { productId = dal, quantityOrdered = 1 } },
        }, HttpStatusCode.BadRequest);
        await AssertNumbersAsync(brand, dal, 5_000, 0, 5_000);
    }

    [IntegrationFact]
    public async Task StockTakesMoreGramsThanPacksAndWarnsInKg()
    {
        var brand = await factory.CreateBrandAsync("loose-stock");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var dal = (await AddAsync(brand, new { name = "Toor dal, loose", looseUnit = "g", sizes = new[] { new { unitPrice = 128m } } })).GetProperty("sizes")[0].Id();
        const int Tonnes = 2_000_000;

        // A million is still the most for packs, and one wrong line saves nothing.
        var refused = await brand.Client.PostExpectingAsync("/api/v1/stock/received", new
        {
            lines = new[] { new { productId = dal, units = Tonnes }, new { productId = honey, units = Tonnes } },
        }, HttpStatusCode.BadRequest);
        Assert.Equal("Type how many came, from 1 to 1,000,000.", Error(refused, "lines[1].units"));
        Assert.Single(refused.GetProperty("errors").EnumerateObject());
        await brand.Client.PostExpectingAsync("/api/v1/stock/received", new { lines = new[] { new { productId = dal, units = Tonnes } } }, HttpStatusCode.OK);
        await CountAsync(brand, honey, null, Tonnes, HttpStatusCode.BadRequest);
        await CountAsync(brand, dal, Tonnes, 1_500_385, HttpStatusCode.OK);
        await brand.Client.PostExpectingAsync($"/api/v1/stock/sizes/{dal}/change", new { kind = "damaged", units = -1_498_885 }, HttpStatusCode.OK);
        await AssertNumbersAsync(brand, dal, 1_500, 0, 1_500);

        // The brand's 5 is 5 packs, not 5 g. Its own number is in grams.
        Assert.Empty(await ScanAsync(brand));
        await WarnAsync(brand, honey, 100_001, HttpStatusCode.BadRequest);
        await WarnAsync(brand, dal, 200_000, HttpStatusCode.NoContent);
        Assert.Equal("Toor dal, loose has 1.5 kg left to sell", Assert.Single(await ScanAsync(brand)).Text("message"));
        await WarnAsync(brand, dal, null, HttpStatusCode.NoContent);
        Assert.Empty(await ScanAsync(brand));
        await CountAsync(brand, dal, 1_500, 0, HttpStatusCode.OK);
        Assert.Equal("Toor dal, loose is sold out", Assert.Single(await ScanAsync(brand)).Text("message"));
        await brand.Client.PostExpectingAsync("/api/v1/stock/received", new { lines = new[] { new { productId = dal, units = 750, bestBy = Today.AddDays(10) } } }, HttpStatusCode.OK);
        Assert.Equal($"Toor dal, loose: 750 g expires on {Today.AddDays(10):d MMM}", Assert.Single(await ScanAsync(brand)).Text("message"));
    }

    [IntegrationFact]
    public async Task RestockOrdersItInGrams()
    {
        var brand = await factory.CreateBrandAsync("loose-restock");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var dal = (await AddAsync(brand, new { name = "Toor dal, loose", looseUnit = "g", sizes = new[] { new { unitPrice = 128m, openingStock = 0 } } })).GetProperty("sizes")[0].Id();
        var item = Assert.Single((await brand.Client.GetExpectingOkAsync("/api/v1/stock/restock")).EnumerateArray());
        Assert.Equal((dal, "g"), (item.GetProperty("productId").GetGuid(), item.Text("looseUnit")));

        Task<JsonElement> OrderAsync(Guid productId, HttpStatusCode expected) => brand.Client.PostExpectingAsync(
            "/api/v1/stock/restock-orders", new { kind = "make", lines = new[] { new { productId, units = 1_250_000 } } }, expected);
        await OrderAsync(honey, HttpStatusCode.BadRequest);
        await OrderAsync(dal, HttpStatusCode.OK);
        var line = (await brand.Client.GetExpectingOkAsync("/api/v1/stock/restock-orders"))[0].GetProperty("lines")[0];
        Assert.Equal((1_250_000, "g"), (line.GetProperty("units").GetInt32(), line.Text("looseUnit")));
    }

    private static Task<JsonElement> AddAsync(TestFarm brand, object product) =>
        brand.Client.PostExpectingAsync(Path, product, HttpStatusCode.Created);

    private static Task<JsonElement> ReadAsync(TestFarm brand, JsonElement product) =>
        brand.Client.GetExpectingOkAsync($"{Path}/{product.Id()}");

    private static async Task<JsonElement> SaveAsync(TestFarm brand, JsonElement product, string? looseUnit, HttpStatusCode expected) =>
        await brand.Client.SendExpectingAsync(HttpMethod.Put, $"{Path}/{product.Id()}", new
        {
            name = product.Text("name"),
            looseUnit,
            sizes = new[] { new { id = product.GetProperty("sizes")[0].Id(), unitPrice = 130m, mrp = 150m } },
            version = (await ReadAsync(brand, product)).Text("version"),
        }, expected);

    private static Task ReceiveAsync(TestFarm brand, Guid productId, int units, decimal unitCost) =>
        brand.Client.PostExpectingAsync("/api/v1/stock/received", new { lines = new[] { new { productId, units, unitCost } } }, HttpStatusCode.OK);

    private static Task CountAsync(TestFarm brand, Guid productId, int? expected, int counted, HttpStatusCode answer) =>
        brand.Client.PostExpectingAsync("/api/v1/stock/count", new { lines = new[] { new { productId, counted, expected } } }, answer);

    private static Task WarnAsync(TestFarm brand, Guid productId, int? lowStockAt, HttpStatusCode expected) =>
        brand.Client.SendExpectingAsync(HttpMethod.Put, $"/api/v1/stock/sizes/{productId}/warning", new { lowStockAt }, expected);

    private static async Task<List<JsonElement>> ScanAsync(TestFarm brand) =>
        [.. (await brand.Client.PostExpectingAsync("/api/v1/notifications/scan", new { }, HttpStatusCode.OK)).GetProperty("alerts").EnumerateArray()];

    private static string? Error(JsonElement answer, string field) => answer.GetProperty("errors").GetProperty(field)[0].GetString();
}
