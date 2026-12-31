using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Infrastructure.Persistence;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class WooCommerceOrderTests
{
    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    [Fact]
    public void ParsesLinesAddressAndPayment()
    {
        var order = WooCommerceOrder.Parse(Json("""
            {
              "id": 727, "number": "727", "status": "processing", "currency": "inr",
              "date_created_gmt": "2026-10-01T09:30:00", "date_paid_gmt": "2026-10-01T09:31:00",
              "customer_note": "Leave at the gate",
              "billing": { "first_name": "Asha", "last_name": "Rao", "email": "buyer@example.com", "phone": "98000" },
              "shipping": { "first_name": "", "last_name": "", "address_1": "", "city": "", "country": "" },
              "line_items": [
                { "product_id": 10, "variation_id": 0, "sku": "Micro Mix", "name": "Micro mix", "quantity": 2,
                  "subtotal": "200.00", "total": "180.00", "total_tax": "9.00" },
                { "product_id": 11, "variation_id": 12, "sku": "", "name": "Pea shoots", "quantity": 1,
                  "subtotal": "50.00", "total": "50.00", "total_tax": "0.00" },
                { "product_id": 13, "variation_id": 0, "sku": "gone", "name": "Removed", "quantity": 0,
                  "subtotal": "0.00", "total": "0.00", "total_tax": "0.00" }
              ]
            }
            """));

        Assert.Equal("727", order.Id);
        Assert.Equal("#727", order.Name);
        Assert.Equal(new DateTimeOffset(2026, 10, 1, 9, 30, 0, TimeSpan.Zero), order.CreatedAt);
        Assert.Equal("INR", order.Currency);
        Assert.Equal(OrderPaymentStatus.Paid, order.PaymentStatus);
        Assert.False(order.Cancelled);
        Assert.Equal("Asha Rao", order.CustomerName);
        Assert.Equal("98000", order.Phone);
        Assert.Equal("Leave at the gate", order.Note);
        Assert.Null(order.Address);
        Assert.Equal(2, order.Lines.Count);

        var mix = order.Lines[0];
        Assert.Equal("micro-mix", mix.Key);
        Assert.Equal(100m, mix.UnitPrice);
        Assert.Equal(10m, mix.DiscountPercent);
        Assert.Equal(5m, mix.TaxRatePercent);

        Assert.Equal("variation-12", order.Lines[1].Key);
    }

    [Theory]
    [InlineData("pending", true)]
    [InlineData("checkout-draft", true)]
    [InlineData("processing", false)]
    [InlineData("on-hold", false)]
    [InlineData("completed", false)]
    public void CheckoutsInProgressAreRecognised(string status, bool awaiting) =>
        Assert.Equal(awaiting, WooCommerceOrder.IsAwaitingCheckout(Json($$"""{ "id": 1, "status": "{{status}}" }""")));

    [Fact]
    public void DeliveryFeesAndCashOnDeliveryAreRead()
    {
        var order = WooCommerceOrder.Parse(Json("""
            { "id": 5, "status": "processing", "payment_method": "cod", "total": "181.00", "line_items": [],
              "shipping_lines": [ { "method_title": "Flat rate", "total": "50.00", "total_tax": "9.00" }, { "total": "0.00", "total_tax": "0.00" } ],
              "fee_lines": [ { "name": "COD charge", "total": "30.00", "total_tax": "0.00" }, { "name": "Prepaid offer", "total": "-8.00", "total_tax": "0.00" } ] }
            """));

        Assert.Equal([new("Flat rate", 59m, 9m), new("Delivery", 0m, 0m)], order.Delivery);
        Assert.Equal([new("COD charge", 30m, 0m), new("Prepaid offer", -8m, 0m)], order.Fees);
        Assert.True(order.CashOnDelivery);
        Assert.Equal(181m, order.Total);
        Assert.False(WooCommerceOrder.Parse(Json("""{ "id": 5, "payment_method": "razorpay", "line_items": [] }""")).CashOnDelivery);
    }

    [Theory]
    [InlineData("cancelled", true, "pending")]
    [InlineData("failed", true, "pending")]
    [InlineData("refunded", false, "refunded")]
    public void CancelledAndRefundedOrdersAreFlagged(string status, bool cancelled, string payment)
    {
        var order = WooCommerceOrder.Parse(Json($$"""{ "id": 5, "status": "{{status}}", "date_paid": null, "line_items": [] }"""));
        Assert.Equal(cancelled, order.Cancelled);
        Assert.Equal(payment, PgEnum.Label(order.PaymentStatus));
        Assert.Empty(order.Lines);
    }

    [Fact]
    public void APartRefundKeepsTheOrderPaidAndSaysHowMuchWentBack()
    {
        // WooCommerce leaves the status alone and lists each refund below zero.
        var order = WooCommerceOrder.Parse(Json(
            """{ "id": 5, "status": "processing", "date_paid": "2026-12-30T10:00:00", "line_items": [], "refunds": [ { "id": 1, "total": "-50.00" }, { "id": 2, "total": "-25.50" } ] }"""));
        Assert.Equal("paid", PgEnum.Label(order.PaymentStatus));
        Assert.Equal(75.50m, order.Refunded);
        Assert.Equal(0m, WooCommerceOrder.Parse(Json("""{ "id": 6, "status": "processing", "line_items": [] }""")).Refunded);
    }
}

public sealed class WooCommerceEndpointRulesTests
{
    [Theory]
    [InlineData("greenleaf.com", "greenleaf.com")]
    [InlineData("https://Shop.GreenLeaf.com/wp-admin/admin.php?page=wc-settings", "shop.greenleaf.com")]
    [InlineData("http://greenleaf.com/store/", "greenleaf.com/store")]
    [InlineData("greenleaf.com/store/wp-json/wc/v3", "greenleaf.com/store")]
    [InlineData("  greenleaf.com  ", "greenleaf.com")]
    [InlineData("localhost", null)]
    [InlineData("192.168.1.10", null)]
    [InlineData("https://[::1]/", null)]
    [InlineData("greenleaf.com:8080", null)]
    [InlineData("https://user:pass@greenleaf.com", null)]
    [InlineData("ftp://greenleaf.com", null)]
    [InlineData("", null)]
    public void StoreAddressesAreNormalized(string input, string? expected) =>
        Assert.Equal(expected, WooCommerceEndpoints.NormalizeStoreAddress(input));

    [Fact]
    public void ApprovalStateRoundTripsAndRejectsTamperingAndExpiry()
    {
        var secrets = new SecretBox(Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()));
        var auth = new WooCommerceAuth(secrets);
        var now = DateTimeOffset.UtcNow;
        var orgId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var state = auth.SignState(orgId, userId, "greenleaf.com", null, true, now);
        var read = auth.ReadState(state, now);
        Assert.NotNull(read);
        Assert.Equal(orgId, read.OrganizationId);
        Assert.Equal(userId, read.UserId);
        Assert.Equal("greenleaf.com", read.StoreAddress);
        Assert.Equal(32, read.Nonce.Length);

        Assert.Null(auth.ReadState(state[..^2] + (state.EndsWith("AA", StringComparison.Ordinal) ? "BB" : "AA"), now));
        Assert.Null(auth.ReadState(state, now.AddHours(1)));
        Assert.NotEqual(state, auth.SignState(orgId, userId, "greenleaf.com", null, true, now));
    }
}
