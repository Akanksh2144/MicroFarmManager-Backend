using System.Net;
using System.Net.Http.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class OnboardingHandleTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task HandleAvailabilityReportsTakenInvalidAndFreeHandles()
    {
        var owner = await factory.CreateFarmAsync("handles");
        var other = await factory.CreateFarmAsync("handles");
        var ownSlug = await IntegrationDatabase.ScalarAsync<string>(
            "select slug from public.organizations where id = @id", owner.OrganizationId);

        var taken = await other.Client.GetExpectingOkAsync($"/api/v1/onboarding/handle-availability?handle={ownSlug}");
        Assert.False(taken.GetProperty("available").GetBoolean());
        Assert.Equal("taken", taken.GetProperty("reason").GetString());

        var own = await owner.Client.GetExpectingOkAsync($"/api/v1/onboarding/handle-availability?handle={ownSlug}");
        Assert.True(own.GetProperty("available").GetBoolean());

        var invalid = await owner.Client.GetExpectingOkAsync("/api/v1/onboarding/handle-availability?handle=Bad--Handle");
        Assert.False(invalid.GetProperty("available").GetBoolean());
        Assert.Equal("invalid", invalid.GetProperty("reason").GetString());

        var free = await owner.Client.GetExpectingOkAsync(
            $"/api/v1/onboarding/handle-availability?handle=free-{Guid.NewGuid():N}");
        Assert.True(free.GetProperty("available").GetBoolean());
    }

    [IntegrationFact]
    public async Task SomeoneWithoutAFarmYetCanCheckAHandle()
    {
        var existing = await factory.CreateFarmAsync("prefarm");
        var slug = await IntegrationDatabase.ScalarAsync<string>(
            "select slug from public.organizations where id = @id", existing.OrganizationId);
        var email = $"prefarm-{Guid.NewGuid():N}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using var client = factory.CreateClient(TestTokens.Issue(userId, email));

        var taken = await client.GetExpectingOkAsync($"/api/v1/onboarding/handle-availability?handle={slug}");
        Assert.False(taken.GetProperty("available").GetBoolean());
    }

    [IntegrationFact]
    public async Task ATakenHandleIsExplainedInPlainWords()
    {
        var existing = await factory.CreateFarmAsync("taken");
        var slug = await IntegrationDatabase.ScalarAsync<string>(
            "select slug from public.organizations where id = @id", existing.OrganizationId);

        var email = $"taken-{Guid.NewGuid():N}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using var client = factory.CreateClient(TestTokens.Issue(userId, email));

        using var response = await client.PostAsJsonAsync("/api/v1/onboarding/complete", new
        {
            profile = new { fullName = "Taken Owner", email, emailConfirmed = true, phone = "", role = "owner" },
            farm = new { name = "Taken Farm", handle = slug, timezone = "Asia/Kolkata", countryCode = "IN", units = "metric", city = "" },
            crops = new { types = Array.Empty<string>(), selected = new Dictionary<string, string[]>(), custom = new Dictionary<string, string[]>() },
            personalize = new { setup = (string?)null, weekly = new Dictionary<string, int>(), channels = Array.Empty<string>(), referral = (string?)null, skipped = true },
            path = "create",
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("farm handle is already taken", await response.Content.ReadAsStringAsync());
    }
}
