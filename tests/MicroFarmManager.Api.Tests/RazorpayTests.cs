using System.Net;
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

    private static readonly RazorpayCredentials Keys = new("rzp_test_key", "key_secret");

    /// <summary>What Razorpay's documentation asks for: https://razorpay.com/docs/api/refunds/create-normal/</summary>
    [Fact]
    public async Task ARefundIsAskedForTheWayRazorpayDocumentsIt()
    {
        var (ours, order) = (Guid.NewGuid(), Guid.NewGuid());
        var asked = new List<(string Call, string Key, string? Body)>();
        var client = Client(HttpStatusCode.OK, $$"""
            {
              "id": "rfnd_FP8QHiV938haTz", "entity": "refund", "amount": 500100, "currency": "INR", "payment_id": "pay_29QQoUBi66xm2f",
              "notes": { "order_id": "{{order}}" }, "receipt": "{{ours:N}}", "acquirer_data": { "arn": null }, "created_at": 1597078866,
              "batch_id": null, "status": "processed", "speed_processed": "normal", "speed_requested": "normal"
            }
            """, asked);

        // The second time is a retry, and has to be the same to the letter.
        for (var i = 0; i < 2; i++)
        {
            var refund = await client.CreateRefundAsync(Keys, "pay_29QQoUBi66xm2f", 5001m, ours, order, CancellationToken.None);
            Assert.Equal(("rfnd_FP8QHiV938haTz", "pay_29QQoUBi66xm2f", 5001m, "processed", ours), (refund.Id, refund.PaymentId, refund.Amount, refund.Status, refund.OurId));
        }

        Assert.Equal(asked[0], asked[1]);
        Assert.Equal("POST https://api.razorpay.com/v1/payments/pay_29QQoUBi66xm2f/refund", asked[0].Call);
        // At least 10 letters, numbers, hyphens or underscores.
        Assert.Equal(ours.ToString("N"), asked[0].Key);
        using var body = JsonDocument.Parse(asked[0].Body!);
        Assert.Equal((500100, "normal", ours.ToString("N"), order.ToString()), (
            body.RootElement.GetProperty("amount").GetInt64(), body.RootElement.GetProperty("speed").GetString(),
            body.RootElement.GetProperty("receipt").GetString(), body.RootElement.GetProperty("notes").GetProperty("order_id").GetString()));
    }

    /// <summary>https://razorpay.com/docs/api/refunds/fetch-multiple-refund-payment/</summary>
    [Fact]
    public async Task RefundsOfAPaymentAreReadWithTheOnesMadeOnRazorpaysOwnSite()
    {
        var ours = Guid.NewGuid();
        var asked = new List<(string Call, string Key, string? Body)>();
        var refunds = await Client(HttpStatusCode.OK, $$"""
            {
              "entity": "collection", "count": 2,
              "items": [
                { "id": "rfnd_1", "entity": "refund", "amount": 300100, "payment_id": "pay_1", "notes": { "comment": "test" }, "receipt": null, "status": "processed" },
                { "id": "rfnd_2", "entity": "refund", "amount": 100, "payment_id": "pay_1", "notes": [], "receipt": "{{ours:N}}", "status": "pending" }
              ]
            }
            """, asked).GetPaymentRefundsAsync(Keys, "pay_1", CancellationToken.None);

        // Without a count, Razorpay gives only the last 10.
        Assert.Equal("GET https://api.razorpay.com/v1/payments/pay_1/refunds?count=100", Assert.Single(asked).Call);
        Assert.Equal([(3001m, "processed", null), (1m, "pending", ours)], refunds.Select(r => (r.Amount, r.Status, r.OurId)));
    }

    [Fact]
    public async Task ARefusedRefundSaysWhyInRazorpaysWords()
    {
        var refused = await Assert.ThrowsAsync<RazorpayApiException>(() => Client(HttpStatusCode.BadRequest, """
            { "error": { "code": "BAD_REQUEST_ERROR", "description": "The payment has been fully refunded already", "source": "business" } }
            """, []).CreateRefundAsync(Keys, "pay_1", 1m, Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None));
        Assert.Equal((HttpStatusCode.BadRequest, "Razorpay: The payment has been fully refunded already"), (refused.Status!.Value, refused.Message));
    }

    private static RazorpayClient Client(HttpStatusCode status, string json, List<(string Call, string Key, string? Body)> asked) =>
        new(new HttpClient(new Stub(status, json, asked)));

    private sealed class Stub(HttpStatusCode status, string json, List<(string Call, string Key, string? Body)> asked) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            asked.Add((
                $"{request.Method} {request.RequestUri}",
                request.Headers.TryGetValues("X-Refund-Idempotency", out var keys) ? Assert.Single(keys) : "",
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
