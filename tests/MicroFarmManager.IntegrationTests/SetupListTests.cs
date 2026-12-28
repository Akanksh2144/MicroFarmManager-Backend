using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>The "Get ready to sell" list: ticks come from real records, and only hiding is stored.</summary>
[Collection(ApiCollection.Name)]
public sealed class SetupListTests(ApiFactory factory)
{
    private const string SetupList = "/api/v1/organization/setup-list";

    [IntegrationFact]
    public async Task EachStepTicksWhenItIsReallyDone()
    {
        var brand = await factory.CreateBrandAsync("setup");
        var other = await factory.CreateBrandAsync("setup-other");
        Assert.Empty(await DoneAsync(brand));

        await brand.Client.PostExpectingAsync("/api/v1/products", new
        {
            name = "Rose face cream",
            productType = "other",
            unitPrice = 499m,
        }, HttpStatusCode.Created);
        Assert.Equal(["product"], await DoneAsync(brand));

        await brand.Client.SendExpectingAsync(
            HttpMethod.Patch, "/api/v1/organization", new { logoUrl = "https://cdn.integration.test/logo.png" }, HttpStatusCode.OK);
        Assert.Equal(["logo", "product"], await DoneAsync(brand));

        // An area with no PIN code covers nobody, so checkout would still refuse every order.
        await brand.Client.PostExpectingAsync("/api/v1/delivery-zones", new { name = "Empty area" }, HttpStatusCode.Created);
        Assert.Equal(["logo", "product"], await DoneAsync(brand));
        await brand.AddDeliveryAreaAsync("500033");
        Assert.Equal(["delivery", "logo", "product"], await DoneAsync(brand));

        await brand.Client.SendExpectingAsync(
            HttpMethod.Put,
            "/api/v1/integrations/razorpay",
            new { keyId = FakeRazorpayClient.NewKeyId(), keySecret = FakeRazorpayClient.ValidSecret },
            HttpStatusCode.OK);
        Assert.Equal(["delivery", "logo", "payments", "product"], await DoneAsync(brand));

        await InviteAsync(brand);
        Assert.Equal(["delivery", "logo", "payments", "product", "team"], await DoneAsync(brand));

        Assert.Empty(await DoneAsync(other));
    }

    [IntegrationFact]
    public async Task HidingTheListIsRememberedAndCanBeUndone()
    {
        var brand = await factory.CreateBrandAsync("setup-hide");
        var other = await factory.CreateBrandAsync("setup-show");

        await HideAsync(brand, true);
        Assert.True(await HiddenAsync(brand));
        Assert.False(await HiddenAsync(other));

        await HideAsync(brand, false);
        Assert.False(await HiddenAsync(brand));
    }

    [IntegrationFact]
    public async Task OnlyPeopleWhoManageTheBrandCanUseTheList()
    {
        var brand = await factory.CreateBrandAsync("setup-access");
        var (email, membershipId) = await InviteAsync(brand);
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{membershipId}/accept", new { }, HttpStatusCode.OK);
        }

        using var packer = factory.CreateClient(TestTokens.Issue(userId, email, brand.OrganizationId, membershipId));
        await packer.SendExpectingAsync(HttpMethod.Get, SetupList, null, HttpStatusCode.Forbidden);
        await packer.SendExpectingAsync(HttpMethod.Put, SetupList, new { hidden = true }, HttpStatusCode.Forbidden);
        Assert.False(await HiddenAsync(brand));

        await brand.Client.SendExpectingAsync(HttpMethod.Put, SetupList, new { }, HttpStatusCode.BadRequest);
        Assert.False(await HiddenAsync(brand));
    }

    /// <summary>The steps that are done, in alphabetical order.</summary>
    private static async Task<string[]> DoneAsync(TestFarm brand) =>
        [.. (await brand.Client.GetExpectingOkAsync(SetupList)).EnumerateObject()
            .Where(step => step.Name != "hidden" && step.Value.ValueKind == JsonValueKind.True)
            .Select(step => step.Name)
            .Order(StringComparer.Ordinal)];

    private static async Task<bool> HiddenAsync(TestFarm brand) =>
        (await brand.Client.GetExpectingOkAsync(SetupList)).GetProperty("hidden").GetBoolean();

    private static Task HideAsync(TestFarm brand, bool hidden) =>
        brand.Client.SendExpectingAsync(HttpMethod.Put, SetupList, new { hidden }, HttpStatusCode.NoContent);

    private static async Task<(string Email, Guid MembershipId)> InviteAsync(TestFarm brand)
    {
        var email = $"packer-{Guid.NewGuid():N}@integration.test";
        var invite = await brand.Client.PostExpectingAsync("/api/v1/organization/members", new
        {
            email,
            displayName = "Packer",
            areas = new Dictionary<string, string> { ["pack"] = "edit" },
        }, HttpStatusCode.Created);
        return (email, invite.Id());
    }
}
