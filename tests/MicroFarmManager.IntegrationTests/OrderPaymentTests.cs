using System.Net;
using System.Net.Http.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class OrderPaymentTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task DriverTakesPartPaymentsAtTheStopUntilTheOrderIsPaid()
    {
        var farm = await factory.CreateFarmAsync("stop-cash");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var orderId = await CreateOrderAsync(farm, day, "confirmed");
        var (driver, driverId) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        var (otherDriver, _) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        await farm.Client.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{orderId}/assign", new { driverUserId = driverId }, HttpStatusCode.NoContent);
        var url = $"/api/v1/deliveries/{orderId}/payments";

        using (var notPacked = await driver.PostAsJsonAsync(url, new { amount = 100m, method = "cash" }))
        {
            await notPacked.AssertStatusAsync(HttpStatusCode.Conflict);
        }

        await IntegrationDatabase.ExecuteAsync("update public.sales_orders set status = 'packed' where id = @id", ("id", orderId));
        var total = await IntegrationDatabase.ScalarAsync<decimal>("select total_amount from public.sales_orders where id = @id", orderId);

        using (var notTheirs = await otherDriver.PostAsJsonAsync(url, new { amount = 100m, method = "cash" }))
        {
            await notTheirs.AssertStatusAsync(HttpStatusCode.Forbidden);
        }

        using (var badMethod = await driver.PostAsJsonAsync(url, new { amount = 100m, method = "barter" }))
        {
            await badMethod.AssertStatusAsync(HttpStatusCode.BadRequest);
        }

        var part = await driver.PostExpectingAsync(url, new { amount = 200m, method = "cash" }, HttpStatusCode.OK);
        Assert.Equal(200m, part.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(total - 200m, part.GetProperty("balanceDue").GetDecimal());
        Assert.Equal("partially_paid", part.Text("paymentStatus"));

        using (var tooMuch = await driver.PostAsJsonAsync(url, new { amount = total, method = "cash" }))
        {
            await tooMuch.AssertStatusAsync(HttpStatusCode.BadRequest);
        }

        var stop = (await driver.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}")).EnumerateArray().Single(s => s.Id() == orderId);
        Assert.Equal(200m, stop.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(total, stop.GetProperty("totalAmount").GetDecimal());

        var rest = await driver.PostExpectingAsync(url, new { amount = total - 200m, method = "upi", reference = "UTR 4411" }, HttpStatusCode.OK);
        Assert.Equal("paid", rest.Text("paymentStatus"));
        Assert.Equal(0m, rest.GetProperty("balanceDue").GetDecimal());

        using (var settled = await driver.PostAsJsonAsync(url, new { amount = 1m, method = "cash" }))
        {
            await settled.AssertStatusAsync(HttpStatusCode.Conflict);
        }

        Assert.Equal(2L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.payments p
            join public.sales_orders so on so.id = p.sales_order_id
            where p.sales_order_id = @id and p.gateway_provider is null and p.reference_number = so.order_number
              and p.payment_method in ('cash', 'digital_wallet')
            """, orderId));
        Assert.Equal(2L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.customer_account_ledger l
            join public.payments p on p.id = l.payment_id
            where p.sales_order_id = @id and l.entry_type = 'payment_received'
            """, orderId));

        var history = await farm.Client.GetExpectingOkAsync($"/api/v1/orders/{orderId}/payments");
        Assert.Equal(total, history.GetProperty("amountPaid").GetDecimal());
        var payments = history.GetProperty("payments").EnumerateArray().ToList();
        Assert.Equal(["upi", "cash"], payments.Select(p => p.Text("method")));
        Assert.Contains("UTR 4411", payments[0].Text("notes"));
        Assert.All(payments, p => Assert.False(string.IsNullOrEmpty(p.GetProperty("recordedBy").GetString())));
    }

    [IntegrationFact]
    public async Task OfficeRecordsPaymentsOnConfirmedOrdersOnly()
    {
        var farm = await factory.CreateFarmAsync("office-pay");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2);
        var draftId = await CreateOrderAsync(farm, day, "draft");
        var orderId = await CreateOrderAsync(farm, day, "confirmed");
        var (driver, _) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });

        using (var draft = await farm.Client.PostAsJsonAsync($"/api/v1/orders/{draftId}/payments", new { amount = 50m, method = "cash" }))
        {
            await draft.AssertStatusAsync(HttpStatusCode.Conflict);
        }

        using (var notOffice = await driver.PostAsJsonAsync($"/api/v1/orders/{orderId}/payments", new { amount = 50m, method = "cash" }))
        {
            await notOffice.AssertStatusAsync(HttpStatusCode.Forbidden);
        }

        using (var zero = await farm.Client.PostAsJsonAsync($"/api/v1/orders/{orderId}/payments", new { amount = 0m, method = "card" }))
        {
            await zero.AssertStatusAsync(HttpStatusCode.BadRequest);
        }

        var paid = await farm.Client.PostExpectingAsync($"/api/v1/orders/{orderId}/payments", new { amount = 50.5m, method = "card", notes = "Paid at the market" }, HttpStatusCode.OK);
        Assert.Equal(50.5m, paid.GetProperty("amountPaid").GetDecimal());
        Assert.Equal("partially_paid", paid.Text("paymentStatus"));
        Assert.Equal("card", paid.GetProperty("payments")[0].Text("method"));
        Assert.Equal("partially_paid", await IntegrationDatabase.ScalarAsync<string>(
            "select payment_status::text from public.sales_orders where id = @id", orderId));
    }

    private static async Task<Guid> CreateOrderAsync(TestFarm farm, DateOnly day, string status)
    {
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()));
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = await farm.CreateCustomerAsync(),
            facilityId = farm.RequireFacility(),
            status,
            targetDeliveryDate = day,
            lines = new[] { new { productId, quantityOrdered = 4 } },
        }, HttpStatusCode.Created);
        return order.Id();
    }

    private async Task<(HttpClient Client, Guid UserId)> InviteAndAcceptAsync(TestFarm farm, Dictionary<string, string> areas)
    {
        var email = $"member-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await farm.Client.PostExpectingAsync("/api/v1/organization/members", new { email, displayName = "Ravi", areas }, HttpStatusCode.Created);
        var membershipId = invite.Id();

        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{membershipId}/accept", new { }, HttpStatusCode.OK);
        }

        return (factory.CreateClient(TestTokens.Issue(userId, email, farm.OrganizationId, membershipId)), userId);
    }
}
