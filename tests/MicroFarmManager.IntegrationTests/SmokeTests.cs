using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class SmokeTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task HealthReportsTheDatabaseAsConnected()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health");

        await response.AssertStatusAsync(HttpStatusCode.OK);
        Assert.Contains("\"connected\"", await response.Content.ReadAsStringAsync());
    }

    [IntegrationFact]
    public async Task RequestsWithoutATokenAreRejected()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/v1/customers");

        await response.AssertStatusAsync(HttpStatusCode.Unauthorized);
    }

    [IntegrationFact]
    public async Task OnboardedOwnerSeesTheirOrganization()
    {
        var farm = await factory.CreateFarmAsync("onboard");

        using var me = await farm.Client.GetAsync("/api/v1/me");
        using var organization = await farm.Client.GetAsync("/api/v1/organization");

        await me.AssertStatusAsync(HttpStatusCode.OK);
        Assert.Contains(farm.OrganizationId.ToString(), await me.Content.ReadAsStringAsync());
        await organization.AssertStatusAsync(HttpStatusCode.OK);
        Assert.Contains(farm.OrganizationId.ToString(), await organization.Content.ReadAsStringAsync());
    }
}
