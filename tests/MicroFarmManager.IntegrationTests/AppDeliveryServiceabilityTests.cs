using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class AppDeliveryServiceabilityTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task CoverageUsesTheFarmsCurrentActiveDeliveryAreas()
    {
        var farm = await factory.CreateFarmAsync("pincode");
        var otherFarm = await factory.CreateFarmAsync("pincode-other");
        await ActivateAppAsync(farm);
        using var customer = await CreateCustomerAsync(farm);

        await AssertCoverageAsync(customer, farm, "500089", false);

        var areaId = await CreateAreaAsync(farm, "500089");
        await CreateAreaAsync(otherFarm, "500090");

        await AssertCoverageAsync(customer, farm, " 500089 ", true);
        await AssertCoverageAsync(customer, farm, "500088", false);
        await AssertCoverageAsync(customer, farm, "500090", false);

        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/delivery-zones/{areaId}",
            new { isActive = false }, HttpStatusCode.OK);
        await AssertCoverageAsync(customer, farm, "500089", false);
    }

    [IntegrationFact]
    public async Task CoverageRequiresSignInProfileAndMembershipInAnActiveBrandedApp()
    {
        var farm = await factory.CreateFarmAsync("pincode-access");
        var url = $"{PathFor(farm)}?scope=branded&pincode=500089";
        using var customer = await CreateCustomerAsync(farm);
        using var anonymous = factory.CreateClient();
        await AssertStatusAsync(anonymous, url, HttpStatusCode.Unauthorized);
        await AssertStatusAsync(customer, url, HttpStatusCode.NotFound);

        await ActivateAppAsync(farm);
        using var noMembership = await CreateCustomerAsync();
        await AssertStatusAsync(noMembership, url, HttpStatusCode.Forbidden);

        using var noProfile = await CreateCustomerAsync(hasProfile: false);
        await AssertStatusAsync(noProfile, url, HttpStatusCode.Conflict);
        await AssertStatusAsync(customer, $"/api/v1/app/{Guid.NewGuid()}/delivery-serviceability?scope=branded&pincode=500089",
            HttpStatusCode.NotFound);
    }

    [IntegrationTheory]
    [InlineData("scope=branded", "pincode")]
    [InlineData("scope=branded&pincode=50089", "pincode")]
    [InlineData("scope=branded&pincode=5000890", "pincode")]
    [InlineData("scope=branded&pincode=500%20089", "pincode")]
    [InlineData("scope=branded&pincode=50008A", "pincode")]
    [InlineData("scope=branded&pincode=५०००८९", "pincode")]
    [InlineData("scope=shiso&pincode=500089", "scope")]
    [InlineData("pincode=500089", "scope")]
    public async Task CoverageRejectsInvalidQueries(string query, string field)
    {
        using var customer = factory.CreateClient(TestTokens.Issue(Guid.NewGuid(), "pincode-validation@example.test"));
        using var response = await customer.GetAsync($"/api/v1/app/{Guid.NewGuid()}/delivery-serviceability?{query}");
        await response.AssertStatusAsync(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("errors").TryGetProperty(field, out _));
    }

    private static string PathFor(TestFarm farm) => $"/api/v1/app/{farm.OrganizationId}/delivery-serviceability";

    private static Task ActivateAppAsync(TestFarm farm) => IntegrationDatabase.ExecuteAsync(
        "update public.organizations set branded_app_status = 'active' where id = @id", ("id", farm.OrganizationId));

    private static async Task<Guid> CreateAreaAsync(TestFarm farm, string pincode)
    {
        var area = await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name = "Local deliveries",
            deliveryDays = new[] { 1, 4 },
            postalCodes = new[] { pincode },
        }, HttpStatusCode.Created);
        return area.Id();
    }

    private async Task<HttpClient> CreateCustomerAsync(TestFarm? farm = null, bool hasProfile = true)
    {
        var email = $"pincode-{Guid.NewGuid():N}@example.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        if (hasProfile)
        {
            var phone = $"+919{Random.Shared.NextInt64(0, 1_000_000_000):000000000}";
            await IntegrationDatabase.ExecuteAsync("""
                insert into public.shiso_customers (user_id, name, phone, email)
                values (@id, 'Asha Rao', @phone, @email)
                """, ("id", userId), ("phone", phone), ("email", email));
        }

        if (farm is not null)
        {
            await IntegrationDatabase.ExecuteAsync("insert into public.app_accounts (user_id, app_id) values (@id, @app)",
                ("id", userId), ("app", $"branded:{farm.OrganizationId:D}"));
        }

        return factory.CreateClient(TestTokens.Issue(userId, email));
    }

    private static async Task AssertCoverageAsync(HttpClient customer, TestFarm farm, string pincode, bool expected)
    {
        using var response = await customer.GetAsync($"{PathFor(farm)}?scope=branded&pincode={Uri.EscapeDataString(pincode)}");
        await response.AssertStatusAsync(HttpStatusCode.OK);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(expected, result.GetProperty("serviceable").GetBoolean());
    }

    private static async Task AssertStatusAsync(HttpClient client, string url, HttpStatusCode status)
    {
        using var response = await client.GetAsync(url);
        await response.AssertStatusAsync(status);
    }
}
