using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Scanning a barcode no product has, and saying which size it's on.</summary>
[Collection(ApiCollection.Name)]
public sealed class StockBarcodeTests(ApiFactory factory)
{
    private const string Honey = "8901234567894";
    private const string Oil = "8909876543210";

    [IntegrationFact]
    public async Task AScannedBarcodeIsRememberedAndNeverReplacesOneUnseen()
    {
        var brand = await factory.CreateBrandAsync("barcode-set");
        var honey = await SizeAsync(brand, "Forest honey", "500 g");
        var oil = await SizeAsync(brand, "Groundnut oil", "1 L");

        Assert.Equal(Honey, (await SetAsync(brand.Client, honey, " 8901234 567894 ", null, HttpStatusCode.OK)).Text("barcode"));
        Assert.Equal(Honey, await BarcodeAsync(brand, honey));
        // Sent twice after a lost connection.
        await SetAsync(brand.Client, honey, Honey, null, HttpStatusCode.OK);

        // Somebody who still sees it without one is told, and nothing is lost.
        var changed = await SetAsync(brand.Client, honey, Oil, null, HttpStatusCode.Conflict);
        Assert.Equal($"Forest honey, 500 g has the barcode {Honey} now. Choose it again.", changed.Text("detail"));
        Assert.Equal(Honey, await BarcodeAsync(brand, honey));
        await SetAsync(brand.Client, honey, Oil, Honey, HttpStatusCode.OK);
        Assert.Equal(Oil, await BarcodeAsync(brand, honey));

        // One barcode is one size.
        var taken = await SetAsync(brand.Client, oil, Oil, null, HttpStatusCode.BadRequest);
        Assert.Contains("Forest honey, 500 g already has this barcode.", taken.GetRawText(), StringComparison.Ordinal);
        Assert.Null(await BarcodeAsync(brand, oil));
        await SetAsync(brand.Client, oil, "  ", null, HttpStatusCode.BadRequest);
        await SetAsync(brand.Client, oil, new string('1', 101), null, HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task ARemovedProductGivesItsBarcodeUpAndAnOpenEditorIsTold()
    {
        var brand = await factory.CreateBrandAsync("barcode-removed");
        var old = await SizeAsync(brand, "Old honey", null);
        var honey = await SizeAsync(brand, "Forest honey", null);
        var customer = await brand.CreateCustomerAsync();
        await ReceiveAsync(brand, old, 5);
        await OrderAsync(brand, customer, (old, 1));
        await SetAsync(brand.Client, old, Honey, null, HttpStatusCode.OK);
        await brand.Client.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/product-groups/{await GroupAsync(old)}", null, HttpStatusCode.OK);

        var group = await GroupAsync(honey);
        var before = (await brand.Client.GetExpectingOkAsync($"/api/v1/product-groups/{group}")).Text("version");
        await SetAsync(brand.Client, old, Oil, null, HttpStatusCode.NotFound);
        await SetAsync(brand.Client, honey, Honey, null, HttpStatusCode.OK);
        Assert.Equal(Honey, await BarcodeAsync(brand, honey));
        Assert.NotEqual(before, (await brand.Client.GetExpectingOkAsync($"/api/v1/product-groups/{group}")).Text("version"));
    }

    [IntegrationFact]
    public async Task OnlyPeopleWhoCanChangeProductsInThatBrand()
    {
        var brand = await factory.CreateBrandAsync("barcode-who");
        var honey = await SizeAsync(brand, "Forest honey", null);
        var counts = await factory.MemberAsync(brand, "inventory", "edit");
        await SetAsync(counts, honey, Honey, null, HttpStatusCode.Forbidden);

        var other = await factory.CreateBrandAsync("barcode-other");
        await SetAsync(other.Client, honey, Honey, null, HttpStatusCode.NotFound);
        // The same pack can be sold by two brands.
        var theirs = await SizeAsync(other, "Their honey", null);
        await SetAsync(other.Client, theirs, Honey, null, HttpStatusCode.OK);
        await SetAsync(brand.Client, honey, Honey, null, HttpStatusCode.OK);
    }

    private static Task<JsonElement> SetAsync(HttpClient client, Guid size, string barcode, string? replaces, HttpStatusCode expected) =>
        client.SendExpectingAsync(HttpMethod.Put, $"/api/v1/stock/sizes/{size}/barcode", new { barcode, replaces }, expected);

    private static async Task<string?> BarcodeAsync(TestFarm brand, Guid size) =>
        (await brand.Client.GetExpectingOkAsync($"/api/v1/stock/sizes/{size}")).GetProperty("size").GetProperty("barcode").GetString();

    private static Task<Guid> GroupAsync(Guid size) =>
        IntegrationDatabase.ScalarAsync<Guid>("select group_id from public.products where id = @id", ("id", size));
}
