using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class TenantMissingTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task SomeoneWithoutAFarmGetsNotFoundForAnUnknownRouteButForbiddenForAFarmRoute()
    {
        var email = $"nofarm-{Guid.NewGuid():N}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using var client = factory.CreateClient(TestTokens.Issue(userId, email));

        using var unknown = await client.GetAsync("/api/v1/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        using var orders = await client.GetAsync("/api/v1/orders");
        Assert.Equal(HttpStatusCode.Forbidden, orders.StatusCode);
        Assert.Contains("tenant_missing", await orders.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var me = await client.GetAsync("/api/v1/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }
}
