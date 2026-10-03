using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class StripeTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_790_000_000);

    private static string Header(string secret, string body, DateTimeOffset at)
    {
        var t = at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var v1 = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{body}"))).ToLowerInvariant();
        return $"t={t},v1={v1}";
    }

    [Fact]
    public void WebhookSignatureCoversTimestampAndBody()
    {
        var body = """{"id":"evt_1","type":"checkout.session.completed"}""";
        var bytes = Encoding.UTF8.GetBytes(body);
        var header = Header("whsec_test", body, Now);

        Assert.True(StripeEndpoints.IsValidSignature(bytes, header, "whsec_test", Now));
        Assert.True(StripeEndpoints.IsValidSignature(bytes, $"{header},v1=00ff,v0=abc", "whsec_test", Now));
        Assert.False(StripeEndpoints.IsValidSignature(Encoding.UTF8.GetBytes(body + " "), header, "whsec_test", Now));
        Assert.False(StripeEndpoints.IsValidSignature(bytes, header, "whsec_other", Now));
        Assert.False(StripeEndpoints.IsValidSignature(bytes, header, "whsec_test", Now.AddMinutes(6)));
        Assert.False(StripeEndpoints.IsValidSignature(bytes, header.Split(',')[1], "whsec_test", Now));
        Assert.False(StripeEndpoints.IsValidSignature(bytes, "", "whsec_test", Now));
    }

    [Theory]
    [InlineData("t=99999999999999,v1=00")]
    [InlineData("t=9223372036854775807,v1=00")]
    public void TimestampsBeyondTheCalendarAreRejectedNotThrown(string header) =>
        Assert.False(StripeEndpoints.IsValidSignature(Encoding.UTF8.GetBytes("{}"), header, "whsec_test", Now));

    [Theory]
    [InlineData("INR", 123.455, 12346)]
    [InlineData("usd", 10, 1000)]
    [InlineData("JPY", 1500.4, 1500)]
    [InlineData("KWD", 1.234, 1230)]
    public void AmountsUseTheCurrencysSmallestUnit(string currency, double amount, long minor) =>
        Assert.Equal(minor, StripeAmounts.ToMinor((decimal)amount, currency));

    [Fact]
    public void PaidSessionBecomesOneCapturedPayment()
    {
        using var document = JsonDocument.Parse("""
            {
              "id": "cs_test_1", "url": "https://checkout.stripe.com/c/pay/cs_test_1", "status": "complete",
              "payment_status": "paid", "amount_total": 45050, "currency": "inr", "payment_intent": "pi_1",
              "payment_method_types": ["card"], "expires_at": 1790000000
            }
            """);
        var session = StripeJson.ParseSession(document.RootElement);

        Assert.Equal(("paid", 450.50m, "INR"), (session.LinkStatus, session.AmountPaid, session.Currency));
        var payment = Assert.Single(session.Payments);
        Assert.Equal(("pi_1", 450.50m, "card"), (payment.Id, payment.Amount, payment.Method));
    }

    [Fact]
    public void ExpiredUnpaidSessionRecordsNothing()
    {
        using var document = JsonDocument.Parse("""
            { "id": "cs_test_2", "status": "expired", "payment_status": "unpaid", "amount_total": 1000, "currency": "usd" }
            """);
        var session = StripeJson.ParseSession(document.RootElement);

        Assert.Equal("expired", session.LinkStatus);
        Assert.Empty(session.Payments);
        Assert.Equal(0m, session.AmountPaid);
    }
}
