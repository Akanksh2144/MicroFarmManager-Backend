using System.Security.Cryptography;
using System.Text;
using MicroFarmManager.Api.Integrations;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class BillingTests
{
    [Theory]
    [InlineData("grower", "starter")]
    [InlineData("Grower", "starter")]
    [InlineData("commercial", "commercial")]
    [InlineData("scale", "scale")]
    public void MarketingGrowerMapsToStarter(string input, string expected) =>
        Assert.Equal(expected, SaaSBilling.CanonicalPlanCode(input));

    [Theory]
    [InlineData("starter", true)]
    [InlineData("commercial", true)]
    [InlineData("scale", true)]
    [InlineData("free", false)]
    [InlineData("grower", false)]
    public void PaidPlans(string code, bool expected) =>
        Assert.Equal(expected, SaaSBilling.IsPaidPlan(code));

    [Fact]
    public void GrowerIsPaidAfterCanonicalMapping() =>
        Assert.True(SaaSBilling.IsPaidPlan(SaaSBilling.CanonicalPlanCode("grower")));

    [Theory]
    [InlineData("INR", "razorpay")]
    [InlineData("inr", "razorpay")]
    [InlineData("USD", "dodo")]
    [InlineData("EUR", "dodo")]
    public void ProviderFollowsCurrency(string currency, string provider) =>
        Assert.Equal(provider, SaaSBilling.ProviderForCurrency(currency));

    [Theory]
    [InlineData("active", "active")]
    [InlineData("on_hold", "past_due")]
    [InlineData("cancelled", "canceled")]
    [InlineData("expired", "canceled")]
    [InlineData("pending", "trialing")]
    public void MapsDodoStatus(string input, string expected) =>
        Assert.Equal(expected, SaaSBilling.MapDodoStatus(input));

    [Theory]
    [InlineData("active", "active")]
    [InlineData("halted", "past_due")]
    [InlineData("cancelled", "canceled")]
    [InlineData("created", "trialing")]
    public void MapsRazorpayStatus(string input, string expected) =>
        Assert.Equal(expected, SaaSBilling.MapRazorpayStatus(input));

    [Fact]
    public void DodoWebhookSignatureIsStandardWebhooksHmac()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var secret = "whsec_" + Convert.ToBase64String(key);
        var id = "evt_123";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var body = """{"type":"subscription.active"}"""u8.ToArray();
        var message = Encoding.UTF8.GetBytes($"{id}.{timestamp}.").Concat(body).ToArray();
        var signature = "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, message));

        Assert.True(DodoWebhook.IsValidSignature(body, id, timestamp, signature, secret));
        Assert.False(DodoWebhook.IsValidSignature(body, id, timestamp, signature, "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        Assert.False(DodoWebhook.IsValidSignature("x"u8.ToArray(), id, timestamp, signature, secret));
        Assert.False(DodoWebhook.IsValidSignature(body, "other", timestamp, signature, secret));
        Assert.False(DodoWebhook.IsValidSignature(body, id, "1", signature, secret, DateTimeOffset.UtcNow));
    }
}
