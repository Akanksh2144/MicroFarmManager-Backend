using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class RazorpayTests
{
    private static string Hex(string secret, string data) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(data))).ToLowerInvariant();

    [Fact]
    public void WebhookSignatureIsHexHmacOfRawBody()
    {
        var body = """{"event":"payment_link.paid"}""";
        var signature = Hex("whsec", body);

        Assert.True(RazorpayEndpoints.IsValidSignature(Encoding.UTF8.GetBytes(body), signature, "whsec"));
        Assert.True(RazorpayEndpoints.IsValidSignature(Encoding.UTF8.GetBytes(body), signature.ToUpperInvariant(), "whsec"));
        Assert.False(RazorpayEndpoints.IsValidSignature(Encoding.UTF8.GetBytes(body + " "), signature, "whsec"));
        Assert.False(RazorpayEndpoints.IsValidSignature(Encoding.UTF8.GetBytes(body), signature, "other"));
        Assert.False(RazorpayEndpoints.IsValidSignature(Encoding.UTF8.GetBytes(body), "not-hex", "whsec"));
        Assert.False(RazorpayEndpoints.IsValidSignature(Encoding.UTF8.GetBytes(body), "", "whsec"));
    }

    [Fact]
    public void WebhookDedupeKeyComesFromTheSignedBody()
    {
        static string Key(string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            using var document = JsonDocument.Parse(bytes);
            var eventType = document.RootElement.GetProperty("event").GetString()!;
            return RazorpayEndpoints.WebhookDedupeKey(eventType, document.RootElement, bytes);
        }

        var paid = """{"event":"payment_link.paid","payload":{"payment":{"entity":{"id":"pay_123"}}}}""";
        Assert.Equal("payment_link.paid:pay_123", Key(paid));
        Assert.Equal("order.paid:pay_123", Key(paid.Replace("payment_link.paid", "order.paid")));

        var cancelled = """{"event":"payment_link.cancelled","payload":{"payment_link":{"entity":{"id":"plink_1"}}}}""";
        Assert.StartsWith("sha256:", Key(cancelled));
        Assert.Equal(Key(cancelled), Key(cancelled));
        Assert.NotEqual(Key(cancelled), Key(cancelled.Replace("plink_1", "plink_2")));
        Assert.True(Key(cancelled).Length <= 100);
    }

    [Fact]
    public void CheckoutSignatureCoversOrderAndPaymentIds()
    {
        var signature = Hex("key_secret", "order_ABC|pay_XYZ");

        Assert.True(RazorpayEndpoints.IsValidCheckoutSignature("order_ABC", "pay_XYZ", signature, "key_secret"));
        Assert.False(RazorpayEndpoints.IsValidCheckoutSignature("order_ABC", "pay_OTHER", signature, "key_secret"));
        Assert.False(RazorpayEndpoints.IsValidCheckoutSignature("order_ABC", "pay_XYZ", signature, "wrong"));
    }

    [Theory]
    [InlineData("card", "credit_card")]
    [InlineData("netbanking", "bank_transfer_ach")]
    [InlineData("upi", "digital_wallet")]
    [InlineData("wallet", "digital_wallet")]
    [InlineData("paylater", "other")]
    [InlineData(null, "other")]
    public void MapsPaymentMethods(string? method, string expected) =>
        Assert.Equal(expected, GatewayPayments.MethodType(method));

    [Fact]
    public void PaymentNumbersFitTheCodeFormat()
    {
        Assert.Equal("rzp-pay_29qqeaq5ndmnpq", GatewayPayments.PaymentNumber(GatewayPayments.Razorpay, "pay_29QQeaQ5NdMnPq"));
        Assert.Equal("stripe-pi_3nx9qq", GatewayPayments.PaymentNumber(GatewayPayments.Stripe, "pi_3Nx9QQ"));
        Assert.True(GatewayPayments.PaymentNumber(GatewayPayments.Razorpay, new string('A', 80)).Length <= 50);
    }

    [Fact]
    public void ParsesLinkWithPaymentsInMajorUnits()
    {
        using var document = JsonDocument.Parse("""
            {
              "id": "plink_1", "short_url": "https://rzp.io/i/abc", "status": "paid",
              "amount": 45050, "amount_paid": 45050, "currency": "inr", "expire_by": 1791000000,
              "payments": [ { "payment_id": "pay_1", "amount": 45050, "method": "upi", "status": "captured" } ]
            }
            """);
        var link = RazorpayJson.ParseLink(document.RootElement);

        Assert.Equal("plink_1", link.Id);
        Assert.Equal(450.50m, link.Amount);
        Assert.Equal("INR", link.Currency);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1791000000), link.ExpiresAt);
        var payment = Assert.Single(link.Payments);
        Assert.Equal(("pay_1", 450.50m, "upi", "captured"), (payment.Id, payment.Amount, payment.Method, payment.Status));
    }

    [Fact]
    public void AmountsRoundToPaise() =>
        Assert.Equal(12346L, RazorpayAmounts.ToMinor(123.455m));
}
