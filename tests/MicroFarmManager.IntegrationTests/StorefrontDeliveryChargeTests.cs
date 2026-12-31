using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>What the shopper paid the online store for delivery is on the order too, so staff collect the right money.</summary>
[Collection(ApiCollection.Name)]
public sealed class StorefrontDeliveryChargeTests(ApiFactory factory)
{
    private const string Honey = """{ "sku": "honey", "title": "Honey", "quantity": 2, "price": "105.00", "tax_lines": [ { "rate": 0.05, "price": "10.00" } ] }""";
    private const string WooHoney = """{ "sku": "honey", "name": "Honey", "quantity": 2, "subtotal": "200.00", "subtotal_tax": "10.00", "total": "200.00", "total_tax": "10.00" }""";

    [IntegrationFact]
    public async Task ShopifyDeliveryIsKeptWithItsTax()
    {
        var brand = await BrandAsync(StorefrontProviders.Shopify);
        var order = await ImportAsync(brand, $$"""
            { "id": 1, "name": "#1001", "currency": "INR", "taxes_included": true, "financial_status": "pending", "total_price": "269.00",
              "payment_gateway_names": ["Cash on Delivery (COD)"], "customer": { "first_name": "Asha" }, "line_items": [ {{Honey}} ],
              "shipping_lines": [ { "title": "Standard", "price": "59.00", "discounted_price": "59.00", "tax_lines": [ { "price": "9.00", "rate": 0.18 } ] } ] }
            """);

        Assert.Equal((269m, 59m, 9m, 19m), Money(order));
        Assert.Equal("cod", order.Text("paymentMethod"));
        Assert.Equal("shopify", order.Text("source"));
        Assert.Equal("to_pack", order.Text("step"));
        Assert.Equal("Imported from Shopify order #1001.", order.Text("internalNotes"));
        // The charge is not something to pack.
        Assert.Equal("Honey", Assert.Single(order.GetProperty("lines").EnumerateArray()).Text("productName"));
    }

    [IntegrationFact]
    public async Task AnUntaxedDeliveryChargeAndAFreeOneStaySimple()
    {
        var brand = await BrandAsync(StorefrontProviders.Shopify);
        string Order(int id, string price) => $$"""
            { "id": {{id}}, "name": "#{{id}}", "currency": "INR", "taxes_included": true, "financial_status": "paid", "customer": { "first_name": "Asha" },
              "payment_gateway_names": ["razorpay"], "line_items": [ {{Honey}} ], "shipping_lines": [ { "price": "{{price}}", "tax_lines": [] } ] }
            """;
        var charged = await ImportAsync(brand, Order(1, "40.00"));
        Assert.Equal((250m, 40m, 0m, 10m), Money(charged));
        Assert.Equal(JsonValueKind.Null, charged.GetProperty("paymentMethod").ValueKind);

        var free = await ImportAsync(brand, Order(2, "0.00"));
        Assert.Equal((210m, 0m, 0m, 10m), Money(free));
    }

    [IntegrationFact]
    public async Task AWooCommerceFeeJoinsTheDeliveryChargeAndTheNoteSaysSo()
    {
        var brand = await BrandAsync(StorefrontProviders.WooCommerce);
        var order = await ImportAsync(brand, $$"""
            { "id": 7, "number": "7", "currency": "INR", "status": "processing", "payment_method": "cod", "total": "291.00", "line_items": [ {{WooHoney}} ],
              "shipping_lines": [ { "method_title": "Flat rate", "total": "50.00", "total_tax": "9.00" } ],
              "fee_lines": [ { "name": "COD charge", "total": "30.00", "total_tax": "0.00" }, { "name": "App offer", "total": "-8.00", "total_tax": "0.00" } ] }
            """);

        Assert.Equal((291m, 81m, 9m, 19m), Money(order));
        Assert.Equal("cod", order.Text("paymentMethod"));
        Assert.Equal(
            "Imported from WooCommerce order #7. The delivery charge includes: COD charge (₹30.00), App offer (-₹8.00).", order.Text("internalNotes"));
    }

