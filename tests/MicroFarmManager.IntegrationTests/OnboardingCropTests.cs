using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class OnboardingCropTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task OnboardingCropsGetAVarietyAndADefaultRecipe()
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

        const string recipeSql = """
            select r.seed_density_grams
            from public.growing_recipes r
            join public.crop_varieties v on v.id = r.crop_variety_id
            join public.crops c on c.id = v.crop_id
            where c.organization_id = @id and c.name = '{0}'
              and r.is_default and r.recipe_type = 'single_variety'
            """;

        Assert.Equal(12m, await IntegrationDatabase.ScalarAsync<decimal>(string.Format(recipeSql, "Amaranth"), farm.OrganizationId));
        Assert.Equal(0.5m, await IntegrationDatabase.ScalarAsync<decimal>(string.Format(recipeSql, "Lemon Balm"), farm.OrganizationId));
    }
}
