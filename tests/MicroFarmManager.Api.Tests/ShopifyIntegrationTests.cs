using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Infrastructure.Persistence;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class SecretBoxTests
{
    private static readonly string Key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    [Fact]
    public void SealedValuesOpenWithTheSameContextOnly()
    {
        var box = new SecretBox(Key);
        var sealedValue = box.Seal("shpat_secret", "org-a:shopify:access_token");

        Assert.DoesNotContain("shpat_secret", Encoding.UTF8.GetString(sealedValue), StringComparison.Ordinal);
        Assert.Equal("shpat_secret", box.Open(sealedValue, "org-a:shopify:access_token"));
        Assert.ThrowsAny<CryptographicException>(() => box.Open(sealedValue, "org-b:shopify:access_token"));
    }

    [Fact]
    public void TamperedValuesAreRejected()
    {
        var box = new SecretBox(Key);
        var sealedValue = box.Seal("value", "ctx");
        sealedValue[^1] ^= 0x01;

        Assert.ThrowsAny<CryptographicException>(() => box.Open(sealedValue, "ctx"));
    }

    [Fact]
    public void SealingTwiceUsesFreshNonces()
    {
        var box = new SecretBox(Key);
        Assert.NotEqual(box.Seal("value", "ctx"), box.Seal("value", "ctx"));
    }

    [Fact]
    public void MissingKeyIsNotConfiguredAndShortKeyIsRejected()
    {
        Assert.False(new SecretBox((string?)null).IsConfigured);
        Assert.ThrowsAny<Exception>(() => new SecretBox(Convert.ToBase64String(new byte[16])));
    }
}

public sealed class ShopifyOrderTests
{
    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    [Fact]
    public void ParsesLinesAddressAndPayment()
    {
        var order = ShopifyOrder.Parse(Json("""
            {
              "id": 820982911946154508, "name": "#1001", "order_number": 1001,
              "currency": "inr", "financial_status": "paid", "cancelled_at": null,
              "email": "Buyer@Example.com", "taxes_included": false,
              "customer": { "first_name": "Asha", "last_name": "Rao" },
              "shipping_address": { "address1": "12 MG Road", "city": "Bengaluru", "zip": "560001", "country_code": "in" },
              "line_items": [
                { "variant_id": 1, "sku": "Micro Mix", "title": "Micro mix", "quantity": 2, "price": "100.00",
                  "tax_lines": [ { "rate": 0.05 } ], "discount_allocations": [ { "amount": "20.00" } ] },
                { "variant_id": 2, "sku": "", "title": "Pea shoots", "quantity": 1, "price": "50.00" },
                { "variant_id": 3, "sku": "gone", "title": "Removed", "quantity": 0, "price": "10.00" }
              ]
            }
            """));

        Assert.Equal("820982911946154508", order.Id);
        Assert.Equal("#1001", order.Name);
        Assert.Equal("INR", order.Currency);
        Assert.Equal(OrderPaymentStatus.Paid, order.PaymentStatus);
        Assert.False(order.Cancelled);
        Assert.Equal("Asha Rao", order.CustomerName);
        Assert.Equal("IN", order.Address?.CountryCode);
        Assert.Equal(2, order.Lines.Count);

        var mix = order.Lines[0];
        Assert.Equal("micro-mix", mix.Key);
        Assert.Equal(100m, mix.UnitPrice);
        Assert.Equal(5m, mix.TaxRatePercent);
        Assert.Equal(10m, mix.DiscountPercent);

        Assert.Equal("variant-2", order.Lines[1].Key);
    }

    [Fact]
    public void PricesWithGstInsideStayAsTheShopperPaidThem()
    {
        var order = ShopifyOrder.Parse(Json("""
            { "id": "1", "order_number": 7, "taxes_included": true, "financial_status": "pending",
              "line_items": [ { "sku": "basil", "title": "Basil", "quantity": 1, "price": "110.00", "tax_lines": [ { "rate": 0.1 } ] } ] }
            """));

        Assert.Equal(110m, order.Lines[0].UnitPrice);
        Assert.True(order.Lines[0].PriceIncludesTax);
        Assert.Equal(10m, order.Lines[0].TaxRatePercent);
        Assert.Equal(OrderPaymentStatus.Pending, order.PaymentStatus);
    }

