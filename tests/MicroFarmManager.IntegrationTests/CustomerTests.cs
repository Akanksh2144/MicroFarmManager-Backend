using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class CustomerTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task CreatedCustomerCanBeReadBack()
    {
        var farm = await factory.CreateFarmAsync("customer");

        var customerId = await CreateCustomerAsync(farm, "Green Bowl Cafe");
        using var response = await farm.Client.GetAsync($"/api/v1/customers/{customerId}");

        await response.AssertStatusAsync(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Green Bowl Cafe", body);
        Assert.Contains("\"cust-001\"", body);
    }

    [IntegrationFact]
    public async Task AnotherFarmCannotSeeTheCustomer()
    {
        var owner = await factory.CreateFarmAsync("owner");
        var outsider = await factory.CreateFarmAsync("outsider");
        var customerId = await CreateCustomerAsync(owner, "Private Customer");

        using var direct = await outsider.Client.GetAsync($"/api/v1/customers/{customerId}");
        using var list = await outsider.Client.GetAsync("/api/v1/customers");

        await direct.AssertStatusAsync(HttpStatusCode.NotFound);
        await list.AssertStatusAsync(HttpStatusCode.OK);
        Assert.DoesNotContain(customerId.ToString(), await list.Content.ReadAsStringAsync());
    }

    [IntegrationFact]
    public async Task UpdatingACustomerRecordsWhoChangedIt()
    {
        var farm = await factory.CreateFarmAsync("customeraudit");
        var customerId = await CreateCustomerAsync(farm, "Audit Cafe");
        await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}");

        await farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/customers/{customerId}", new { name = "Audit Bistro" }, HttpStatusCode.OK);

        Assert.Equal(farm.UserId.ToString(), await IntegrationDatabase.ScalarAsync<string>(
            "select coalesce(updated_by_user_id::text, 'none') from public.customers where id = @id", customerId));
    }

    private static async Task<Guid> CreateCustomerAsync(TestFarm farm, string name)
    {
        using var response = await farm.Client.PostAsJsonAsync("/api/v1/customers", new
        {
            name,
            accountNumber = "CUST-001",
            customerType = "restaurant",
            currency = "INR",
            deliveryCountry = "IN",
            deliveryAddressLine1 = "12 MG Road",
            deliveryCity = "Bengaluru",
            deliveryPostalCode = "560001",
        });

        await response.AssertStatusAsync(HttpStatusCode.Created);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("id").GetGuid();
    }
}
