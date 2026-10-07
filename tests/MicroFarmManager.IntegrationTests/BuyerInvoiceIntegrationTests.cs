using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BuyerInvoiceIntegrationTests(ApiFactory factory)
{
    private const string Orders = "/api/v1/buyer/orders";
    private const string Invoices = "/api/v1/buyer/invoices";

    [IntegrationFact]
    public async Task DeliveredCreditOrdersAreInvoicedAndAReportedUpiPaymentSettlesOnceTheFarmConfirms()
    {
        var shop = await ShopAsync("invoice-upi", netDays: 15, creditLimit: 5000m);
        using var buyer = shop.Buyer;

        await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, "/api/v1/organization", new { upiId = "not a upi id" }, HttpStatusCode.BadRequest);
        var farm = await shop.Farm.Client.SendExpectingAsync(HttpMethod.Patch, "/api/v1/organization", new { upiId = " greens@okicici " }, HttpStatusCode.OK);
        Assert.Equal("greens@okicici", farm.Text("upiId"));
        var catalog = await buyer.GetExpectingOkAsync($"/api/v1/buyer/farms/{shop.Farm.OrganizationId}/catalog?locationId={shop.LocationId}");
        Assert.Equal("greens@okicici", catalog.GetProperty("payment").Text("upiId"));
        Assert.False(catalog.GetProperty("payment").GetProperty("creditPaused").GetBoolean());

        var order = await PlaceAsync(buyer, shop, quantity: 4);
        Assert.Equal(JsonValueKind.Null, order.GetProperty("invoiceId").ValueKind);
        Assert.Empty((await buyer.GetExpectingOkAsync(Invoices)).EnumerateArray());

        await DeliverAsync(shop, order.Id());
        var invoice = Assert.Single((await buyer.GetExpectingOkAsync($"{Invoices}?farmId={shop.Farm.OrganizationId}")).EnumerateArray());
        var farmCode = await IntegrationDatabase.ScalarAsync<string>(
            "select order_code from public.organizations where id = @id", shop.Farm.OrganizationId);
        Assert.Matches($"^{farmCode.ToUpperInvariant()}-[0-9]{{2}}-[0-9]{{2}}-0001$", invoice.Text("number"));
        Assert.Equal(order.Id(), invoice.GetProperty("orderId").GetGuid());
        Assert.Equal(shop.LocationId, invoice.GetProperty("locationId").GetGuid());
        Assert.Equal("due", invoice.Text("status"));
        Assert.Equal("Net 15", invoice.Text("terms"));
        Assert.Equal(650m, invoice.GetProperty("total").GetDecimal());
        Assert.Equal(650m, invoice.GetProperty("balance").GetDecimal());
        Assert.Equal(
            DateOnly.Parse(invoice.Text("issuedOn")!).AddDays(15),
            DateOnly.Parse(invoice.Text("dueOn")!));
        Assert.Equal(2, invoice.GetProperty("lines").GetArrayLength());
        Assert.Equal("greens@okicici", invoice.Text("upiId"));

        var delivered = await buyer.GetExpectingOkAsync($"{Orders}/{order.Id()}");
        Assert.Equal(invoice.Id(), delivered.GetProperty("invoiceId").GetGuid());
        Assert.Equal(650m, delivered.GetProperty("amountDue").GetDecimal());
        Assert.Equal(1L, await PushesAsync(invoice.Id()));

        await IntegrationDatabase.ExecuteAsync("select private.sweep_buyer_invoices()");
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.invoices where sales_order_id = @id", order.Id()));

        await buyer.PostExpectingAsync($"{Invoices}/{invoice.Id()}/report-payment", new { amount = 700m }, HttpStatusCode.BadRequest);
        var reported = await buyer.PostExpectingAsync($"{Invoices}/{invoice.Id()}/report-payment", new { reference = "UPI-4471" }, HttpStatusCode.OK);
        Assert.Equal("reported", reported.Text("status"));
        Assert.Equal(650m, reported.GetProperty("report").GetProperty("amount").GetDecimal());
        await buyer.PostExpectingAsync($"{Invoices}/{invoice.Id()}/report-payment", new { }, HttpStatusCode.Conflict);

        var report = Assert.Single((await shop.Farm.Client.GetExpectingOkAsync("/api/v1/payment-reports")).EnumerateArray());
        Assert.Equal(invoice.Text("number"), report.Text("invoiceNumber"));
        Assert.Equal("UPI-4471", report.Text("reference"));
        Assert.Equal(1L, await AlertsAsync(report.Id()));

        await shop.Farm.Client.PostExpectingAsync($"/api/v1/payment-reports/{report.Id()}/reject", new { reason = "Nothing from UPI-4471 yet." }, HttpStatusCode.OK);
        var rejected = await buyer.GetExpectingOkAsync($"{Invoices}/{invoice.Id()}");
        Assert.Equal("due", rejected.Text("status"));
        Assert.Equal("rejected", rejected.GetProperty("report").Text("status"));
        Assert.Equal("Nothing from UPI-4471 yet.", rejected.GetProperty("report").Text("reason"));
        Assert.Equal(0L, await AlertsAsync(report.Id()));
        Assert.Equal(2L, await PushesAsync(invoice.Id()));
        await shop.Farm.Client.PostExpectingAsync($"/api/v1/payment-reports/{report.Id()}/confirm", new { }, HttpStatusCode.Conflict);

        await buyer.PostExpectingAsync($"{Invoices}/{invoice.Id()}/report-payment", new { reference = "UPI-4472" }, HttpStatusCode.OK);
        var second = Assert.Single((await shop.Farm.Client.GetExpectingOkAsync("/api/v1/payment-reports")).EnumerateArray());
        await shop.Farm.Client.PostExpectingAsync($"/api/v1/payment-reports/{second.Id()}/confirm", new { }, HttpStatusCode.OK);
        await shop.Farm.Client.PostExpectingAsync($"/api/v1/payment-reports/{second.Id()}/confirm", new { }, HttpStatusCode.Conflict);

        var paid = await buyer.GetExpectingOkAsync($"{Invoices}/{invoice.Id()}");
        Assert.Equal("paid", paid.Text("status"));
        Assert.Equal(0m, paid.GetProperty("balance").GetDecimal());
        Assert.Equal("UPI · confirmed by the farm", paid.Text("paidVia"));
        Assert.Equal(JsonValueKind.Null, paid.GetProperty("report").ValueKind);
        Assert.Equal("paid", (await buyer.GetExpectingOkAsync($"{Orders}/{order.Id()}")).Text("paymentStatus"));
        Assert.Empty((await shop.Farm.Client.GetExpectingOkAsync("/api/v1/payment-reports")).EnumerateArray());
        Assert.Equal(3L, await PushesAsync(invoice.Id()));
        await buyer.PostExpectingAsync($"{Invoices}/{invoice.Id()}/report-payment", new { }, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task AnOverdueInvoicePausesCreditSoTheNextOrderIsDueOnDelivery()
    {
        var shop = await ShopAsync("invoice-overdue", netDays: 7, creditLimit: 1000m);
        using var buyer = shop.Buyer;

        var first = await PlaceAsync(buyer, shop, quantity: 4);
        await DeliverAsync(shop, first.Id());
        var invoiceId = await IntegrationDatabase.ScalarAsync<Guid>("select id from public.invoices where sales_order_id = @id", first.Id());
        await IntegrationDatabase.ExecuteAsync("""
            begin;
            set local session_replication_role = replica;
            update public.invoices set invoice_date = current_date - 10, due_date = current_date - 3 where id = @id;
            commit;
            """, ("id", invoiceId));
        await IntegrationDatabase.ExecuteAsync("select private.sweep_buyer_invoices()");

        Assert.Equal("overdue", await IntegrationDatabase.ScalarAsync<string>("select status::text from public.invoices where id = @id", invoiceId));
        Assert.Equal("overdue", (await buyer.GetExpectingOkAsync($"{Invoices}/{invoiceId}")).Text("status"));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.buyer_push_outbox where data->>'targetId' = @id::text and title like '% is overdue'", invoiceId));

        var payment = (await buyer.GetExpectingOkAsync($"/api/v1/buyer/farms/{shop.Farm.OrganizationId}/catalog?locationId={shop.LocationId}")).GetProperty("payment");
        Assert.Equal("credit", payment.Text("mode"));
        Assert.True(payment.GetProperty("creditPaused").GetBoolean());
        Assert.Equal(650m, payment.GetProperty("overdue").GetDecimal());

        var second = await PlaceAsync(buyer, shop, quantity: 4);
        Assert.Equal("on_delivery", second.Text("paymentMode"));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select pay_on_delivery from public.buyer_orders where sales_order_id = @id", second.Id()));

        await DeliverAsync(shop, second.Id());
        var invoice = (await buyer.GetExpectingOkAsync(Invoices)).EnumerateArray().Single(i => i.GetProperty("orderId").GetGuid() == second.Id());
        Assert.Equal("Due on delivery (credit paused)", invoice.Text("terms"));
        Assert.Equal(invoice.Text("issuedOn"), invoice.Text("dueOn"));
    }

    [IntegrationFact]
    public async Task APrepaidOrderIsInvoicedAlreadyPaidWithoutABill()
    {
        var shop = await ShopAsync("invoice-prepaid", netDays: null, creditLimit: null);
        using var buyer = shop.Buyer;
        await shop.Farm.Client.SendExpectingAsync(
            HttpMethod.Patch, $"/api/v1/customers/{shop.CustomerId}/locations/{shop.CustomerLocationId}", new { paymentTerms = "prepaid" }, HttpStatusCode.OK);
        var order = await PlaceAsync(buyer, shop, quantity: 4);
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.payments (organization_id, customer_id, sales_order_id, payment_number, payment_method, status, currency,
                                         amount, payment_date, reference_number, gateway_provider)
            values (@org, @customer, @order, 'razorpay-pay_test', 'digital_wallet', 'succeeded', 'INR', 650, current_date, 'x', 'razorpay')
            """, ("org", shop.Farm.OrganizationId), ("customer", shop.CustomerId), ("order", order.Id()));

        await DeliverAsync(shop, order.Id());
        var invoice = Assert.Single((await buyer.GetExpectingOkAsync(Invoices)).EnumerateArray());
        Assert.Equal("paid", invoice.Text("status"));
        Assert.Equal("Paid at checkout", invoice.Text("terms"));
        Assert.Equal("Razorpay · UPI", invoice.Text("paidVia"));
        Assert.False(invoice.GetProperty("payOnline").GetBoolean());
        Assert.Equal(0L, await PushesAsync(invoice.Id()));
    }

    [IntegrationFact]
    public async Task StaffCannotSeeInvoices()
    {
        var shop = await ShopAsync("invoice-staff", netDays: 15, creditLimit: null);
        using var buyer = shop.Buyer;
        await IntegrationDatabase.ExecuteAsync(
            "update public.buyer_business_members set role = 'staff' where user_id = @id", ("id", shop.BuyerUserId));
        await buyer.SendExpectingAsync(HttpMethod.Get, Invoices, null, HttpStatusCode.Forbidden);
    }

    private sealed record Shop(TestFarm Farm, HttpClient Buyer, Guid BuyerUserId, Guid LocationId, Guid ProductId, Guid CustomerId, Guid CustomerLocationId);

    private async Task<Shop> ShopAsync(string label, int? netDays, decimal? creditLimit)
    {
        var farm = await factory.CreateFarmAsync(label);
        await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name = "West Hyderabad",
            deliveryDays = new[] { 0, 1, 2, 3, 4, 5, 6 },
            cutoffDaysBefore = 1,
            cutoffTime = "23:59",
            minimumOrderAmount = 500m,
            deliveryFee = 50m,
            freeDeliveryAbove = 1000m,
            postalCodes = new[] { "500034" },
        }, HttpStatusCode.Created);
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 150m);

        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect")).Text("code");
        var email = $"buyer-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        var buyer = factory.CreateClient(TestTokens.Issue(userId, email));
        var business = await buyer.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name = $"Third Wave {label}",
            businessType = "Café",
            yourName = "Asha Rao",
            locations = new[]
            {
                new { name = "Banjara Hills", address = "Road No. 12", city = "Hyderabad", postalCode = "500034", contactName = "Asha Rao", phone = "+91 98480 11223" },
            },
        }, HttpStatusCode.Created);
        var locationId = Assert.Single(business.GetProperty("locations").EnumerateArray()).Id();
        var sent = await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code }, HttpStatusCode.Created);
        var approved = await farm.Client.PostExpectingAsync($"/api/v1/buyer-connect/requests/{sent.Id()}/approve", new { }, HttpStatusCode.OK);
        var customerId = approved.GetProperty("customerId").GetGuid();
        var customerLocationId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.customer_locations where buyer_location_id = @id", locationId);
        if (netDays is { } days)
        {
            await IntegrationDatabase.ExecuteAsync(
                "update public.customers set payment_terms = 'net', payment_terms_days = @days, credit_limit = coalesce(@limit::numeric, credit_limit) where id = @id",
                ("days", days), ("limit", creditLimit is { } limit ? limit : DBNull.Value), ("id", customerId));
        }

        return new Shop(farm, buyer, userId, locationId, productId, customerId, customerLocationId);
    }

    private static async Task<JsonElement> PlaceAsync(HttpClient buyer, Shop shop, int quantity)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Orders)
        {
            Content = JsonContent.Create(new
            {
                farmId = shop.Farm.OrganizationId,
                locationId = shop.LocationId,
                deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3),
                lines = new[] { new { productId = shop.ProductId, quantity } },
            }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await buyer.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"Expected Created, got {response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task DeliverAsync(Shop shop, Guid orderId)
    {
        await shop.Farm.Client.PostExpectingAsync($"/api/v1/orders/{orderId}/status", new { status = "confirmed" }, HttpStatusCode.OK);
        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'delivered' where id = @id", ("id", orderId));
    }

    private static Task<long> PushesAsync(Guid invoiceId) => IntegrationDatabase.ScalarAsync<long>(
        "select count(*) from public.buyer_push_outbox where kind = 'invoice' and data->>'targetId' = @id::text", invoiceId);

    private static Task<long> AlertsAsync(Guid reportId) => IntegrationDatabase.ScalarAsync<long>(
        "select count(*) from public.system_alerts where alert_type = 'buyer_payment_report' and entity_id = @id and not is_dismissed", reportId);
}
