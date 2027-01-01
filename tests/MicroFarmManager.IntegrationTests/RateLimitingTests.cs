using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class RateLimitingTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task ProviderWebhooksHaveTheirOwnBudgetApartFromAnonymousCallers()
    {
        await using var limited = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:AnonymousPerMinute", "2");
            builder.UseSetting("RateLimiting:WebhooksPerMinute", "5");
        });
        using var anonymous = limited.CreateClient();
        var webhook = $"/api/v1/integrations/stripe/webhooks/{Guid.NewGuid()}";

        async Task<HttpStatusCode> PostWebhookAsync()
        {
            using var content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            using var response = await anonymous.PostAsync(webhook, content);
            return response.StatusCode;
        }

        async Task<HttpStatusCode> GetReferralAsync()
        {
            using var response = await anonymous.GetAsync("/api/v1/referrals/validate/x");
            return response.StatusCode;
        }

        for (var i = 0; i < 4; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, await PostWebhookAsync());
        }

        var reads = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            reads.Add(await GetReferralAsync());
        }

        Assert.NotEqual(HttpStatusCode.TooManyRequests, reads[0]);
        Assert.Contains(HttpStatusCode.TooManyRequests, reads);

        var more = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            more.Add(await PostWebhookAsync());
        }

        Assert.Contains(HttpStatusCode.TooManyRequests, more);
    }

    [IntegrationFact]
    public async Task CustomersOpeningBillsDontUseUpOneAnonymousCallersBudget()
    {
        await using var limited = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:AnonymousPerMinute", "2");
            builder.UseSetting("RateLimiting:BillsPerMinute", "5");
        });
        using var site = limited.CreateClient();
        var answers = new List<HttpStatusCode>();
        for (var i = 0; i < 9; i++)
        {
            using var response = await site.GetAsync($"/api/v1/bills/{new string('A', 22)}");
            answers.Add(response.StatusCode);
        }

        Assert.All(answers.Take(5), answer => Assert.Equal(HttpStatusCode.NotFound, answer));
        Assert.Contains(HttpStatusCode.TooManyRequests, answers);
    }
}
