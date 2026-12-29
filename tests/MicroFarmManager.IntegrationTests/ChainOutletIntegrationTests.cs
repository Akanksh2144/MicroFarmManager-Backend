using System.Net;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class ChainOutletIntegrationTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task OrdersUseTheOutletAddressTermsAndWarnings()
    {
        var farm = await factory.CreateFarmAsync("chain-orders");
        var zone = await CreateZoneAsync(farm, "Central", "500034");
        var customerId = await ChainAsync(farm, ("Banjara Hills", "500034"), ("Jubilee Hills", "500034"));
        var jubilee = (await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}/locations"))
            .EnumerateArray().Single(l => l.Text("name") == "Jubilee Hills").Id();

        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/customers/{customerId}/locations/{jubilee}", new
        {
            creditLimit = 100m,
            standardDiscountPercent = 10m,
        }, HttpStatusCode.OK);
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/customers/{customerId}/account", new { billingMode = "per_location" }, HttpStatusCode.OK);

        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 150m);
        var tuesday = NextDay(DayOfWeek.Tuesday);
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            customerLocationId = jubilee,
            status = "confirmed",
            targetDeliveryDate = tuesday.ToString("yyyy-MM-dd"),
            lines = new[] { new { productId, quantityOrdered = 2, unitPrice = 150m, taxRatePercent = 0m } },
        }, HttpStatusCode.Created);

        Assert.Equal(jubilee, order.GetProperty("customerLocationId").GetGuid());
        Assert.Equal("500034", order.Text("deliveryPostalCode"));
        Assert.Equal("Jubilee Hills road", order.Text("deliveryAddressLine1"));
        Assert.Equal(270m, order.GetProperty("totalAmount").GetDecimal());
        var warnings = order.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();
        Assert.Contains(warnings, w => w.Contains("not Tuesday"));
        Assert.Contains(warnings, w => w.Contains("credit limit"));

        var statement = await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}/statement");
        Assert.Equal("per_location", statement.Text("billingMode"));
        var jubileeLine = statement.GetProperty("outlets").EnumerateArray().Single(o => o.GetProperty("locationId").GetGuid() == jubilee);
        Assert.Equal(270m, jubileeLine.GetProperty("outstanding").GetDecimal());
        Assert.Equal(zone, (await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}/locations"))
            .EnumerateArray().Single(l => l.Id() == jubilee).GetProperty("deliveryZoneId").GetGuid());
    }

    [IntegrationFact]
    public async Task APincodeBelongsToOneAreaAndRemovingItFlagsOutlets()
    {
        var farm = await factory.CreateFarmAsync("chain-zones");
        var central = await CreateZoneAsync(farm, "Central", "500034", "500033");
        var clash = await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name = "West",
            deliveryDays = new[] { 2 },
            postalCodes = new[] { "500034" },
        }, HttpStatusCode.BadRequest);
        Assert.Contains("Central", clash.GetRawText());

        var match = await farm.Client.GetExpectingOkAsync("/api/v1/delivery-zones/match?postalCode=500%20033");
        Assert.Equal(central, match.GetProperty("zoneId").GetGuid());

        var customerId = await ChainAsync(farm, ("Banjara Hills", "500034"));
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/delivery-zones/{central}", new { postalCodes = new[] { "500033" } }, HttpStatusCode.OK);

        var zone = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/delivery-zones")).EnumerateArray());
        Assert.Equal(1, zone.GetProperty("outletsOutsideArea").GetInt64());
        var outlet = Assert.Single((await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}/locations")).EnumerateArray(), o => o.Text("name") == "Banjara Hills");
        Assert.Equal("active", outlet.Text("status"));
        Assert.True(outlet.GetProperty("outsideArea").GetBoolean());
    }

    [IntegrationFact]
    public async Task OptionalOutletFieldsCanBeCleared()
    {
        var farm = await factory.CreateFarmAsync("outlet-clear");
        var customerId = await farm.CreateCustomerAsync("Third Wave Kondapur");
        var outlet = await farm.Client.PostExpectingAsync($"/api/v1/customers/{customerId}/locations", Outlet("Kondapur", "500084"), HttpStatusCode.Created);
        var path = $"/api/v1/customers/{customerId}/locations/{outlet.Id()}";
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, path, new { addressLine2 = "Floor 2", instructions = "Back door" }, HttpStatusCode.OK);

        var cleared = await farm.Client.SendExpectingAsync(HttpMethod.Patch, path, new { addressLine2 = "", instructions = "  " }, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("addressLine2").ValueKind);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("instructions").ValueKind);
        Assert.Equal("Asha Rao", cleared.Text("contactName"));

        await farm.Client.SendExpectingAsync(HttpMethod.Patch, path, new { addressLine2 = "Floor 3" }, HttpStatusCode.OK);
        var renamed = await farm.Client.SendExpectingAsync(HttpMethod.Patch, path, new { name = "Kondapur X" }, HttpStatusCode.OK);
        Assert.Equal("Kondapur X", renamed.Text("name"));
        Assert.Equal("Floor 3", renamed.Text("addressLine2"));
        Assert.Equal("Asha Rao", renamed.Text("contactName"));
        Assert.Equal("+91 98480 11223", renamed.Text("phone"));
    }

    [IntegrationFact]
    public async Task RequiredOutletAddressFieldsCannotBeBlanked()
    {
        var farm = await factory.CreateFarmAsync("outlet-required");
        var zone = await CreateZoneAsync(farm, "West", "500084");
        var customerId = await farm.CreateCustomerAsync("Third Wave Kondapur");
        var outlet = await farm.Client.PostExpectingAsync($"/api/v1/customers/{customerId}/locations", Outlet("Kondapur", "500084"), HttpStatusCode.Created);
        var path = $"/api/v1/customers/{customerId}/locations/{outlet.Id()}";
        const string Row = "select address_line1 || '|' || city || '|' || postal_code || '|' || coalesce(delivery_zone_id::text, '') from public.customer_locations where id = @id";
        var before = await IntegrationDatabase.ScalarAsync<string>(Row, outlet.Id());
        Assert.EndsWith($"|{zone}", before, StringComparison.Ordinal);

        foreach (var (field, body) in new (string, object)[]
        {
            ("addressLine1", new { addressLine1 = "" }),
            ("city", new { city = "  " }),
            ("postalCode", new { postalCode = "" }),
        })
        {
            var problem = await farm.Client.SendExpectingAsync(HttpMethod.Patch, path, body, HttpStatusCode.BadRequest);
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), $"No {field} error: {problem}");
        }

        Assert.Equal(before, await IntegrationDatabase.ScalarAsync<string>(Row, outlet.Id()));

        var moved = await farm.Client.SendExpectingAsync(HttpMethod.Patch, path, new { city = "Pune" }, HttpStatusCode.OK);
        Assert.Equal("Pune", moved.Text("city"));
    }

    [IntegrationFact]
    public async Task OutletsAlreadyApprovedJoinAnAreaDrawnAroundThem()
    {
        var farm = await factory.CreateFarmAsync("chain-late-area");
        var customerId = await ChainAsync(farm, ("Gachibowli", "500032"), ("Uppal", "500039"));

        var west = await CreateZoneAsync(farm, "West", "500 032");

        var outlets = (await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}/locations")).EnumerateArray().ToDictionary(o => o.Text("name"));
        Assert.Equal(west, outlets["Gachibowli"].GetProperty("deliveryZoneId").GetGuid());
        Assert.False(outlets["Gachibowli"].GetProperty("outsideArea").GetBoolean());
        Assert.Equal(JsonValueKind.Null, outlets["Uppal"].GetProperty("deliveryZoneId").ValueKind);
        var zone = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/delivery-zones")).EnumerateArray());
        Assert.Equal(1, zone.GetProperty("outletCount").GetInt64());
    }

    [IntegrationFact]
    public async Task GroupsCollectSeparateCustomersUnderOneBrand()
    {
        var farm = await factory.CreateFarmAsync("chain-groups");
        var group = await farm.Client.PostExpectingAsync("/api/v1/customer-groups", new { name = "Third Wave franchise", standardDiscountPercent = 5m }, HttpStatusCode.Created);
        await farm.Client.PostExpectingAsync("/api/v1/customer-groups", new { name = "third wave FRANCHISE" }, HttpStatusCode.BadRequest);
        var first = await farm.CreateCustomerAsync("Third Wave Koramangala");
        var second = await farm.CreateCustomerAsync("Third Wave Indiranagar");
        foreach (var customerId in new[] { first, second })
        {
            await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/customers/{customerId}/account", new { groupId = group.Id() }, HttpStatusCode.OK);
        }

        var listed = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/customer-groups")).EnumerateArray());
        Assert.Equal(2, listed.GetProperty("customerIds").GetArrayLength());

        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 100m);
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = first,
            lines = new[] { new { productId, quantityOrdered = 1, unitPrice = 100m, taxRatePercent = 0m } },
        }, HttpStatusCode.Created);
        Assert.Equal(95m, order.GetProperty("totalAmount").GetDecimal());
    }

    private static object Outlet(string name, string postalCode) => new
    {
        name,
        addressLine1 = $"{name} road",
        city = "Hyderabad",
        postalCode,
        contactName = "Asha Rao",
        phone = "+91 98480 11223",
    };

    /// <summary>A customer with these outlets, added by the brand's staff.</summary>
    private static async Task<Guid> ChainAsync(TestFarm farm, params (string Name, string PostalCode)[] outlets)
    {
        var customerId = await farm.CreateCustomerAsync("Third Wave");
        foreach (var (name, postalCode) in outlets)
        {
            await farm.Client.PostExpectingAsync($"/api/v1/customers/{customerId}/locations", Outlet(name, postalCode), HttpStatusCode.Created);
        }

        return customerId;
    }

    private static DateOnly NextDay(DayOfWeek day)
    {
        var date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2);
        while (date.DayOfWeek != day)
        {
            date = date.AddDays(1);
        }

        return date;
    }

    private static async Task<Guid> CreateZoneAsync(TestFarm farm, string name, params string[] postalCodes)
    {
        var zone = await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name,
            deliveryDays = new[] { 1, 4 },
            minimumOrderAmount = 0m,
            postalCodes,
        }, HttpStatusCode.Created);
        return zone.Id();
    }
}
