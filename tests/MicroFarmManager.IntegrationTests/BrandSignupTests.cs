using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>What a new brand gets when it finishes sign-up, and what only a grower gets.</summary>
[Collection(ApiCollection.Name)]
public sealed class BrandSignupTests(ApiFactory factory)
{
    private const string Complete = "/api/v1/onboarding/complete";

    /// <summary>Crops a grower picked. A brand that doesn't grow never gets them, even if they are sent.</summary>
    private static readonly object Crops = new
    {
        selected = new Dictionary<string, string[]> { ["microgreens"] = ["amaranth"] },
        custom = new Dictionary<string, string[]> { ["herbs"] = ["Lemon Balm"] },
    };

    [IntegrationFact]
    public async Task ASkincareBrandGetsNothingForGrowingAndNoLimits()
    {
        var person = await NewPersonAsync("skincare");
        var brand = await FinishAsync(person, sells: ["beauty"], sellsOn: ["website", "instagram"], whatsappNumber: "098765 43210");

        Assert.Empty((await brand.Client.GetExpectingOkAsync("/api/v1/me")).GetProperty("modules").EnumerateArray());
        Assert.Equal(0, await CountAsync("crops", brand));
        Assert.Equal(0, await CountAsync("facility_zones", brand));
        Assert.Equal(0, await CountAsync("racks", brand));
        Assert.Equal(0, await CountAsync("shelves", brand));

        var organization = await brand.Client.GetExpectingOkAsync("/api/v1/organization");
        Assert.Equal("+919876543210", organization.Text("contactPhone"));
        Assert.Equal("INR", organization.Text("currency"));
        Assert.Equal("beauty", Assert.Single(organization.GetProperty("sells").EnumerateArray()).GetString());
        var location = Assert.Single((await brand.Client.GetExpectingOkAsync("/api/v1/facilities")).EnumerateArray());
        Assert.Equal("Main location", location.Text("name"));
        Assert.Equal("Hyderabad", location.Text("city"));

        Assert.Equal(
            """{"crops": null, "sells": ["beauty"], "sellsOn": ["website", "instagram"]}""",
            await IntegrationDatabase.ScalarAsync<string>(
                "select onboarding_details::text from public.organizations where id = @id", brand.OrganizationId));

        // The old free plan allowed one person.
        for (var i = 0; i < 3; i++)
        {
            await brand.Client.PostExpectingAsync("/api/v1/organization/members", new
            {
                email = $"packer-{Guid.NewGuid():N}@integration.test",
                displayName = "Packer",
                areas = new Dictionary<string, string> { ["pack"] = "edit" },
            }, HttpStatusCode.Created);
        }
    }

    [IntegrationFact]
    public async Task AGrowerGetsFarmingItsCropsAndOneGrowingSpace()
    {
        var person = await NewPersonAsync("grower");
        var brand = await FinishAsync(person, sells: ["food", "growing"]);

        Assert.Equal(
            ["farm"],
            (await brand.Client.GetExpectingOkAsync("/api/v1/me")).GetProperty("modules").EnumerateArray().Select(m => m.GetString()!));
        Assert.Equal(2, await CountAsync("crops", brand));
        Assert.Equal(1, await CountAsync("facility_zones", brand));
        Assert.Equal(1, await CountAsync("racks", brand));
        Assert.Equal(1, await CountAsync("shelves", brand));
    }

    [IntegrationFact]
    public async Task SwitchingFarmingOnLaterAddsTheGrowingSpaceOnce()
    {
        var brand = await FinishAsync(await NewPersonAsync("later"), sells: ["home"]);
        Assert.Equal(0, await CountAsync("facility_zones", brand));

        foreach (var enabled in new[] { true, false, true })
        {
            await brand.Client.SendExpectingAsync(
                HttpMethod.Put, "/api/v1/organization/modules/farm", new { enabled }, HttpStatusCode.OK);
        }

        Assert.Equal(1, await CountAsync("facility_zones", brand));
        Assert.Equal(1, await CountAsync("shelves", brand));
    }

