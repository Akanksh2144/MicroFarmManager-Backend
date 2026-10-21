using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BillingSubscriptionTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task NewFarmGetsTheCommercialTrial()
    {
        var farm = await factory.CreateFarmAsync("billing-trial");

        var billing = await farm.Client.GetExpectingOkAsync("/api/v1/billing/subscription");

        Assert.Equal("commercial", billing.Text("planCode"));
        Assert.Equal("trialing", billing.Text("status"));
        Assert.True(DateTimeOffset.Parse(billing.Text("trialEndsAt")) > DateTimeOffset.UtcNow.AddDays(20));
    }

    [IntegrationFact]
    public async Task ExpiredTrialReadsAsFree()
    {
        var farm = await factory.CreateFarmAsync("billing-expired");
        await IntegrationDatabase.ExecuteAsync("""
            update public.subscriptions
            set trial_ends_at = now() - interval '1 day'
            where organization_id = @id and status = 'trialing'
            """, ("id", farm.OrganizationId));

        var billing = await farm.Client.GetExpectingOkAsync("/api/v1/billing/subscription");

        Assert.Equal("free", billing.Text("planCode"));
        Assert.Equal("none", billing.Text("status"));
    }

    [IntegrationFact]
    public async Task OtherFarmsCannotReadThisSubscription()
    {
        var farm = await factory.CreateFarmAsync("billing-home");
        var other = await factory.CreateFarmAsync("billing-other");

        var home = await farm.Client.GetExpectingOkAsync("/api/v1/billing/subscription");
        var theirs = await other.Client.GetExpectingOkAsync("/api/v1/billing/subscription");

        Assert.Equal("commercial", home.Text("planCode"));
        Assert.Equal("commercial", theirs.Text("planCode"));
        Assert.NotEqual(home.Text("organizationName"), theirs.Text("organizationName"));
    }

    [IntegrationFact]
    public async Task MemberWithoutBillingViewIsForbidden()
    {
        var farm = await factory.CreateFarmAsync("billing-forbidden");
        var email = $"driver-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await farm.Client.PostExpectingAsync("/api/v1/organization/members", new
        {
            email,
            displayName = "Driver",
            areas = new Dictionary<string, string> { ["deliveries"] = "edit" },
        }, HttpStatusCode.Created);
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{invite.Id()}/accept", new { }, HttpStatusCode.OK);
        }

        using var driver = factory.CreateClient(TestTokens.Issue(userId, email, farm.OrganizationId, invite.Id()));
        using var response = await driver.GetAsync("/api/v1/billing/subscription");
        await response.AssertStatusAsync(HttpStatusCode.Forbidden);
    }
}
