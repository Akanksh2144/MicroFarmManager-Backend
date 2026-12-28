using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
        var suggestions = taken.GetProperty("suggestions").EnumerateArray().Select(s => s.GetString()!).ToArray();
        Assert.Equal([$"{ownSlug}-shop", $"{ownSlug}-store", $"{ownSlug}-online"], suggestions);

        var own = await owner.Client.GetExpectingOkAsync($"/api/v1/onboarding/handle-availability?handle={ownSlug}");
        Assert.True(own.GetProperty("available").GetBoolean());

        var invalid = await owner.Client.GetExpectingOkAsync("/api/v1/onboarding/handle-availability?handle=Bad--Handle");
        Assert.False(invalid.GetProperty("available").GetBoolean());
        Assert.Equal("invalid", invalid.GetProperty("reason").GetString());

        var free = await owner.Client.GetExpectingOkAsync(
            $"/api/v1/onboarding/handle-availability?handle=free-{Guid.NewGuid():N}");
        Assert.True(free.GetProperty("available").GetBoolean());
        Assert.Empty(free.GetProperty("suggestions").EnumerateArray());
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
            sells = new[] { "food" },
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("web_address_taken", problem.Text("code"));
        Assert.Contains("web address is already taken", problem.Text("detail"), StringComparison.Ordinal);
    }
}
