using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class ZohoBooksIntegrationTests(ApiFactory factory)
{
    private const string Path = "/api/v1/integrations/zoho-books";

    [IntegrationFact]
    public async Task GstInvoicesTakeTheirStatesTaxAndAnHsnCode()
    {
        var farm = await factory.CreateFarmAsync("zoho-gst");
        var before = await farm.Client.GetExpectingOkAsync(Path);
        Assert.True(before.GetProperty("configured").GetBoolean());
        Assert.False(before.GetProperty("connected").GetBoolean());

        await IntegrationDatabase.ExecuteAsync(
            "update public.facilities set state_province = 'Karnataka' where organization_id = @org", ("org", farm.OrganizationId));
        var account = factory.ZohoBooks.AddAccount();
        var org = factory.ZohoBooks.AddOrganization(account, "Green Leaf Farms Pvt Ltd", "INR", gst: true, isDefault: true);
        var status = await ConnectAsync(farm, account);
        Assert.True(status.GetProperty("gstEnabled").GetBoolean());
        Assert.Equal("Green Leaf Farms Pvt Ltd", status.Text("organizationName"));
        Assert.Equal("KA", status.Text("farmStateCode"));
        Assert.Equal(FakeZohoBooksClient.Gst0.Id, status.GetProperty("taxMappings").GetProperty("0").Text("tax"));
        Assert.Equal(FakeZohoBooksClient.Igst0.Id, status.GetProperty("taxMappings").GetProperty("0").Text("igst"));
        Assert.Equal(0, status.GetProperty("unmappedTaxRates").GetArrayLength());
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.zoho_books_connections
            where organization_id = @id
              and (position(convert_to('zoho-', 'UTF8') in access_token_ciphertext) > 0
                   or position(convert_to('zoho-', 'UTF8') in refresh_token_ciphertext) > 0)
            """, farm.OrganizationId));

        // Same state, no HSN anywhere yet: the invoice waits for one.
        var local = await CreateOrderAsync(farm);
        await IntegrationDatabase.ExecuteAsync(
            "update public.customers set delivery_state_province = 'Karnataka' where id = @id", ("id", await CustomerIdAsync(local.Id)));
        await DeliverAsync(local.Id, paid: true);
        var missing = await SyncAsync(farm);
        Assert.Equal(1, missing.GetProperty("failed").GetInt32());
        Assert.Empty(factory.ZohoBooks.CreatedIn(org, "invoices"));
        var failure = Assert.Single((await farm.Client.GetExpectingOkAsync($"{Path}/failures")).GetProperty("failures").EnumerateArray());
        Assert.Equal(local.Number, failure.Text("label"));
        Assert.Contains("HSN/SAC", failure.Text("error"), StringComparison.Ordinal);

        await farm.Client.SendExpectingAsync(HttpMethod.Patch, Path, new { defaultHsnCode = "12" }, HttpStatusCode.BadRequest);
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, Path, new { farmStateCode = "Atlantis" }, HttpStatusCode.BadRequest);
        var patched = await farm.Client.SendExpectingAsync(HttpMethod.Patch, Path, new { defaultHsnCode = "0709 99" }, HttpStatusCode.OK);
        Assert.Equal("070999", patched.Text("defaultHsnCode"));

        var retried = await farm.Client.PostExpectingAsync($"{Path}/failures/retry", new { }, HttpStatusCode.OK);
        Assert.Equal(1, retried.GetProperty("invoices").GetInt32());
        Assert.Equal(1, retried.GetProperty("payments").GetInt32());
        Assert.Equal(0, retried.GetProperty("failed").GetInt32());

        var contact = Assert.Single(factory.ZohoBooks.CreatedIn(org, "contacts"));
        Assert.Equal("Green Bowl Cafe", contact.Body.Text("contact_name"));
        Assert.Equal("consumer", contact.Body.Text("gst_treatment"));
        Assert.Equal("KA", contact.Body.Text("place_of_contact"));
        Assert.False(contact.Body.TryGetProperty("gst_no", out _));
        Assert.Equal("India", contact.Body.GetProperty("shipping_address").Text("country"));
        Assert.Equal("orders@greenbowl.example", contact.Body.GetProperty("contact_persons")[0].Text("email"));

        var item = Assert.Single(factory.ZohoBooks.CreatedIn(org, "items"));
        Assert.Equal("070999", item.Body.Text("hsn_or_sac"));
        Assert.Equal("goods", item.Body.Text("product_type"));
        var preferences = item.Body.GetProperty("item_tax_preferences").EnumerateArray().ToList();
        Assert.Equal([FakeZohoBooksClient.Gst0.Id, FakeZohoBooksClient.Igst0.Id], preferences.Select(p => p.Text("tax_id")));
        Assert.Equal(["intra", "inter"], preferences.Select(p => p.Text("tax_specification")));

        var invoice = Assert.Single(factory.ZohoBooks.CreatedIn(org, "invoices"));
        Assert.Equal(local.Number, invoice.Body.Text("invoice_number"));
        Assert.Equal(contact.Id, invoice.Body.Text("customer_id"));
        Assert.Equal("KA", invoice.Body.Text("place_of_supply"));
        Assert.Equal("consumer", invoice.Body.Text("gst_treatment"));
        var line = Assert.Single(invoice.Body.GetProperty("line_items").EnumerateArray());
        Assert.Equal(item.Id, line.Text("item_id"));
        Assert.Equal(FakeZohoBooksClient.Gst0.Id, line.Text("tax_id"));
        Assert.Equal("070999", line.Text("hsn_or_sac"));
        Assert.Equal(3m, line.GetProperty("quantity").GetDecimal());
        Assert.Equal(150m, line.GetProperty("rate").GetDecimal());
        Assert.True(factory.ZohoBooks.IsSent(invoice.Id));

        var payment = Assert.Single(factory.ZohoBooks.CreatedIn(org, "customerpayments"));
        Assert.Equal(450m, payment.Body.GetProperty("amount").GetDecimal());
        Assert.Equal("others", payment.Body.Text("payment_mode"));
        Assert.Equal(invoice.Id, payment.Body.GetProperty("invoices")[0].Text("invoice_id"));

        // A registered business in another state, buying a product with its own HSN code: IGST.
        var buyer = await farm.CreateCustomerAsync("Mumbai Greens");
        await IntegrationDatabase.ExecuteAsync(
            "update public.customers set delivery_state_province = 'Maharashtra', tax_identifier = '27aapfu0939f1zv' where id = @id", ("id", buyer));
        var interstate = await CreateOrderAsync(farm, buyer);
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/products/{interstate.ProductId}", new { hsnSacCode = "abc" }, HttpStatusCode.BadRequest);
        var product = await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/products/{interstate.ProductId}", new { hsnSacCode = "07099990" }, HttpStatusCode.OK);
        Assert.Equal("07099990", product.Text("hsnSacCode"));
        await DeliverAsync(interstate.Id, paid: false);
        Assert.Equal(1, (await SyncAsync(farm)).GetProperty("invoices").GetInt32());

        var business = Assert.Single(factory.ZohoBooks.CreatedIn(org, "contacts"), c => c.Body.Text("contact_name") == "Mumbai Greens");
        Assert.Equal("business_gst", business.Body.Text("gst_treatment"));
        Assert.Equal("27AAPFU0939F1ZV", business.Body.Text("gst_no"));
        Assert.Equal("MH", business.Body.Text("place_of_contact"));
        var igstInvoice = factory.ZohoBooks.CreatedIn(org, "invoices")[1];
        Assert.Equal("MH", igstInvoice.Body.Text("place_of_supply"));
        Assert.Equal("business_gst", igstInvoice.Body.Text("gst_treatment"));
        Assert.Equal("27AAPFU0939F1ZV", igstInvoice.Body.Text("gst_no"));
        var igstLine = Assert.Single(igstInvoice.Body.GetProperty("line_items").EnumerateArray());
        Assert.Equal(FakeZohoBooksClient.Igst0.Id, igstLine.Text("tax_id"));
        Assert.Equal("07099990", igstLine.Text("hsn_or_sac"));

        product = await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/products/{interstate.ProductId}", new { hsnSacCode = "" }, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, product.GetProperty("hsnSacCode").ValueKind);
    }

    [IntegrationFact]
    public async Task OutsideGstDeliveryFeesTokenRefreshAndRevokedAccess()
    {
        var farm = await factory.CreateFarmAsync("zoho-plain");
        var account = factory.ZohoBooks.AddAccount();
        var org = factory.ZohoBooks.AddOrganization(account, "Green Leaf Farm FZE", "INR", gst: false, isDefault: true);
        var status = await ConnectAsync(farm, account);
        Assert.False(status.GetProperty("gstEnabled").GetBoolean());
        Assert.Equal(0, status.GetProperty("unmappedTaxRates").GetArrayLength());

        var first = await CreateOrderAsync(farm);
        await AddDeliveryFeeAsync(first.Id, 50m);
        await DeliverAsync(first.Id, paid: true);
        var synced = await SyncAsync(farm);
        Assert.Equal(1, synced.GetProperty("invoices").GetInt32());
        Assert.Equal(1, synced.GetProperty("payments").GetInt32());

        var items = factory.ZohoBooks.CreatedIn(org, "items");
        Assert.Equal(2, items.Count);
        var fee = Assert.Single(items, i => i.Body.Text("name") == "Delivery fee");
        Assert.Equal("service", fee.Body.Text("product_type"));
        Assert.False(fee.Body.TryGetProperty("hsn_or_sac", out _));
        var invoice = Assert.Single(factory.ZohoBooks.CreatedIn(org, "invoices"));
        Assert.False(invoice.Body.TryGetProperty("place_of_supply", out _));
        Assert.False(invoice.Body.TryGetProperty("gst_treatment", out _));
        var lines = invoice.Body.GetProperty("line_items").EnumerateArray().ToList();
        Assert.Equal([fee.Id], lines.Skip(1).Select(l => l.Text("item_id")));
        Assert.All(lines, l => Assert.False(l.TryGetProperty("tax_id", out _)));
        Assert.Equal(500m, Assert.Single(factory.ZohoBooks.CreatedIn(org, "customerpayments")).Body.GetProperty("amount").GetDecimal());

        // An expiring access token is refreshed at the farm's own data centre; the contact and fee item are reused.
        await ExpireAccessTokenAsync(farm);
        var refreshes = factory.ZohoBooks.Refreshes;
        var second = await CreateOrderAsync(farm, await CustomerIdAsync(first.Id));
        await AddDeliveryFeeAsync(second.Id, 80m);
        await DeliverAsync(second.Id, paid: false);
        Assert.Equal(1, (await SyncAsync(farm)).GetProperty("invoices").GetInt32());
        Assert.Equal(refreshes + 1, factory.ZohoBooks.Refreshes);
        Assert.Equal("https://accounts.zoho.in", factory.ZohoBooks.LastAccountsServer);
        Assert.Single(factory.ZohoBooks.CreatedIn(org, "contacts"));
        Assert.Single(factory.ZohoBooks.CreatedIn(org, "items"), i => i.Body.Text("name") == "Delivery fee");

        // Nothing to send: no token is spent.
        await ExpireAccessTokenAsync(farm);
        refreshes = factory.ZohoBooks.Refreshes;
        Assert.Equal(0, (await SyncAsync(farm)).GetProperty("invoices").GetInt32());
        Assert.Equal(refreshes, factory.ZohoBooks.Refreshes);

        factory.ZohoBooks.RevokeAll();
        var third = await CreateOrderAsync(farm, await CustomerIdAsync(first.Id));
        await DeliverAsync(third.Id, paid: false);
        var revoked = await SyncAsync(farm);
        Assert.Equal(JsonValueKind.String, revoked.GetProperty("error").ValueKind);
        Assert.True(revoked.GetProperty("status").GetProperty("needsReconnect").GetBoolean());
        Assert.Equal(0, revoked.GetProperty("status").GetProperty("failedCount").GetInt32());

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, Path, null, HttpStatusCode.NoContent);
        Assert.False((await farm.Client.GetExpectingOkAsync(Path)).GetProperty("connected").GetBoolean());
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.zoho_books_sync_records where organization_id = @id", farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task ConnectingChecksTheSignInDataCentreAndOneOrganizationPerFarm()
    {
        var farm = await factory.CreateFarmAsync("zoho-guard");
        var other = await factory.CreateFarmAsync("zoho-guard-other");
        await farm.Client.SendExpectingAsync(HttpMethod.Get, $"{Path}/options", null, HttpStatusCode.NotFound);
        await farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.NotFound);

        var start = await farm.Client.PostExpectingAsync($"{Path}/oauth/start", new { }, HttpStatusCode.OK);
        var url = start.Text("authorizeUrl");
        Assert.StartsWith("https://accounts.zoho.com/oauth/v2/auth?scope=ZohoBooks.contacts.CREATE%2CZohoBooks.contacts.READ", url, StringComparison.Ordinal);
        Assert.Contains("client_id=mfm-zoho-books-integration", url, StringComparison.Ordinal);
        Assert.Contains("access_type=offline&prompt=consent", url, StringComparison.Ordinal);
        Assert.Contains("redirect_uri=https%3A%2F%2Fapp.integration.test%2Fintegrations%2Fzoho-books%2Fcallback", url, StringComparison.Ordinal);
        var state = StateFrom(url);

        var account = factory.ZohoBooks.AddAccount();
        var org = factory.ZohoBooks.AddOrganization(account, "Green Leaf Farms Pvt Ltd", "INR", gst: true);
        var code = $"good-{account}-1";
        const string india = "https://accounts.zoho.in";
        await other.Client.PostExpectingAsync($"{Path}/oauth/complete", new { code, state, accountsServer = india }, HttpStatusCode.Forbidden);
        await farm.Client.PostExpectingAsync($"{Path}/oauth/complete", new { code, state = state + "x", accountsServer = india }, HttpStatusCode.BadRequest);
        await farm.Client.PostExpectingAsync($"{Path}/oauth/complete", new { code, state, accountsServer = "https://accounts.zoho.in.example.com" }, HttpStatusCode.BadRequest);
        await farm.Client.PostExpectingAsync($"{Path}/oauth/complete", new { code = "bad-1", state, accountsServer = india }, HttpStatusCode.BadRequest);
        var connected = await farm.Client.PostExpectingAsync($"{Path}/oauth/complete", new { code, state, accountsServer = india, location = "in" }, HttpStatusCode.OK);
        Assert.Equal(org, connected.Text("organizationId"));
        Assert.Equal(india, factory.ZohoBooks.LastAccountsServer);
        Assert.Equal(JsonValueKind.Null, connected.GetProperty("farmStateCode").ValueKind);

        var otherStart = await other.Client.PostExpectingAsync($"{Path}/oauth/start", new { }, HttpStatusCode.OK);
        await other.Client.PostExpectingAsync(
            $"{Path}/oauth/complete", new { code = $"good-{account}-2", state = StateFrom(otherStart.Text("authorizeUrl")), accountsServer = india },
            HttpStatusCode.Conflict);

        // A GST organization needs the farm's state before anything is invoiced.
        var order = await CreateOrderAsync(farm);
        await DeliverAsync(order.Id, paid: false);
        var waiting = await SyncAsync(farm);
        Assert.Contains("GST state", waiting.Text("error"), StringComparison.Ordinal);
        Assert.Equal(0, waiting.GetProperty("failed").GetInt32());

        // Switching organization forgets what was sent to the old one.
        var second = factory.ZohoBooks.AddOrganization(account, "Green Leaf Retail", "INR", gst: false);
        var options = await farm.Client.GetExpectingOkAsync($"{Path}/options");
        Assert.Equal(2, options.GetProperty("organizations").GetArrayLength());
        Assert.Contains(options.GetProperty("taxes").EnumerateArray(), t => t.Text("id") == FakeZohoBooksClient.Igst5.Id && t.GetProperty("isIgst").GetBoolean());
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.zoho_books_sync_records (organization_id, connection_id, entity_type, local_id, remote_id, status)
            select organization_id, id, 'customer', gen_random_uuid(), '1', 'synced' from public.zoho_books_connections where organization_id = @org
            """, ("org", farm.OrganizationId));
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, Path, new { zohoOrganizationId = "999" }, HttpStatusCode.BadRequest);
        var switched = await farm.Client.SendExpectingAsync(HttpMethod.Patch, Path, new { zohoOrganizationId = second }, HttpStatusCode.OK);
        Assert.Equal(second, switched.Text("organizationId"));
        Assert.Equal("Green Leaf Retail", switched.Text("organizationName"));
        Assert.False(switched.GetProperty("gstEnabled").GetBoolean());
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.zoho_books_sync_records where organization_id = @id", farm.OrganizationId));
        Assert.Equal(1, (await SyncAsync(farm)).GetProperty("invoices").GetInt32());
        Assert.Single(factory.ZohoBooks.CreatedIn(second, "invoices"));
    }

    private static async Task<JsonElement> ConnectAsync(TestFarm farm, string account)
    {
        var start = await farm.Client.PostExpectingAsync($"{Path}/oauth/start", new { }, HttpStatusCode.OK);
        return await farm.Client.PostExpectingAsync(
            $"{Path}/oauth/complete",
            new { code = $"good-{account}-{Guid.NewGuid():N}", state = StateFrom(start.Text("authorizeUrl")), accountsServer = "https://accounts.zoho.in", location = "in" },
            HttpStatusCode.OK);
    }

    private static Task<JsonElement> SyncAsync(TestFarm farm) =>
        farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.OK);

    private static string StateFrom(string authorizeUrl) =>
        Uri.UnescapeDataString(new Uri(authorizeUrl).Query.TrimStart('?').Split('&').Single(p => p.StartsWith("state=", StringComparison.Ordinal))["state=".Length..]);

    private static Task ExpireAccessTokenAsync(TestFarm farm) => IntegrationDatabase.ExecuteAsync(
        "update public.zoho_books_connections set access_token_expires_at = now() - interval '1 minute' where organization_id = @org",
        ("org", farm.OrganizationId));

    private static Task<Guid> CustomerIdAsync(Guid orderId) =>
        IntegrationDatabase.ScalarAsync<Guid>("select customer_id from public.sales_orders where id = @id", orderId);

    private static Task AddDeliveryFeeAsync(Guid orderId, decimal fee) => IntegrationDatabase.ExecuteAsync("""
        with fee as (
            insert into public.sales_order_lines (
                organization_id, sales_order_id, line_kind, line_number, product_name, product_sku, quantity_ordered, quantity_allocated, unit_price)
            select organization_id, id, 'delivery_fee', 2, 'Delivery fee', '', 1, 1, @fee from public.sales_orders where id = @id
            returning sales_order_id, line_total)
        update public.sales_orders so set subtotal_amount = subtotal_amount + fee.line_total, total_amount = total_amount + fee.line_total
        from fee where so.id = fee.sales_order_id
        """, ("id", orderId), ("fee", fee));

    private static async Task DeliverAsync(Guid orderId, bool paid)
    {
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set status = 'delivered', actual_delivery_date = order_date where id = @id", ("id", orderId));
        if (paid)
        {
            await IntegrationDatabase.ExecuteAsync("update public.sales_orders set payment_status = 'paid' where id = @id", ("id", orderId));
        }
    }

    private static async Task<(Guid Id, string Number, Guid ProductId)> CreateOrderAsync(TestFarm farm, Guid? existingCustomer = null)
    {
        var customerId = existingCustomer ?? await farm.CreateCustomerAsync();
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 150m);
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            facilityId = farm.RequireFacility(),
            targetDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3)),
            lines = new[] { new { productId, productName = "Sunflower 100g", quantityOrdered = 3, unitPrice = 150m } },
        }, HttpStatusCode.Created);
        return (order.Id(), order.Text("orderNumber"), productId);
    }
}
