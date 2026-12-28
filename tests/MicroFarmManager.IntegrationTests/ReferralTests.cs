using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// Referrals and trials are off for new brands, so these switch them on for each test and off again
/// after it. BrandSignupTests covers a code sent while they're off.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class ReferralTests(ApiFactory factory) : IAsyncLifetime
{
    public Task InitializeAsync() => SwitchAsync(true);

    public Task DisposeAsync() => SwitchAsync(false);

    private static Task SwitchAsync(bool on) => IntegrationDatabase.ExecuteAsync(
        "update public.platform_settings set referral_enabled = @on, trial_enabled = @on where id = 1", ("on", on));

    [IntegrationFact]
    public async Task SummaryReturnsAStableCodeAndShareLink()
    {
        var farm = await factory.CreateFarmAsync("referrer");

        var first = await farm.Client.GetExpectingOkAsync("/api/v1/referrals");
        var second = await farm.Client.GetExpectingOkAsync("/api/v1/referrals");

        var code = first.Text("code");
        Assert.Matches("^[A-HJKMNP-Z2-9]{8}$", code);
        Assert.Equal(code, second.Text("code"));
        Assert.EndsWith($"/r/{code}", first.Text("shareUrl"));
        Assert.Equal(0, first.GetProperty("counts").GetProperty("total").GetInt32());
        Assert.Equal(14, first.GetProperty("rules").GetProperty("refereeBonusDays").GetInt32());
    }

    [IntegrationFact]
    public async Task ValidateIsPublicAndRejectsUnknownCodes()
    {
        var farm = await factory.CreateFarmAsync("validate");
        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/referrals")).Text("code");

        using var anonymous = factory.CreateClient();
        var found = await anonymous.GetExpectingOkAsync($"/api/v1/referrals/validate/{code.ToLowerInvariant()}");
        Assert.Equal(code, found.Text("code"));
        Assert.StartsWith("Integration validate", found.Text("farmName"));

        using var missing = await anonymous.GetAsync("/api/v1/referrals/validate/ZZZZZZZZ");
        await missing.AssertStatusAsync(HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task NewFarmWithAValidCodeIsLinkedAndGetsBonusTrialDays()
    {
        var referrer = await factory.CreateFarmAsync("referrer");
        var code = (await referrer.Client.GetExpectingOkAsync("/api/v1/referrals")).Text("code");

        var (status, organizationId) = await CreateOrganizationAsync("referee", code);

        Assert.Equal("applied", status);
        Assert.Equal(1, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.referrals where referee_org_id = @id and status = 'pending'", organizationId));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select trial_ends_at >= now() + interval '43 days' from public.subscriptions where organization_id = @id and status = 'trialing'",
            organizationId));

        var summary = await referrer.Client.GetExpectingOkAsync("/api/v1/referrals");
        Assert.Equal(1, summary.GetProperty("counts").GetProperty("pending").GetInt32());
        Assert.Equal("link", summary.GetProperty("referrals")[0].Text("source"));
    }

    [IntegrationFact]
    public async Task UnknownCodeStillCreatesTheFarmWithoutAReferral()
    {
        var (status, organizationId) = await CreateOrganizationAsync("invalid", "NOPE2345");

        Assert.Equal("invalid", status);
        Assert.Equal(0, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.referrals where referee_org_id = @id", organizationId));
    }

    [IntegrationFact]
    public async Task OwnerCannotReferTheirOwnSecondFarm()
    {
        var referrer = await factory.CreateFarmAsync("self");
        var code = (await referrer.Client.GetExpectingOkAsync("/api/v1/referrals")).Text("code");

        var (status, organizationId) = await CreateOrganizationAsync("self-second", code, referrer.UserId, referrer.Email);

        Assert.Equal("self", status);
        Assert.Equal(0, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.referrals where referee_org_id = @id", organizationId));
    }

    [IntegrationFact]
    public async Task InvitesAreDeduplicatedAndValidated()
    {
        var farm = await factory.CreateFarmAsync("invites");

        var sent = await farm.Client.PostExpectingAsync("/api/v1/referrals/invites", new
        {
            emails = new[] { "Grower@Example.com", "grower@example.com", "other@example.com", farm.Email },
        }, HttpStatusCode.OK);
        Assert.Equal(["grower@example.com", "other@example.com"], Strings(sent.GetProperty("sent")));
        Assert.Contains(farm.Email.ToLowerInvariant(), Strings(sent.GetProperty("skipped")));

        var again = await farm.Client.PostExpectingAsync("/api/v1/referrals/invites", new
        {
            emails = new[] { "grower@example.com" },
        }, HttpStatusCode.OK);
        Assert.Empty(Strings(again.GetProperty("sent")));

        using var invalid = await farm.Client.PostAsJsonAsync("/api/v1/referrals/invites", new { emails = new[] { "not-an-email" } });
        await invalid.AssertStatusAsync(HttpStatusCode.BadRequest);

        var summary = await farm.Client.GetExpectingOkAsync("/api/v1/referrals");
        Assert.Equal(2, summary.GetProperty("invites").GetArrayLength());
    }

    [IntegrationFact]
    public async Task OnlyOwnersAndManagersCanUseReferrals()
    {
        var farm = await factory.CreateFarmAsync("referral-access");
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
        using var summary = await driver.GetAsync("/api/v1/referrals");
        await summary.AssertStatusAsync(HttpStatusCode.Forbidden);
        using var invites = await driver.PostAsJsonAsync("/api/v1/referrals/invites", new { emails = new[] { "friend@example.com" } });
        await invites.AssertStatusAsync(HttpStatusCode.Forbidden);
    }

    private async Task<(string? Status, Guid OrganizationId)> CreateOrganizationAsync(
        string label,
        string code,
        Guid? userId = null,
        string? email = null)
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        email ??= $"{label}-{suffix}@integration.test";
        var user = userId ?? await IntegrationDatabase.CreateAuthUserAsync(email);

        using var client = factory.CreateClient(TestTokens.Issue(user, email));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/onboarding/organization")
        {
            Content = JsonContent.Create(new
            {
                name = $"Integration {label} {suffix}",
                slug = $"{label}-{suffix}",
                timezone = "Asia/Kolkata",
                currency = "INR",
                measurementSystem = "metric",
                country = "IN",
                referralCode = code,
                referralSource = "link",
            }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        using var response = await client.SendAsync(request);
        await response.AssertStatusAsync(HttpStatusCode.Created);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        var status = root.TryGetProperty("referralStatus", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        return (status, root.GetProperty("organizationId").GetGuid());
    }

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!).ToArray();
}
