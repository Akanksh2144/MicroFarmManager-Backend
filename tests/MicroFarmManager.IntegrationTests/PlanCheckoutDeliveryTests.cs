using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// A prepaid plan has one checkout order, which is its payment, and one order per box. Only the
/// boxes are deliveries. A checkout left open after its box arrived once showed customers as overdue.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class PlanCheckoutDeliveryTests(ApiFactory factory)
{
    private static readonly DateOnly Today = FarmClock.TodayInZone("Asia/Kolkata", DateTimeOffset.UtcNow);

    [IntegrationFact]
    public async Task AnOpenCheckoutIsNotLateOnceItsBoxIsDelivered()
    {
        var farm = await factory.CreateFarmAsync("plan-open");
        var customerId = await farm.CreateCustomerAsync();
        var first = Today.AddDays(-2);
        var plan = await SellPlanAsync(farm, customerId, first);
        await DeliverBoxAsync(plan, 1);

        Assert.Equal(first.AddDays(7), await NextDeliveryAsync(farm.Client, customerId));

        // Deliveries lists the three boxes left, and the sales list still holds the checkout alone.
        var deliveries = (await farm.Client.GetExpectingOkAsync("/api/v1/orders?view=deliveries&sort=targetDeliveryDate")).EnumerateArray().ToList();
        Assert.Equal(3, deliveries.Count);
        Assert.All(deliveries, o => Assert.True(o.GetProperty("isPlanBox").GetBoolean()));
        Assert.Equal(first.AddDays(7).ToString("yyyy-MM-dd"), deliveries[0].Text("targetDeliveryDate"));
        Assert.True((await farm.Client.GetExpectingOkAsync($"/api/v1/orders/{deliveries[0].Id()}")).GetProperty("isPlanBox").GetBoolean());
        var sale = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/orders")).EnumerateArray());
        Assert.Equal(plan.CheckoutId, sale.Id());

        var purchase = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/storefront/subscription-purchases")).EnumerateArray());
        Assert.Equal(plan.CheckoutId, purchase.GetProperty("planOnlyOrderId").GetGuid());
    }

    [IntegrationFact]
    public async Task ADeliveredCheckoutKeepsTheNextDateAndCountsOnce()
    {
        var farm = await factory.CreateFarmAsync("plan-delivered");
        var customerId = await farm.CreateCustomerAsync();
        var plan = await SellPlanAsync(farm, customerId, Today);

        // This delivers the first box too.
        await SetStatusAsync(plan.CheckoutId, "delivered");

        Assert.Equal(Today.AddDays(7), await NextDeliveryAsync(farm.Client, customerId));
        var stats = await farm.Client.GetExpectingOkAsync($"/api/v1/analytics/deliveries?from={Today:yyyy-MM-dd}&to={Today:yyyy-MM-dd}");
        Assert.Equal(1, stats.GetProperty("outcomes").EnumerateArray()
            .Where(o => o.Text("id") is "on_time" or "late").Sum(o => o.GetProperty("value").GetInt32()));
    }

    [IntegrationFact]
    public async Task ALateOrderStillShowsNextToAPlan()
    {
        var farm = await factory.CreateFarmAsync("plan-late");
        var customerId = await farm.CreateCustomerAsync();
        await SellPlanAsync(farm, customerId, Today.AddDays(3));
        var late = await InsertOrderAsync(farm, customerId, Today.AddDays(-4));

        Assert.Equal(Today.AddDays(-4), await NextDeliveryAsync(farm.Client, customerId));
        Assert.Contains(await DeliveryIdsAsync(farm), id => id == late);
    }

    [IntegrationFact]
    public async Task ImportedStopsAreNotANextDelivery()
    {
        var farm = await factory.CreateFarmAsync("plan-import");
        var customerId = await farm.CreateCustomerAsync();
        var stop = await InsertOrderAsync(farm, customerId, Today.AddDays(-30));
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set internal_notes = 'spreadsheet:import' where id = @id", ("id", stop));

        Assert.Null(await NextDeliveryAsync(farm.Client, customerId));
        Assert.Empty(await DeliveryIdsAsync(farm));
    }

    [IntegrationFact]
    public async Task ACheckoutThatAlsoSoldProductsIsADelivery()
    {
        var farm = await factory.CreateFarmAsync("plan-mixed");
        var customerId = await farm.CreateCustomerAsync();
        var productId = await farm.CreateProductAsync(await farm.CreateCropAsync());
        var plan = await SellPlanAsync(farm, customerId, Today.AddDays(1));
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.sales_order_lines (
                organization_id, sales_order_id, line_kind, line_number, product_id, product_name, product_sku, quantity_ordered, unit_price)
            values (@org, @order, 'product', 2, @product, 'Sunflower 100g', 'SUN', 1, 150)
            """, ("org", farm.OrganizationId), ("order", plan.CheckoutId), ("product", productId));
        await DeliverBoxAsync(plan, 1);

        Assert.Equal(Today.AddDays(1), await NextDeliveryAsync(farm.Client, customerId));
        Assert.Contains(await DeliveryIdsAsync(farm), id => id == plan.CheckoutId);
        Assert.Contains(await ScanAsync(farm), id => id == plan.CheckoutId);
    }

    [IntegrationFact]
    public async Task PausedAndCancelledPlansHaveNoNextDelivery()
    {
        var farm = await factory.CreateFarmAsync("plan-stopped");
        foreach (var status in new[] { "paused", "cancelled" })
        {
            var customerId = await farm.CreateCustomerAsync($"Stopped {status}");
            var plan = await SellPlanAsync(farm, customerId, Today.AddDays(1));
            await IntegrationDatabase.ExecuteAsync(
                "update public.branded_subscription_purchases set status = @status where id = @id",
                ("status", status), ("id", plan.PurchaseId));
            Assert.Null(await NextDeliveryAsync(farm.Client, customerId));
        }

        Assert.Empty(await DeliveryIdsAsync(farm));
        Assert.Empty(await ScanAsync(farm));
    }

    [IntegrationFact]
    public async Task APlanRecordedByStaffUsesItsOwnDate()
    {
        var farm = await factory.CreateFarmAsync("plan-staff");
        var customerId = await farm.CreateCustomerAsync();
        await SellPlanAsync(farm, customerId, Today.AddDays(5), withCheckout: false);

        Assert.Equal(Today.AddDays(5), await NextDeliveryAsync(farm.Client, customerId));
    }

    [IntegrationFact]
    public async Task AlertsNameTheBoxAndNotItsCheckout()
    {
        var farm = await factory.CreateFarmAsync("plan-alert");
        var plan = await SellPlanAsync(farm, await farm.CreateCustomerAsync(), Today.AddDays(1));

        Assert.Equal(await BoxIdAsync(plan, 1), Assert.Single(await ScanAsync(farm)));
        Assert.Empty(await ScanAsync(farm));
    }

    [IntegrationFact]
    public async Task MembersWithoutOrderAccessGetNoDate()
    {
        var farm = await factory.CreateFarmAsync("plan-member");
        var customerId = await farm.CreateCustomerAsync();
        await SellPlanAsync(farm, customerId, Today.AddDays(1));

        using var withOrders = await InviteAsync(farm, new() { ["customers"] = "view", ["orders"] = "view" });
        Assert.Equal(Today.AddDays(1), await NextDeliveryAsync(withOrders, customerId));
        using var without = await InviteAsync(farm, new() { ["customers"] = "view" });
        Assert.Null(await NextDeliveryAsync(without, customerId));
    }

    [IntegrationFact]
    public async Task TheAssistantToolsCountBoxesAndMarkTheCheckoutAsAPayment()
    {
        var farm = await factory.CreateFarmAsync("plan-mcp");
        var plan = await SellPlanAsync(farm, await farm.CreateCustomerAsync(), Today.AddDays(1));
        var token = await farm.Client.PostExpectingAsync("/api/v1/mcp-tokens", new { name = "Test", expiresInDays = 30 }, HttpStatusCode.Created);
        await using var mcp = await ConnectAsync(token.Text("secret"));

        var customer = Assert.Single((await CallAsync(mcp, "list_customers")).GetProperty("customers").EnumerateArray());
        Assert.Equal(4, customer.GetProperty("openOrders").GetInt32());
        // The next 14 days hold the checkout and the first two boxes.
        var orders = (await CallAsync(mcp, "list_orders")).GetProperty("orders").EnumerateArray().ToList();
        Assert.Equal(3, orders.Count);
        Assert.Single(orders, o => o.GetProperty("planPayment").GetBoolean());

        await IntegrationDatabase.ExecuteAsync(
            "update public.branded_subscription_purchases set status = 'paused' where id = @id", ("id", plan.PurchaseId));
        Assert.True(Assert.Single((await CallAsync(mcp, "list_orders")).GetProperty("orders").EnumerateArray())
            .GetProperty("planPayment").GetBoolean());
    }

    private sealed record Plan(Guid PurchaseId, Guid CheckoutId);

    /// <summary>Sells a plan of four weekly boxes. The database adds the box orders when there is a checkout.</summary>
    private static async Task<Plan> SellPlanAsync(TestFarm farm, Guid customerId, DateOnly firstDay, bool withCheckout = true)
    {
        var (planId, purchaseId) = (Guid.NewGuid(), Guid.NewGuid());
        var checkoutId = withCheckout ? await InsertOrderAsync(farm, customerId, firstDay) : (Guid?)null;
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.branded_subscription_plans (id, organization_id, name, box_size_grams, delivery_count, price)
            values (@plan, @org, @name, 100, 4, 999);
            insert into public.branded_subscription_purchases (id, organization_id, plan_id, customer_id, sales_order_id,
                status, boxes_total, paid_amount, first_delivery_date, next_delivery_date, box_size_grams)
            values (@purchase, @org, @plan, @customer, @checkout::uuid, 'active', 4, 999, @day, @day, 100);
            """,
            ("plan", planId), ("org", farm.OrganizationId), ("name", $"Month {planId:N}"[..20]), ("purchase", purchaseId),
            ("customer", customerId), ("checkout", checkoutId), ("day", firstDay));
        return new Plan(purchaseId, checkoutId ?? Guid.Empty);
    }

    /// <summary>An order with one line that isn't a catalog product, like the line a plan checkout has.</summary>
    private static async Task<Guid> InsertOrderAsync(TestFarm farm, Guid customerId, DateOnly day)
    {
        var id = Guid.NewGuid();
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.sales_orders (id, organization_id, facility_id, customer_id, order_number, status, payment_status,
                order_date, target_delivery_date, currency,
                delivery_recipient_name, delivery_phone, delivery_address_line1, delivery_city, delivery_postal_code, delivery_country)
            values (@id, @org, @facility, @customer, @number, 'confirmed', 'paid', @ordered, @day, 'INR',
                'Plan Buyer', '7000003001', '7 Farm Road', 'Bengaluru', '560001', 'IN');
            insert into public.sales_order_lines (
                organization_id, sales_order_id, line_kind, line_number, product_name, product_sku, quantity_ordered, unit_price)
            values (@org, @id, 'product', 1, 'Month', 'PLAN', 1, 999);
            """,
            ("id", id), ("org", farm.OrganizationId), ("facility", farm.RequireFacility()), ("customer", customerId),
            ("number", $"plan-{id:N}"[..20]), ("ordered", day.AddDays(-7)), ("day", day));
        return id;
    }

    private static Task<Guid> BoxIdAsync(Plan plan, int number) => IntegrationDatabase.ScalarAsync<Guid>(
        "select id from public.sales_orders where subscription_delivery_purchase_id = @purchase and subscription_delivery_number = @number",
        ("purchase", plan.PurchaseId), ("number", number));

    private static async Task DeliverBoxAsync(Plan plan, int number) => await SetStatusAsync(await BoxIdAsync(plan, number), "delivered");

    private static Task SetStatusAsync(Guid orderId, string status) => IntegrationDatabase.ExecuteAsync(
        "update public.sales_orders set status = @status::text::public.sales_order_status, delivered_at = now() where id = @id",
        ("status", status), ("id", orderId));

    private static async Task<DateOnly?> NextDeliveryAsync(HttpClient client, Guid customerId)
    {
        var customers = await client.GetExpectingOkAsync("/api/v1/customers");
        var customer = customers.EnumerateArray().Single(c => c.Id() == customerId);
        return customer.TryGetProperty("nextDeliveryDate", out var day) && day.ValueKind == JsonValueKind.String
            ? DateOnly.ParseExact(day.GetString()!, "yyyy-MM-dd")
            : null;
    }

    private static async Task<List<Guid>> DeliveryIdsAsync(TestFarm farm) =>
        [.. (await farm.Client.GetExpectingOkAsync("/api/v1/orders?view=deliveries")).EnumerateArray().Select(o => o.Id())];

    /// <summary>Runs the alert scan and returns the orders it raised new alerts for.</summary>
    private static async Task<List<Guid>> ScanAsync(TestFarm farm)
    {
        var scan = await farm.Client.PostExpectingAsync("/api/v1/notifications/scan", new { }, HttpStatusCode.OK);
        return [.. scan.GetProperty("alerts").EnumerateArray().Select(a => a.GetProperty("entityId").GetGuid())];
    }

    private async Task<HttpClient> InviteAsync(TestFarm farm, Dictionary<string, string> areas)
    {
        var email = $"member-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await farm.Client.PostExpectingAsync("/api/v1/organization/members", new
        {
            email,
            displayName = "Ravi",
            areas,
            owner = false,
            allFacilities = true,
        }, HttpStatusCode.Created);
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{invite.Id()}/accept", new { }, HttpStatusCode.OK);
        }

        return factory.CreateClient(TestTokens.Issue(userId, email, farm.OrganizationId, invite.Id()));
    }

    private async Task<McpClient> ConnectAsync(string token)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            http, NullLoggerFactory.Instance, ownsHttpClient: true));
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool)
    {
        var result = await client.CallToolAsync(tool, new Dictionary<string, object?>());
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        Assert.False(result.IsError == true, $"{tool} failed: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }
}
