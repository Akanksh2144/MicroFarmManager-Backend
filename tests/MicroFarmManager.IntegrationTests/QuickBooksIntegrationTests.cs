using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class QuickBooksIntegrationTests(ApiFactory factory)
{
    private const string Path = "/api/v1/integrations/quickbooks";

    [IntegrationFact]
    public async Task UsCompanyGetsDeliveredOrdersAsInvoicesWithTheirCustomerItemAndPayment()
    {
        var farm = await factory.CreateFarmAsync("qbo-us");
        var before = await farm.Client.GetExpectingOkAsync(Path);
        Assert.True(before.GetProperty("configured").GetBoolean());
        Assert.False(before.GetProperty("connected").GetBoolean());

        var realm = factory.QuickBooks.AddCompany("US", "INR");
        var status = await ConnectAsync(farm, realm);
        Assert.True(status.GetProperty("connected").GetBoolean());
        Assert.Equal("Green Leaf Farm LLC", status.Text("companyName"));
        Assert.True(status.GetProperty("usesAutomatedSalesTax").GetBoolean());
        Assert.Equal(FakeQuickBooksClient.SalesAccount.Id, status.Text("incomeAccountId"));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.quickbooks_connections
            where organization_id = @id
              and (position(convert_to('qb-', 'UTF8') in access_token_ciphertext) > 0
                   or position(convert_to('qb-', 'UTF8') in refresh_token_ciphertext) > 0)
            """, farm.OrganizationId));

        var (orderId, orderNumber) = await CreateOrderAsync(farm);
        var early = await SyncAsync(farm);
        Assert.Equal(0, early.GetProperty("invoices").GetInt32());

        await DeliverAsync(orderId, paid: true);
        var synced = await SyncAsync(farm);
        Assert.Equal(1, synced.GetProperty("invoices").GetInt32());
        Assert.Equal(1, synced.GetProperty("payments").GetInt32());
        Assert.Equal(0, synced.GetProperty("failed").GetInt32());

        var customer = Assert.Single(factory.QuickBooks.CreatedIn(realm, "Customer"));
        Assert.Equal("Green Bowl Cafe", customer.Body.Text("DisplayName"));
        Assert.Equal("orders@greenbowl.example", customer.Body.GetProperty("PrimaryEmailAddr").Text("Address"));
        Assert.True(customer.Body.GetProperty("Taxable").GetBoolean());

        var item = Assert.Single(factory.QuickBooks.CreatedIn(realm, "Item"));
        Assert.Equal("NonInventory", item.Body.Text("Type"));
        Assert.Equal(FakeQuickBooksClient.SalesAccount.Id, item.Body.GetProperty("IncomeAccountRef").Text("value"));

        var invoice = Assert.Single(factory.QuickBooks.CreatedIn(realm, "Invoice"));
        Assert.Equal(orderNumber, invoice.Body.Text("DocNumber"));
        Assert.Equal(customer.Id, invoice.Body.GetProperty("CustomerRef").Text("value"));
        Assert.False(invoice.Body.TryGetProperty("GlobalTaxCalculation", out _));
        var line = Assert.Single(invoice.Body.GetProperty("Line").EnumerateArray());
        Assert.Equal(450m, line.GetProperty("Amount").GetDecimal());
        var detail = line.GetProperty("SalesItemLineDetail");
        Assert.Equal(item.Id, detail.GetProperty("ItemRef").Text("value"));
        Assert.Equal(3m, detail.GetProperty("Qty").GetDecimal());
        Assert.Equal(150m, detail.GetProperty("UnitPrice").GetDecimal());
        Assert.Equal("NON", detail.GetProperty("TaxCodeRef").Text("value"));

        var payment = Assert.Single(factory.QuickBooks.CreatedIn(realm, "Payment"));
        Assert.Equal(450m, payment.Body.GetProperty("TotalAmt").GetDecimal());
        Assert.Equal(invoice.Id, payment.Body.GetProperty("Line")[0].GetProperty("LinkedTxn")[0].Text("TxnId"));

        var again = await SyncAsync(farm);
        Assert.Equal(0, again.GetProperty("invoices").GetInt32());
        Assert.Equal(0, again.GetProperty("payments").GetInt32());
        Assert.Equal(1, again.GetProperty("status").GetProperty("invoicesSynced").GetInt32());
        Assert.Equal(1, again.GetProperty("status").GetProperty("paymentsSynced").GetInt32());

        // An expiring access token is refreshed, and the existing customer and item are reused.
        await ExpireAccessTokenAsync(farm);
        var refreshes = factory.QuickBooks.Refreshes;
        var (secondOrder, _) = await CreateOrderAsync(farm, existingCustomer: await CustomerIdAsync(orderId));
        await DeliverAsync(secondOrder, paid: false);
        var second = await SyncAsync(farm);
        Assert.Equal(1, second.GetProperty("invoices").GetInt32());
        Assert.Equal(refreshes + 1, factory.QuickBooks.Refreshes);
        Assert.Single(factory.QuickBooks.CreatedIn(realm, "Customer"));
        Assert.Equal(2, factory.QuickBooks.CreatedIn(realm, "Item").Count);
        Assert.Equal(2, factory.QuickBooks.CreatedIn(realm, "Invoice").Count);

        // Access revoked from the Intuit side: the farm is asked to connect again.
        factory.QuickBooks.RevokeAll();
        await ExpireAccessTokenAsync(farm);
        var revoked = await SyncAsync(farm);
        Assert.Equal(JsonValueKind.String, revoked.GetProperty("error").ValueKind);
        Assert.True(revoked.GetProperty("status").GetProperty("needsReconnect").GetBoolean());

        await farm.Client.SendExpectingAsync(HttpMethod.Delete, Path, null, HttpStatusCode.NoContent);
        var after = await farm.Client.GetExpectingOkAsync(Path);
        Assert.False(after.GetProperty("connected").GetBoolean());
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.quickbooks_sync_records where organization_id = @id", farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task DeliveryFeeLinesAreInvoicedAsOneDeliveryFeeServiceItem()
    {
        var farm = await factory.CreateFarmAsync("qbo-fee");
        var realm = factory.QuickBooks.AddCompany("US", "INR");
        await ConnectAsync(farm, realm);

        var (orderId, _) = await CreateOrderAsync(farm);
        await AddDeliveryFeeAsync(orderId, 50m);
        await DeliverAsync(orderId, paid: true);
        var synced = await SyncAsync(farm);
        Assert.Equal(1, synced.GetProperty("invoices").GetInt32());
        Assert.Equal(0, synced.GetProperty("failed").GetInt32());

        var items = factory.QuickBooks.CreatedIn(realm, "Item");
        Assert.Equal(2, items.Count);
        var feeItem = Assert.Single(items, i => i.Body.Text("Name") == "Delivery fee");
        Assert.Equal("Service", feeItem.Body.Text("Type"));
        Assert.Equal(50m, feeItem.Body.GetProperty("UnitPrice").GetDecimal());
        Assert.False(feeItem.Body.GetProperty("Taxable").GetBoolean());

        var invoiceLines = Assert.Single(factory.QuickBooks.CreatedIn(realm, "Invoice")).Body.GetProperty("Line").EnumerateArray().ToList();
        Assert.Equal([450m, 50m], invoiceLines.Select(l => l.GetProperty("Amount").GetDecimal()));
        var feeLine = invoiceLines[1];
        Assert.Equal("Delivery fee", feeLine.Text("Description"));
        Assert.Equal(feeItem.Id, feeLine.GetProperty("SalesItemLineDetail").GetProperty("ItemRef").Text("value"));
        Assert.Equal(1m, feeLine.GetProperty("SalesItemLineDetail").GetProperty("Qty").GetDecimal());
        Assert.Equal(500m, Assert.Single(factory.QuickBooks.CreatedIn(realm, "Payment")).Body.GetProperty("TotalAmt").GetDecimal());

        var (secondOrder, _) = await CreateOrderAsync(farm, existingCustomer: await CustomerIdAsync(orderId));
        await AddDeliveryFeeAsync(secondOrder, 80m);
        await DeliverAsync(secondOrder, paid: false);
        Assert.Equal(1, (await SyncAsync(farm)).GetProperty("invoices").GetInt32());
        Assert.Single(factory.QuickBooks.CreatedIn(realm, "Item"), i => i.Body.Text("Name") == "Delivery fee");
        var secondFee = factory.QuickBooks.CreatedIn(realm, "Invoice")[1].Body.GetProperty("Line")[1];
        Assert.Equal(80m, secondFee.GetProperty("Amount").GetDecimal());
        Assert.Equal(feeItem.Id, secondFee.GetProperty("SalesItemLineDetail").GetProperty("ItemRef").Text("value"));
    }

    [IntegrationFact]
    public async Task APaymentSavedBeforeATimeoutIsNotRecordedAgain()
    {
        var farm = await factory.CreateFarmAsync("qbo-timeout");
        var realm = factory.QuickBooks.AddCompany("US", "INR");
        await ConnectAsync(farm, realm);
        var (orderId, _) = await CreateOrderAsync(farm);
        await DeliverAsync(orderId, paid: true);

        factory.QuickBooks.FailAfterSaving(realm, "Payment");
        var timedOut = await SyncAsync(farm);
        Assert.Equal(1, timedOut.GetProperty("invoices").GetInt32());
        Assert.Equal(1, timedOut.GetProperty("failed").GetInt32());
        Assert.Single(factory.QuickBooks.CreatedIn(realm, "Payment"));

        var retried = await SyncAsync(farm);
        Assert.Equal(1, retried.GetProperty("payments").GetInt32());
        Assert.Equal(0, retried.GetProperty("failed").GetInt32());
        Assert.Single(factory.QuickBooks.CreatedIn(realm, "Payment"));

        // Tokens the server can no longer decrypt end the run with a message, not a server error.
        await IntegrationDatabase.ExecuteAsync(
            @"update public.quickbooks_connections set access_token_ciphertext = '\x00'::bytea where organization_id = @org", ("org", farm.OrganizationId));
        var unreadable = await SyncAsync(farm);
        Assert.Contains("can't be read", unreadable.Text("error"), StringComparison.Ordinal);
        Assert.Contains("can't be read", unreadable.GetProperty("status").Text("lastError"), StringComparison.Ordinal);
    }

    [IntegrationFact]
    public async Task OutsideTheUsEachTaxRateNeedsAQuickBooksTaxCode()
    {
        var farm = await factory.CreateFarmAsync("qbo-uk");
        var realm = factory.QuickBooks.AddCompany("GB", "INR", "Green Leaf Farm Ltd");
        var status = await ConnectAsync(farm, realm);
        Assert.False(status.GetProperty("usesAutomatedSalesTax").GetBoolean());

        var options = await farm.Client.GetExpectingOkAsync($"{Path}/options");
        Assert.Contains(options.GetProperty("taxCodes").EnumerateArray(), code => code.Text("id") == FakeQuickBooksClient.ZeroRated.Id);
        Assert.Equal(2, options.GetProperty("incomeAccounts").GetArrayLength());

        var (orderId, orderNumber) = await CreateOrderAsync(farm);
        await DeliverAsync(orderId, paid: false);
        status = await farm.Client.GetExpectingOkAsync(Path);
        Assert.Contains("0", status.GetProperty("unmappedTaxRates").EnumerateArray().Select(r => r.GetString()));

        var failed = await SyncAsync(farm);
        Assert.Equal(0, failed.GetProperty("invoices").GetInt32());
        Assert.Equal(1, failed.GetProperty("failed").GetInt32());
        Assert.Empty(factory.QuickBooks.CreatedIn(realm, "Invoice"));

        var failures = (await farm.Client.GetExpectingOkAsync($"{Path}/failures")).GetProperty("failures");
        var failure = Assert.Single(failures.EnumerateArray());
        Assert.Equal("invoice", failure.Text("entityType"));
        Assert.Equal(orderNumber, failure.Text("label"));
        Assert.Contains("0% tax rate", failure.Text("error"), StringComparison.Ordinal);

        await farm.Client.SendExpectingAsync(HttpMethod.Patch, Path, new { incomeAccountId = "999" }, HttpStatusCode.BadRequest);
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, Path, new { taxMappings = new Dictionary<string, string> { ["lots"] = "7" } }, HttpStatusCode.BadRequest);
        var mapped = await farm.Client.SendExpectingAsync(
            HttpMethod.Patch, Path, new { taxMappings = new Dictionary<string, string> { ["0.00"] = FakeQuickBooksClient.ZeroRated.Id } }, HttpStatusCode.OK);
        Assert.Equal(0, mapped.GetProperty("unmappedTaxRates").GetArrayLength());
        Assert.Equal(FakeQuickBooksClient.ZeroRated.Id, mapped.GetProperty("taxMappings").Text("0"));

        var retried = await farm.Client.PostExpectingAsync($"{Path}/failures/retry", new { }, HttpStatusCode.OK);
        Assert.Equal(1, retried.GetProperty("invoices").GetInt32());
        var invoice = Assert.Single(factory.QuickBooks.CreatedIn(realm, "Invoice"));
        Assert.Equal("TaxExcluded", invoice.Body.Text("GlobalTaxCalculation"));
        Assert.Equal(FakeQuickBooksClient.ZeroRated.Id, invoice.Body.GetProperty("Line")[0].GetProperty("SalesItemLineDetail").GetProperty("TaxCodeRef").Text("value"));
        Assert.False(Assert.Single(factory.QuickBooks.CreatedIn(realm, "Customer")).Body.TryGetProperty("Taxable", out _));
        Assert.Equal(0, (await farm.Client.GetExpectingOkAsync($"{Path}/failures")).GetProperty("failures").GetArrayLength());
    }

    [IntegrationFact]
    public async Task ConnectingChecksTheSignInAndOneCompanyBelongsToOneFarm()
    {
        var farm = await factory.CreateFarmAsync("qbo-guard");
        var other = await factory.CreateFarmAsync("qbo-guard-other");
        await farm.Client.SendExpectingAsync(HttpMethod.Get, $"{Path}/options", null, HttpStatusCode.NotFound);
        await farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.NotFound);

        var start = await farm.Client.PostExpectingAsync($"{Path}/oauth/start", new { }, HttpStatusCode.OK);
        var url = start.Text("authorizeUrl");
        Assert.StartsWith("https://appcenter.intuit.com/connect/oauth2?client_id=mfm-quickbooks-integration&response_type=code", url, StringComparison.Ordinal);
        Assert.Contains("scope=com.intuit.quickbooks.accounting", url, StringComparison.Ordinal);
        Assert.Contains("redirect_uri=https%3A%2F%2Fapp.integration.test%2Fintegrations%2Fquickbooks%2Fcallback", url, StringComparison.Ordinal);
        var state = StateFrom(url);

        var realm = factory.QuickBooks.AddCompany("US", "USD");
        await other.Client.PostExpectingAsync($"{Path}/oauth/complete", new { code = "good-1", state, realmId = realm }, HttpStatusCode.Forbidden);
        await farm.Client.PostExpectingAsync($"{Path}/oauth/complete", new { code = "good-1", state = state + "x", realmId = realm }, HttpStatusCode.BadRequest);
        await farm.Client.PostExpectingAsync($"{Path}/oauth/complete", new { code = "good-1", state, realmId = "12ab" }, HttpStatusCode.BadRequest);
        await farm.Client.PostExpectingAsync($"{Path}/oauth/complete", new { code = "bad-1", state, realmId = realm }, HttpStatusCode.BadRequest);
        await farm.Client.PostExpectingAsync($"{Path}/oauth/complete", new { code = "good-1", state, realmId = realm }, HttpStatusCode.OK);

        var otherStart = await other.Client.PostExpectingAsync($"{Path}/oauth/start", new { }, HttpStatusCode.OK);
        await other.Client.PostExpectingAsync(
            $"{Path}/oauth/complete", new { code = "good-2", state = StateFrom(otherStart.Text("authorizeUrl")), realmId = realm }, HttpStatusCode.Conflict);

        // The farm sells in INR but this company keeps its books in USD.
        var (orderId, orderNumber) = await CreateOrderAsync(farm);
        await DeliverAsync(orderId, paid: false);
        var synced = await SyncAsync(farm);
        Assert.Equal(1, synced.GetProperty("failed").GetInt32());
        var failure = Assert.Single((await farm.Client.GetExpectingOkAsync($"{Path}/failures")).GetProperty("failures").EnumerateArray());
        Assert.Contains($"{orderNumber} is in INR", failure.Text("error"), StringComparison.Ordinal);
    }

    private static async Task<JsonElement> ConnectAsync(TestFarm farm, string realm)
    {
        var start = await farm.Client.PostExpectingAsync($"{Path}/oauth/start", new { }, HttpStatusCode.OK);
        return await farm.Client.PostExpectingAsync(
            $"{Path}/oauth/complete", new { code = $"good-{Guid.NewGuid():N}", state = StateFrom(start.Text("authorizeUrl")), realmId = realm }, HttpStatusCode.OK);
    }

    private static Task<JsonElement> SyncAsync(TestFarm farm) =>
        farm.Client.PostExpectingAsync($"{Path}/sync", new { }, HttpStatusCode.OK);

    private static string StateFrom(string authorizeUrl) =>
        Uri.UnescapeDataString(new Uri(authorizeUrl).Query.TrimStart('?').Split('&').Single(p => p.StartsWith("state=", StringComparison.Ordinal))["state=".Length..]);

    private static Task ExpireAccessTokenAsync(TestFarm farm) => IntegrationDatabase.ExecuteAsync(
        "update public.quickbooks_connections set access_token_expires_at = now() - interval '1 minute' where organization_id = @org",
        ("org", farm.OrganizationId));

    private static Task<Guid> CustomerIdAsync(Guid orderId) =>
        IntegrationDatabase.ScalarAsync<Guid>("select customer_id from public.sales_orders where id = @id", orderId);

    /// <summary>The fee line a Tatsoi order carries, added to a farm-entered order.</summary>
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

    private static async Task<(Guid Id, string Number)> CreateOrderAsync(TestFarm farm, Guid? existingCustomer = null)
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
        return (order.Id(), order.Text("orderNumber"));
    }
}
