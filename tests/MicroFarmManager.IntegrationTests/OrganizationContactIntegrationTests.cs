using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class OrganizationContactIntegrationTests(ApiFactory factory)
{
    private const string Organization = "/api/v1/organization";

    [IntegrationFact]
    public async Task FarmContactDetailsAreStoredOnTheOrganizationAndCanBeCleared()
    {
        var farm = await factory.CreateFarmAsync("org-contact");
        var client = farm.Client;

        await client.SendExpectingAsync(HttpMethod.Patch, Organization, new { contactPhone = "call me" }, HttpStatusCode.BadRequest);
        await client.SendExpectingAsync(HttpMethod.Patch, Organization, new { contactEmail = "not-an-email" }, HttpStatusCode.BadRequest);
        await client.SendExpectingAsync(HttpMethod.Patch, Organization, new { taxId = "#?" }, HttpStatusCode.BadRequest);
        await client.SendExpectingAsync(HttpMethod.Patch, Organization, new { tagline = new string('a', 121) }, HttpStatusCode.BadRequest);

        var saved = await client.SendExpectingAsync(
            HttpMethod.Patch,
            Organization,
            new
            {
                tagline = " Fresh microgreens from Manikonda ",
                contactPhone = "+91 98765 43210",
                contactEmail = " Orders@GreenFarm.in ",
                taxId = "36abcde1234f1z5",
            },
            HttpStatusCode.OK);
        Assert.Equal("Fresh microgreens from Manikonda", saved.Text("tagline"));
        Assert.Equal("+91 98765 43210", saved.Text("contactPhone"));
        Assert.Equal("orders@greenfarm.in", saved.Text("contactEmail"));
        Assert.Equal("36ABCDE1234F1Z5", saved.Text("taxId"));

        var reloaded = await client.GetExpectingOkAsync(Organization);
        Assert.Equal("36ABCDE1234F1Z5", reloaded.Text("taxId"));

        var untouched = await client.SendExpectingAsync(HttpMethod.Patch, Organization, new { name = "Green Farm" }, HttpStatusCode.OK);
        Assert.Equal("+91 98765 43210", untouched.Text("contactPhone"));

        var cleared = await client.SendExpectingAsync(HttpMethod.Patch, Organization, new { tagline = "", taxId = "" }, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("tagline").ValueKind);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("taxId").ValueKind);
        Assert.Equal("orders@greenfarm.in", cleared.Text("contactEmail"));
    }
}
