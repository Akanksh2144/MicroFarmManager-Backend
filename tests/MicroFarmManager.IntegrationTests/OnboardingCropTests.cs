using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class OnboardingCropTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task OnboardingCropsGetGrowDefaultsOnTheCrop()
    {
        var farm = await factory.CreateFarmAsync("crops");

        await farm.Client.PostExpectingAsync("/api/v1/onboarding/complete", new
        {
            profile = new { fullName = "Crop Owner", email = farm.Email, emailConfirmed = true, phone = "", role = "owner" },
            farm = new { name = "Crop Farm", handle = "", timezone = "Asia/Kolkata", countryCode = "IN", units = "metric", city = "" },
            crops = new
            {
                types = new[] { "microgreens", "herbs" },
                selected = new Dictionary<string, string[]> { ["microgreens"] = ["amaranth"] },
                custom = new Dictionary<string, string[]> { ["herbs"] = ["Lemon Balm"] },
            },
            personalize = new { setup = (string?)null, weekly = new Dictionary<string, int>(), channels = Array.Empty<string>(), referral = (string?)null, skipped = true },
        }, HttpStatusCode.OK);

        const string cropSql = """
            select c.seed_density_grams
            from public.crops c
            where c.organization_id = @id and c.name = '{0}'
            """;

        Assert.Equal(15m, await IntegrationDatabase.ScalarAsync<decimal>(string.Format(cropSql, "Amaranth"), farm.OrganizationId));
        Assert.Equal(1m, await IntegrationDatabase.ScalarAsync<decimal>(string.Format(cropSql, "Lemon Balm"), farm.OrganizationId));
    }
}