    [IntegrationFact]
    public async Task TheNoteSaysWhatTheCustomerOwesWhenOurTotalCannotMatch()
    {
        // A tip has no place on an order here.
        var shopify = await BrandAsync(StorefrontProviders.Shopify);
        var tipped = await ImportAsync(shopify, $$"""
            { "id": 3, "name": "#3", "currency": "INR", "taxes_included": true, "financial_status": "pending", "total_price": "1260.00",
              "total_tip_received": "1050.00", "customer": { "first_name": "Asha" }, "line_items": [ {{Honey}} ] }
            """);
        Assert.Equal((210m, 0m, 0m, 10m), Money(tipped));
        Assert.Equal("Imported from Shopify order #3. The customer's total in Shopify is ₹1,260.00.", tipped.Text("internalNotes"));

        // An offer bigger than the delivery charge can't come off it, so the charge stays and the note has the real total.
        var woo = await BrandAsync(StorefrontProviders.WooCommerce);
        var offer = await ImportAsync(woo, $$"""
            { "id": 8, "number": "8", "currency": "INR", "status": "processing", "total": "150.00", "line_items": [ {{WooHoney}} ],
              "shipping_lines": [ { "total": "40.00", "total_tax": "0.00" } ], "fee_lines": [ { "name": "Festival offer", "total": "-100.00", "total_tax": "0.00" } ] }
            """);
        Assert.Equal((250m, 40m, 0m, 10m), Money(offer));
        Assert.Equal("Imported from WooCommerce order #8. The customer's total in WooCommerce is ₹150.00.", offer.Text("internalNotes"));

        // Stores round to the rupee. That isn't worth a note.
        var rounded = await ImportAsync(woo, $$"""{ "id": 9, "number": "9", "currency": "INR", "status": "processing", "total": "209.40", "line_items": [ {{WooHoney}} ] }""");
        Assert.Equal("Imported from WooCommerce order #9.", rounded.Text("internalNotes"));
    }

    [IntegrationFact]
    public async Task AnOrderRefundedInTheStoreSaysHowMuchWentBack()
    {
        var shopify = await BrandAsync(StorefrontProviders.Shopify);
        string Order(int id, string status, string refunds) => $$"""
            { "id": {{id}}, "name": "#{{id}}", "currency": "INR", "taxes_included": true, "financial_status": "{{status}}", "customer": { "first_name": "Asha" },
              "line_items": [ {{Honey}} ], "refunds": [ {{refunds}} ] }
            """;
        const string Fifty = """{ "transactions": [ { "kind": "refund", "status": "success", "amount": "50.00" } ] }""";

        // The order stays paid, and nothing more has to go back.
        var part = await ImportAsync(shopify, Order(11, "partially_refunded", Fifty));
        Assert.Equal(("paid", 210m, 50m), Refund(part));
        var row = Assert.Single(
            (await shopify.Brand.Client.GetExpectingOkAsync("/api/v1/orders/list")).GetProperty("items").EnumerateArray(), order => order.Id() == part.Id());
        Assert.Equal(("paid", 50m), (row.Text("paymentStatus"), row.GetProperty("refundedAmount").GetDecimal()));
        var payments = await shopify.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{part.Id()}/payments");
        Assert.Equal(0m, payments.GetProperty("toRefund").GetDecimal());

        // The money went back in Shopify, so it can't be given back from here as well.
        Assert.Equal((false, "shop"), (part.GetProperty("refund").GetProperty("canRefund").GetBoolean(), part.GetProperty("refund").Text("locked")));

        var all = await ImportAsync(shopify, Order(12, "refunded", ""));
        Assert.Equal(("refunded", 210m, 210m), Refund(all));

        var woo = await BrandAsync(StorefrontProviders.WooCommerce);
        var wooPart = await ImportAsync(woo, $$"""
            { "id": 13, "number": "13", "currency": "INR", "status": "processing", "date_paid": "2026-12-30T10:00:00", "total": "210.00", "line_items": [ {{WooHoney}} ],
              "refunds": [ { "id": 1, "total": "-30.00" } ] }
            """);
        Assert.Equal(("paid", 210m, 30m), Refund(wooPart));
    }

    private static (string? Payment, decimal Total, decimal Refunded) Refund(JsonElement order) =>
        (order.Text("paymentStatus"), order.GetProperty("totalAmount").GetDecimal(), order.GetProperty("refundedAmount").GetDecimal());

    /// <summary>The total, the delivery charge, the tax in that charge, and all the tax.</summary>
    private static (decimal Total, decimal Delivery, decimal DeliveryTax, decimal Tax) Money(JsonElement order) => (
        order.GetProperty("totalAmount").GetDecimal(), order.GetProperty("deliveryFee").GetDecimal(),
        order.GetProperty("deliveryTax").GetDecimal(), order.GetProperty("taxAmount").GetDecimal());

    private async Task<(TestFarm Brand, StorefrontConnectionTarget Shop)> BrandAsync(string provider)
    {
        var brand = await factory.CreateBrandAsync($"delivery-{provider}");
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.products (organization_id, name, sku, product_type, unit_price, currency) values (@id, 'Honey', 'honey', 'other', 10, 'INR')
            """, ("id", brand.OrganizationId));
        return (brand, await StorefrontConnection.AddAsync(brand, provider));
    }

    private async Task<JsonElement> ImportAsync((TestFarm Brand, StorefrontConnectionTarget Shop) to, string order)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        using var payload = JsonDocument.Parse(order);
        var outcome = await scope.ServiceProvider.GetRequiredService<StorefrontOrderImporter>()
            .ImportAsync(to.Shop, payload.RootElement, CancellationToken.None);
        Assert.Equal((ImportStatuses.Imported, null), (outcome.Status, outcome.Error));
        return await to.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{outcome.SalesOrderId}");
    }
}
