using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BrandedBannerTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task ActiveFarmReturnsOnlyBrandedBannersInOrder()
    {
        var farm = await factory.CreateFarmAsync("branded-banners");
        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set branded_app_status = 'active' where id = @id",
            ("id", farm.OrganizationId));

        var productId = await farm.CreateProductAsync(await farm.CreateCropAsync());
        await farm.Client.PostExpectingAsync("/api/v1/storefront/categories", new
        {
            name = "Greens",
            publishShiso = false,
            publishBranded = true,
            productIds = new[] { productId },
        }, HttpStatusCode.NoContent);
        var categoryId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.storefront_categories where organization_id = @id order by created_at desc limit 1",
            farm.OrganizationId);

        await PostBannerAsync(farm, "https://example.com/shiso-only.jpg", publishShiso: true, publishBranded: false, "none", null, null);
        await PostBannerAsync(farm, "https://example.com/product.jpg", publishShiso: false, publishBranded: true, "product", productId, null);
        await PostBannerAsync(farm, "https://example.com/category.jpg", publishShiso: true, publishBranded: true, "category", null, categoryId);

        using var anonymous = factory.CreateClient();
        var banners = await anonymous.GetExpectingOkAsync($"/api/v1/branded/{farm.OrganizationId}/banners");

        Assert.Equal(2, banners.GetArrayLength());
        Assert.Equal("product", banners[0].Text("destination"));
        Assert.Equal("https://example.com/product.jpg", banners[0].Text("publicUrl"));
        Assert.Equal(productId, banners[0].GetProperty("productId").GetGuid());
        Assert.Equal(JsonValueKind.Null, banners[0].GetProperty("categoryId").ValueKind);
        Assert.Equal("category", banners[1].Text("destination"));
        Assert.Equal("https://example.com/category.jpg", banners[1].Text("publicUrl"));
        Assert.Equal(JsonValueKind.Null, banners[1].GetProperty("productId").ValueKind);
        Assert.Equal(categoryId, banners[1].GetProperty("categoryId").GetGuid());

        foreach (var banner in banners.EnumerateArray())
        {
            var names = banner.EnumerateObject().Select(property => property.Name).ToArray();
            Assert.Equal(["id", "publicUrl", "destination", "productId", "categoryId"], names);
        }
    }

    [IntegrationFact]
    public async Task InactiveFarmIsNotFoundEvenWhenABrandedRowExists()
    {
        var farm = await factory.CreateFarmAsync("branded-off");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.storefront_banners
                (organization_id, storage_path, public_url, sort_order, publish_shiso, publish_branded, destination)
            values (@id, @path, 'https://example.com/hidden.jpg', 1, false, true, 'none')
            """,
            ("id", farm.OrganizationId),
            ("path", $"{farm.OrganizationId}/{Guid.NewGuid():D}.jpg"));

        using var anonymous = factory.CreateClient();
        using var response = await anonymous.GetAsync($"/api/v1/branded/{farm.OrganizationId}/banners");
        await response.AssertStatusAsync(HttpStatusCode.NotFound);
    }

    private static Task PostBannerAsync(
        TestFarm farm,
        string publicUrl,
        bool publishShiso,
        bool publishBranded,
        string destination,
        Guid? productId,
        Guid? categoryId) =>
        farm.Client.PostExpectingAsync("/api/v1/storefront/banners", new
        {
            storagePath = $"{farm.OrganizationId}/{Guid.NewGuid():D}.jpg",
            publicUrl,
            publishShiso,
            publishBranded,
            destination,
            productId,
            categoryId,
        }, HttpStatusCode.NoContent);
}