    [Fact]
    public void APartRefundKeepsTheOrderPaidAndSaysHowMuchWentBack()
    {
        // Two went through. One failed, one is still on its way, and one is only the payment itself.
        var part = ShopifyOrder.Parse(Json("""
            { "id": 1, "total_price": "500.00", "financial_status": "partially_refunded", "line_items": [], "refunds": [
                { "transactions": [ { "kind": "refund", "status": "success", "amount": "50.00" }, { "kind": "refund", "status": "failure", "amount": "10.00" } ] },
                { "transactions": [ { "kind": "refund", "status": "success", "amount": "25.50" }, { "kind": "refund", "status": "pending", "amount": "5.00" }, { "kind": "sale", "status": "success", "amount": "500.00" } ] },
                { "transactions": [] } ] }
            """));
        Assert.Equal(OrderPaymentStatus.Paid, part.PaymentStatus);
        Assert.Equal(75.50m, part.Refunded);

        var all = ShopifyOrder.Parse(Json("""{ "id": 2, "financial_status": "refunded", "line_items": [] }"""));
        Assert.Equal(OrderPaymentStatus.Refunded, all.PaymentStatus);
        Assert.Equal(0m, all.Refunded);
    }

    [Fact]
    public void DeliveryIsWhatTheShopperPaidForItWithItsTax()
    {
        // 50 less 10 off, with 18% on top, and a second parcel that was free after an offer on the basket.
        var onTop = ShopifyOrder.Parse(Json("""
            { "id": 1, "total_price": "257.20", "line_items": [], "shipping_lines": [
                { "title": "Standard", "price": "50.00", "discounted_price": "50.00", "discount_allocations": [ { "amount": "10.00" } ],
                  "tax_lines": [ { "price": "3.60", "rate": 0.09 }, { "price": "3.60", "rate": 0.09 } ] },
                { "title": "Second parcel", "price": "30.00", "discounted_price": "0.00", "discount_allocations": [], "tax_lines": [] },
                { "title": "Taken off later", "price": "99.00", "is_removed": true, "tax_lines": [] } ] }
            """));
        Assert.Equal(new StorefrontCharge("Standard", 47.20m, 7.20m), Assert.Single(onTop.Delivery));
        Assert.Equal(257.20m, onTop.Total);

        var inside = ShopifyOrder.Parse(Json("""
            { "id": 1, "taxes_included": true, "line_items": [], "shipping_lines": [
                { "price": "59.00", "discounted_price": "59.00", "tax_lines": [ { "price": "9.00", "rate": 0.18 } ] } ] }
            """));
        Assert.Equal(new StorefrontCharge("Delivery", 59m, 9m), Assert.Single(inside.Delivery));
        Assert.Null(inside.Total);
    }

    [Theory]
    [InlineData("""["Cash on Delivery (COD)"]""", true)]
    [InlineData("""["cash_on_delivery"]""", true)]
    [InlineData("""["gift_card", "GoKwik COD"]""", true)]
    [InlineData("""["shopify_payments"]""", false)]
    [InlineData("""["Codebase Pay"]""", false)]
    [InlineData("""[null, 7]""", false)]
    [InlineData("null", false)]
    public void CashOnDeliveryIsReadFromTheGateway(string gateways, bool expected) => Assert.Equal(
        expected, ShopifyOrder.Parse(Json($$"""{ "id": 1, "line_items": [], "payment_gateway_names": {{gateways}} }""")).CashOnDelivery);

    [Fact]
    public void CancelledOrdersAreFlagged()
    {
        var order = ShopifyOrder.Parse(Json("""{ "id": 5, "cancelled_at": "2026-10-01T10:00:00Z", "line_items": [] }"""));
        Assert.True(order.Cancelled);
        Assert.Empty(order.Lines);
    }
}

public sealed class ShopifyEndpointRulesTests
{
    [Theory]
    [InlineData("green-leaf", "green-leaf.myshopify.com")]
    [InlineData("https://Green-Leaf.myshopify.com/admin", "green-leaf.myshopify.com")]
    [InlineData("  green-leaf.myshopify.com ", "green-leaf.myshopify.com")]
    [InlineData("green-leaf.com", null)]
    [InlineData("evil.myshopify.com.attacker.io", null)]
    [InlineData("", null)]
    public void ShopDomainsAreNormalized(string input, string? expected) =>
        Assert.Equal(expected, ShopifyEndpoints.NormalizeShopDomain(input));

    [Fact]
    public void WebhookSignatureMustMatchTheBodyAndSecret()
    {
        var body = Encoding.UTF8.GetBytes("""{"id":1}""");
        var signature = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret"), body));

        Assert.True(ShopifyEndpoints.IsValidSignature(body, signature, "secret"));
        Assert.False(ShopifyEndpoints.IsValidSignature(body, signature, "other"));
        Assert.False(ShopifyEndpoints.IsValidSignature(Encoding.UTF8.GetBytes("""{"id":2}"""), signature, "secret"));
        Assert.False(ShopifyEndpoints.IsValidSignature(body, "not base64!", "secret"));
        Assert.False(ShopifyEndpoints.IsValidSignature(body, null, "secret"));
    }
}