    [IntegrationFact]
    public async Task ABadAnswerIsRefusedAndCreatesNothing()
    {
        var person = await NewPersonAsync("refused");
        var bad = new (string Field, object Body)[]
        {
            ("Sells", Body(person, sells: ["weapons"])),
            ("Sells", Body(person, sells: [])),
            ("SellsOn", Body(person, sellsOn: ["amazon"])),
            ("WhatsappNumber", Body(person, whatsappNumber: "98765 4321")),
            ("Farm.Name", Body(person, name: " ")),
            ("Farm.Handle", Body(person, handle: "")),
            ("Farm.Handle", Body(person, handle: "Not An Address!")),
        };

        foreach (var (field, body) in bad)
        {
            var problem = await person.Client.PostExpectingAsync(Complete, body, HttpStatusCode.BadRequest);
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), $"{field}: {problem}");
        }

        Assert.Equal(0, await MembershipsAsync(person));
    }

    /// <summary>The answer to the first try can be lost on the way back, so a second one must find the same brand.</summary>
    [IntegrationFact]
    public async Task TryingAgainKeepsOneBrand()
    {
        var person = await NewPersonAsync("again");
        var first = await FinishAsync(person);
        var second = await FinishAsync(person);

        Assert.Equal(first.OrganizationId, second.OrganizationId);
        Assert.Equal(1, await MembershipsAsync(person));
    }

    [IntegrationFact]
    public async Task AReferralCodeGivesNothingWhileReferralsAreOff()
    {
        var referrer = await factory.CreateBrandAsync("referrer-off");
        var code = (await referrer.Client.GetExpectingOkAsync("/api/v1/referrals")).Text("code");
        var person = await NewPersonAsync("referred");

        var result = await person.Client.PostExpectingAsync(Complete, Body(person, referralCode: code), HttpStatusCode.OK);

        Assert.Equal("disabled", result.Text("referralStatus"));
        var id = result.GetProperty("organizationId").GetGuid();
        Assert.Equal(0, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.referrals where referee_org_id = @id", id));
        Assert.Equal(0, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.subscriptions where organization_id = @id and trial_ends_at is not null", id));
    }

    [IntegrationFact]
    public async Task TheSignUpPageOnlyNeedsTheNameAndWhetherSetupIsDone()
    {
        var person = await NewPersonAsync("state");
        await IntegrationDatabase.ExecuteAsync(
            """update auth.users set raw_user_meta_data = '{"full_name": " Priya Rao ", "avatar_url": "keep"}' where id = @id""",
            ("id", person.UserId));

        var before = await person.Client.GetExpectingOkAsync("/api/v1/onboarding");
        Assert.False(before.GetProperty("isCompleted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("organizationId").ValueKind);
        Assert.Equal("Priya Rao", before.GetProperty("profile").Text("fullName"));
        Assert.Equal(person.Email, before.GetProperty("profile").Text("email"));

        // No name is sent, so the saved one stays.
        await person.Client.PostExpectingAsync(Complete, Body(person, fullName: null), HttpStatusCode.OK);

        var after = await person.Client.GetExpectingOkAsync("/api/v1/onboarding");
        Assert.True(after.GetProperty("isCompleted").GetBoolean());
        Assert.Equal("Priya Rao", after.GetProperty("profile").Text("fullName"));
        Assert.Equal("keep", await IntegrationDatabase.ScalarAsync<string>(
            "select raw_user_meta_data ->> 'avatar_url' from auth.users where id = @id", person.UserId));
    }

    private sealed record Person(Guid UserId, string Email, string Handle, HttpClient Client);

    /// <summary>Someone who has signed up but has no brand yet.</summary>
    private async Task<Person> NewPersonAsync(string label)
    {
        var handle = $"{label}-{Guid.NewGuid().ToString("N")[..12]}";
        var email = $"{handle}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        return new Person(userId, email, handle, factory.CreateClient(TestTokens.Issue(userId, email)));
    }

    private static object Body(
        Person person,
        string[]? sells = null,
        string[]? sellsOn = null,
        string? whatsappNumber = null,
        string name = "Anvi",
        string? handle = null,
        string? referralCode = null,
        string? fullName = "Priya Rao") => new
        {
            profile = new { fullName },
            farm = new
            {
                name,
                handle = handle ?? person.Handle,
                timezone = "Asia/Kolkata",
                countryCode = "IN",
                units = "metric",
                city = "Hyderabad",
            },
            crops = Crops,
            currency = "INR",
            referralCode,
            referralSource = referralCode is null ? null : "link",
            sells = sells ?? ["food"],
            sellsOn = sellsOn ?? [],
            whatsappNumber,
        };

    private async Task<TestFarm> FinishAsync(
        Person person, string[]? sells = null, string[]? sellsOn = null, string? whatsappNumber = null)
    {
        var saved = await person.Client.PostExpectingAsync(Complete, Body(person, sells, sellsOn, whatsappNumber), HttpStatusCode.OK);
        var organizationId = saved.GetProperty("organizationId").GetGuid();
        var membershipId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.organization_memberships where organization_id = @id", organizationId);
        return new TestFarm(person.UserId, person.Email, organizationId, membershipId, null,
            factory.CreateClient(TestTokens.Issue(person.UserId, person.Email, organizationId, membershipId)));
    }

    private static Task<long> CountAsync(string table, TestFarm brand) => IntegrationDatabase.ScalarAsync<long>(
        $"select count(*) from public.{table} where organization_id = @id", brand.OrganizationId);

    private static Task<long> MembershipsAsync(Person person) => IntegrationDatabase.ScalarAsync<long>(
        "select count(*) from public.organization_memberships where user_id = @id", person.UserId);
}
