using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class DeliveryImportTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task ImportedSheetStaysOnItsDay()
    {
        var farm = await factory.CreateFarmAsync("import-day");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Asha", "9876543210", "2 packs sunflower", 17.41, 78.36),
            Stop("Bala", "9123456780", "1 pack radish", 17.42, 78.37),
        ]), HttpStatusCode.OK);

        var listed = (await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}"))
            .EnumerateArray()
            .ToList();
        Assert.Equal(2, listed.Count);

        var next = (await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day.AddDays(1):yyyy-MM-dd}"))
            .EnumerateArray()
            .ToList();
        Assert.Empty(next);
    }

    [IntegrationFact]
    public async Task SpreadsheetStopCanBeDeliveredWithoutSettingAsidePacks()
    {
        var farm = await factory.CreateFarmAsync("import-deliver");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Asha", "9876543210", "2 packs sunflower", 17.41, 78.36),
        ]), HttpStatusCode.OK);

        var stop = (await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}"))
            .EnumerateArray()
            .Single();
        Assert.Equal("packed", stop.Text("status"));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            """
            select count(*) from public.sales_order_allocations
            where organization_id = @id
            """,
            farm.OrganizationId));

        await farm.Client.PostExpectingAsync(
            $"/api/v1/deliveries/{stop.Id()}/deliver",
            new { recipientName = "Asha" },
            HttpStatusCode.NoContent);

        var after = (await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}"))
            .EnumerateArray()
            .Single();
        Assert.Equal("delivered", after.Text("status"));
    }

    [IntegrationFact]
    public async Task ImportKeepsThePackNoteAndDoesNotCreateAProduct()
    {
        var farm = await factory.CreateFarmAsync("import-note");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var imported = await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Asha", "9876543210", "2 packs sunflower", 17.41, 78.36),
            Stop("Bala", "9123456780", "   ", 17.42, 78.37),
        ]), HttpStatusCode.OK);
        Assert.Equal(2, imported.GetProperty("created").GetInt32());

        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.products where organization_id = @id",
            farm.OrganizationId));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            """
            select count(*)
            from public.sales_order_lines l
            join public.sales_orders o on o.id = l.sales_order_id and o.organization_id = l.organization_id
            where o.organization_id = @id
              and o.delivery_recipient_name = 'Asha'
              and l.product_id is null
              and l.product_sku = ''
              and l.product_name = '2 packs sunflower'
              and l.quantity_ordered = 1
              and l.unit_price = 0
            """,
            farm.OrganizationId));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            """
            select count(*)
            from public.sales_order_lines l
            join public.sales_orders o on o.id = l.sales_order_id and o.organization_id = l.organization_id
            where o.organization_id = @id
              and o.delivery_recipient_name = 'Bala'
              and l.product_id is null
              and l.product_name = 'Delivery stop'
            """,
            farm.OrganizationId));

        var listed = (await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}"))
            .EnumerateArray()
            .ToList();
        Assert.Equal(2, listed.Count);
        Assert.All(listed, stop => Assert.Equal(1, stop.GetProperty("lineCount").GetInt32()));

        var orderId = listed.Single(stop => stop.Text("recipientName") == "Asha").Id();
        var detail = await farm.Client.GetExpectingOkAsync($"/api/v1/orders/{orderId}");
        var line = Assert.Single(detail.GetProperty("lines").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, line.GetProperty("productId").ValueKind);
        Assert.Equal("2 packs sunflower", line.GetProperty("productName").GetString());
    }

    [IntegrationFact]
    public async Task ImportCreatesPackedStopsAndReuploadReplacesOpenOnes()
    {
        var farm = await factory.CreateFarmAsync("import");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var first = await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Asha", "9876543210", "2 packs sunflower", 17.41, 78.36),
            Stop("Bala", "9123456780", "1 pack radish", 17.42, 78.37),
        ], pickup: true), HttpStatusCode.OK);
        Assert.Equal(2, first.GetProperty("created").GetInt32());
        Assert.Equal(0, first.GetProperty("updated").GetInt32());
        Assert.Equal(0, first.GetProperty("cancelled").GetInt32());
        Assert.True(first.GetProperty("pickupUpdated").GetBoolean());

        var listed = (await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}"))
            .EnumerateArray()
            .ToList();
        Assert.Equal(2, listed.Count);
        Assert.All(listed, stop =>
        {
            Assert.Equal("packed", stop.Text("status"));
            Assert.Equal(JsonValueKind.Null, stop.GetProperty("assignedDriverUserId").ValueKind);
        });
        Assert.Contains(listed, stop => stop.Text("instructions") == "2 packs sunflower");

        var pickup = await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries/pickup?date={day:yyyy-MM-dd}");
        Assert.Equal(17.40, pickup.GetProperty("latitude").GetDouble(), 5);
        Assert.Equal(78.35, pickup.GetProperty("longitude").GetDouble(), 5);

        var asha = listed.Single(stop => stop.Text("recipientName") == "Asha");
        var (driver, driverId) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        await farm.Client.SendExpectingAsync(
            HttpMethod.Post,
            $"/api/v1/deliveries/{asha.Id()}/assign",
            new { driverUserId = driverId },
            HttpStatusCode.NoContent);
        await driver.SendExpectingAsync(HttpMethod.Post, $"/api/v1/deliveries/{asha.Id()}/start", new { }, HttpStatusCode.NoContent);

        var again = await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Asha Rao", "9876543210", "2 packs sunflower", 17.41, 78.36),
            Stop("Chitra", "9000000001", "pea shoots", 17.43, 78.38),
        ]), HttpStatusCode.OK);
        Assert.Equal(1, again.GetProperty("created").GetInt32());
        Assert.Equal(0, again.GetProperty("updated").GetInt32());
        Assert.Equal(1, again.GetProperty("cancelled").GetInt32());
        Assert.Equal(1, again.GetProperty("skipped").GetInt32());

        Assert.Equal("out_for_delivery", await IntegrationDatabase.ScalarAsync<string>(
            "select status::text from public.sales_orders where id = @id", asha.Id()));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.customers where organization_id = @id and phone like '%9876543210%'",
            farm.OrganizationId));
        Assert.Equal(1L, await HolderCountAsync(farm.OrganizationId));
        Assert.Equal("spreadsheet", await IntegrationDatabase.ScalarAsync<string>(
            "select string_agg(distinct channel, ',') from public.sales_orders where organization_id = @id", farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task ImportThenAssignHidesTheStopFromOtherDrivers()
    {
        var farm = await factory.CreateFarmAsync("import-assign");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Deepa", "9888888888", "mix", 17.44, 78.39),
        ]), HttpStatusCode.OK);

        var stopId = (await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}"))
            .EnumerateArray()
            .Single()
            .Id();
        var (driverA, driverAId) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        var (driverB, _) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });

        // Unassigned stops stay with the farm / dispatchers — drivers do not see the free pool.
        var beforeA = await driverA.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}");
        Assert.DoesNotContain(beforeA.EnumerateArray(), s => s.Id() == stopId);
        var beforeB = await driverB.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}");
        Assert.DoesNotContain(beforeB.EnumerateArray(), s => s.Id() == stopId);

        await farm.Client.SendExpectingAsync(
            HttpMethod.Post,
            $"/api/v1/deliveries/{stopId}/assign",
            new { driverUserId = driverAId },
            HttpStatusCode.NoContent);

        var assigned = await driverA.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}");
        Assert.Contains(assigned.EnumerateArray(), s => s.Id() == stopId);
        var other = await driverB.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}");
        Assert.DoesNotContain(other.EnumerateArray(), s => s.Id() == stopId);
    }

    [IntegrationFact]
    public async Task ImportCreatesTwoStopsWhenTheyShareAPhone()
    {
        var farm = await factory.CreateFarmAsync("import-same-phone");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var imported = await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Asha", "9876543210", "2 packs sunflower", 17.41, 78.36),
            Stop("Asha Rao", "9876543210", "1 pack radish", 17.42, 78.37),
        ]), HttpStatusCode.OK);
        Assert.Equal(2, imported.GetProperty("created").GetInt32());

        var listed = (await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}"))
            .EnumerateArray()
            .ToList();
        Assert.Equal(2, listed.Count);
        Assert.Contains(listed, stop => stop.Text("customerName") == "Asha");
        Assert.Contains(listed, stop => stop.Text("customerName") == "Asha Rao");
        Assert.Contains(listed, stop => stop.Text("instructions") == "2 packs sunflower");
        Assert.Contains(listed, stop => stop.Text("instructions") == "1 pack radish");
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.customers where organization_id = @id and phone like '%9876543210%'",
            farm.OrganizationId));
    }

    [IntegrationFact]
    public async Task ImportDoesNotAttachStopsToAnExistingCustomer()
    {
        var farm = await factory.CreateFarmAsync("import-no-customers");
        var customer = await farm.Client.PostExpectingAsync("/api/v1/customers", new
        {
            name = "Kitchen Name",
            customerType = "restaurant",
            phone = "9876543210",
            email = "kitchen@example.test",
            currency = "INR",
            deliveryCountry = "IN",
            deliveryAddressLine1 = "12 MG Road",
            deliveryCity = "Bengaluru",
            deliveryPostalCode = "560001",
        }, HttpStatusCode.Created);
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Sheet Name", "9876543210", "sunflower", 17.41, 78.36),
        ]), HttpStatusCode.OK);

        Assert.NotEqual(customer.Id(), await StopCustomerIdAsync(farm.OrganizationId, "Sheet Name"));
        Assert.Equal(await HolderIdAsync(farm.OrganizationId), await StopCustomerIdAsync(farm.OrganizationId, "Sheet Name"));
        await AssertCustomerUnchangedAsync(farm.OrganizationId);

        await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Sheet Name Updated", "9876543210", "radish", 17.44, 78.39),
        ]), HttpStatusCode.OK);
        Assert.Equal(await HolderIdAsync(farm.OrganizationId), await StopCustomerIdAsync(farm.OrganizationId, "Sheet Name Updated"));
        await AssertCustomerUnchangedAsync(farm.OrganizationId);

        var next = day.AddDays(1);
        await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(next, [
            Stop("New Person", "9000000099", "pea", 17.45, 78.40),
        ]), HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(next, [
            Stop("New Person", "9000000099", "pea", 17.45, 78.40),
            Stop("Another Person", "9000000088", "mix", 17.46, 78.41),
        ]), HttpStatusCode.OK);

        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            """
            select count(*) from public.customers
            where organization_id = @id
              and (phone like '%9000000099%' or phone like '%9000000088%'
                   or name in ('Sheet Name', 'Sheet Name Updated', 'New Person', 'Another Person'))
            """,
            farm.OrganizationId));
        Assert.Equal(1L, await HolderCountAsync(farm.OrganizationId));
        await AssertCustomerUnchangedAsync(farm.OrganizationId);

        var listed = (await farm.Client.GetExpectingOkAsync("/api/v1/customers?includeInactive=true"))
            .EnumerateArray()
            .ToList();
        Assert.Contains(listed, row => row.Text("name") == "Kitchen Name");
        Assert.DoesNotContain(listed, row => row.Text("accountNumber") == DeliveryImport.RouteHolderAccount);
        var searched = await farm.Client.GetExpectingOkAsync("/api/v1/customers?includeInactive=true&search=Delivery");
        Assert.DoesNotContain(searched.EnumerateArray(), row => row.Text("accountNumber") == DeliveryImport.RouteHolderAccount);
    }

    static Task<Guid> HolderIdAsync(Guid organizationId) =>
        IntegrationDatabase.ScalarAsync<Guid>(
            $"select id from public.customers where organization_id = @id and account_number = '{DeliveryImport.RouteHolderAccount}'",
            organizationId);

    static Task<Guid> StopCustomerIdAsync(Guid organizationId, string recipientName) =>
        IntegrationDatabase.ScalarAsync<Guid>(
            $"select customer_id from public.sales_orders where organization_id = @id and delivery_recipient_name = '{recipientName.Replace("'", "''", StringComparison.Ordinal)}'",
            organizationId);

    static Task<long> HolderCountAsync(Guid organizationId) =>
        IntegrationDatabase.ScalarAsync<long>(
            $"""
            select count(*) from public.customers
            where organization_id = @id
              and account_number = '{DeliveryImport.RouteHolderAccount}'
              and name = 'Delivery stops'
              and is_active = false
              and phone is null
              and email is null
            """,
            organizationId);

    static async Task AssertCustomerUnchangedAsync(Guid organizationId)
    {
        Assert.Equal("Kitchen Name", await IntegrationDatabase.ScalarAsync<string>(
            "select name from public.customers where organization_id = @id and phone = '9876543210'",
            organizationId));
        Assert.Equal("12 MG Road", await IntegrationDatabase.ScalarAsync<string>(
            "select delivery_address_line1 from public.customers where organization_id = @id and phone = '9876543210'",
            organizationId));
        Assert.Equal("kitchen@example.test", await IntegrationDatabase.ScalarAsync<string>(
            "select email from public.customers where organization_id = @id and phone = '9876543210'",
            organizationId));
    }

    [IntegrationFact]
    public async Task ImportRejectsTheSameOrderIdTwice()
    {
        var farm = await factory.CreateFarmAsync("import-dup-id");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        using var response = await farm.Client.PostAsJsonAsync(
            "/api/v1/deliveries/import",
            Body(day, [
                Stop("Asha", "9876543210", "sunflower", 17.41, 78.36, "MGM-1"),
                Stop("Bala", "9123456780", "radish", 17.42, 78.37, "MGM-1"),
            ]));
        await response.AssertStatusAsync(HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task SpreadsheetStopsStayOffOpenOrders()
    {
        var farm = await factory.CreateFarmAsync("import-hidden-orders");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Varma", "7680979214", "mix", 17.41, 78.36),
        ], pickup: true), HttpStatusCode.OK);

        var deliveries = (await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}"))
            .EnumerateArray()
            .ToList();
        Assert.Contains(deliveries, stop => stop.Text("recipientName") == "Varma");

        var open = (await farm.Client.GetExpectingOkAsync($"/api/v1/orders?view=open&from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}"))
            .EnumerateArray()
            .ToList();
        Assert.DoesNotContain(open, order => order.Text("customerName") == "Varma");

        var history = await farm.Client.GetExpectingOkAsync($"/api/v1/orders/history?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}");
        Assert.Equal(0, history.GetProperty("total").GetInt32());
    }

    [IntegrationFact]
    public async Task ImportAssignsAStopWhenTheDriverNameMatches()
    {
        var farm = await factory.CreateFarmAsync("import-assign-name");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var (_, driverId) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" }, "Ravi Kumar");
        await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Asha", "9876500001", "mix", 17.41, 78.36, assignedTo: "  ravi   kumar "),
            Stop("Bala", "9876500002", "mix", 17.42, 78.37),
        ]), HttpStatusCode.OK);

        var listed = (await farm.Client.GetExpectingOkAsync($"/api/v1/deliveries?date={day:yyyy-MM-dd}"))
            .EnumerateArray()
            .ToList();
        Assert.Equal(driverId, listed.Single(stop => stop.Text("recipientName") == "Asha").GetProperty("assignedDriverUserId").GetGuid());
        Assert.Equal(JsonValueKind.Null, listed.Single(stop => stop.Text("recipientName") == "Bala").GetProperty("assignedDriverUserId").ValueKind);
    }

    [IntegrationFact]
    public async Task ImportRejectsAnAssigneeWhoIsNotOnTheFarm()
    {
        var farm = await factory.CreateFarmAsync("import-assign-unknown");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var problem = await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Asha", "9876500011", "mix", 17.41, 78.36, assignedTo: "Nobody"),
        ]), HttpStatusCode.BadRequest);
        Assert.Contains("not on this farm", problem.GetProperty("errors").GetProperty("stops[0].assignedTo")[0].GetString());
    }

    [IntegrationFact]
    public async Task ImportRejectsAMemberWhoCannotDeliver()
    {
        var farm = await factory.CreateFarmAsync("import-assign-grower");
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        await InviteAndAcceptAsync(farm, new() { ["tasks"] = "view" }, "Priya");
        var problem = await farm.Client.PostExpectingAsync("/api/v1/deliveries/import", Body(day, [
            Stop("Asha", "9876500021", "mix", 17.41, 78.36, assignedTo: "Priya"),
        ]), HttpStatusCode.BadRequest);
        Assert.Contains("can't take deliveries", problem.GetProperty("errors").GetProperty("stops[0].assignedTo")[0].GetString());
    }

    [IntegrationFact]
    public async Task DriverCannotImportASpreadsheet()
    {
        var farm = await factory.CreateFarmAsync("import-forbid");
        var (driver, _) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        using var response = await driver.PostAsJsonAsync(
            "/api/v1/deliveries/import",
            Body(day, [Stop("Esha", "9111111111", "mix", 17.4, 78.4)]));
        await response.AssertStatusAsync(HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task DispatcherCanDownloadTheSpreadsheetTemplate()
    {
        var farm = await factory.CreateFarmAsync("import-template");
        using var response = await farm.Client.GetAsync("/api/v1/deliveries/spreadsheet-template");
        await response.AssertStatusAsync(HttpStatusCode.OK);
        Assert.Equal(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            response.Content.Headers.ContentType?.MediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 100);
        Assert.Equal(0x50, bytes[0]);
        Assert.Equal(0x4B, bytes[1]);
    }

    [IntegrationFact]
    public async Task DriverCannotDownloadTheSpreadsheetTemplate()
    {
        var farm = await factory.CreateFarmAsync("import-template-forbid");
        var (driver, _) = await InviteAndAcceptAsync(farm, new() { ["deliveries"] = "edit" });
        using var response = await driver.GetAsync("/api/v1/deliveries/spreadsheet-template");
        await response.AssertStatusAsync(HttpStatusCode.Forbidden);
    }

    static object Body(DateOnly day, object[] stops, bool pickup = false) => new
    {
        date = day,
        pickup = pickup
            ? new { name = "Farm", address = "Manikonda", latitude = 17.40, longitude = 78.35 }
            : null,
        stops,
    };

    static object Stop(string name, string phone, string pack, double lat, double lng, string? orderId = null, string? assignedTo = null) => new
    {
        name,
        phone,
        email = $"{name.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant()}@example.test",
        address = $"{name} house, Manikonda",
        packDetails = pack,
        latitude = lat,
        longitude = lng,
        orderId,
        assignedTo,
    };

    async Task<(HttpClient Client, Guid UserId)> InviteAndAcceptAsync(
        TestFarm farm,
        Dictionary<string, string> areas,
        string displayName = "Ravi")
    {
        var email = $"member-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await farm.Client.PostExpectingAsync(
            "/api/v1/organization/members",
            new { email, displayName, areas },
            HttpStatusCode.Created);

        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{invite.Id()}/accept", new { }, HttpStatusCode.OK);
        }

        return (factory.CreateClient(TestTokens.Issue(userId, email, farm.OrganizationId, invite.Id())), userId);
    }
}
