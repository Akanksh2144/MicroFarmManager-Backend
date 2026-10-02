using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Npgsql;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// The API login bypasses RLS, so the database itself refuses a reference from one farm's row
/// to another farm's outlet, customer, group, delivery area or facility.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class TenantForeignKeyTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task RowsCannotPointAtAnotherFarmsRows()
    {
        var mine = await FarmAsync("fk-mine");
        var theirs = await FarmAsync("fk-theirs");
        var orderId = (await mine.Farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = mine.CustomerId,
            lines = new[] { new { productId = await ProductAsync(mine.Farm), quantityOrdered = 1, unitPrice = 100m, taxRatePercent = 0m } },
        }, HttpStatusCode.Created)).Id();
        var creditRequestId = await CreditRequestAsync(mine);

        foreach (var (sql, id, mineValue, theirValue) in new (string, Guid, Guid, Guid)[]
        {
            ("update public.buyer_credit_requests set customer_location_id = @value where id = @id", creditRequestId, mine.OutletId, theirs.OutletId),
            ("update public.buyer_credit_requests set customer_id = @value where id = @id", creditRequestId, mine.CustomerId, theirs.CustomerId),
            ("update public.customer_locations set customer_id = @value where id = @id", mine.SpareOutletId, mine.CustomerId, theirs.CustomerId),
            ("update public.customer_locations set delivery_zone_id = @value where id = @id", mine.OutletId, mine.ZoneId, theirs.ZoneId),
            ("update public.sales_orders set customer_location_id = @value where id = @id", orderId, mine.OutletId, theirs.OutletId),
            ("update public.customers set group_id = @value where id = @id", mine.CustomerId, mine.GroupId, theirs.GroupId),
            ("update public.delivery_zones set facility_id = @value where id = @id", mine.ZoneId, mine.Farm.RequireFacility(), theirs.Farm.RequireFacility()),
        })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => IntegrationDatabase.ExecuteAsync(sql, ("value", theirValue), ("id", id)));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, refused.SqlState);
            await IntegrationDatabase.ExecuteAsync(sql, ("value", mineValue), ("id", id));
        }
    }

    [IntegrationFact]
    public async Task DeletingAnOutletOrCustomerKeepsItsOldEffects()
    {
        var mine = await FarmAsync("fk-delete");
        var orderId = (await mine.Farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = mine.CustomerId,
            lines = new[] { new { productId = await ProductAsync(mine.Farm), quantityOrdered = 1, unitPrice = 100m, taxRatePercent = 0m } },
        }, HttpStatusCode.Created)).Id();
        await IntegrationDatabase.ExecuteAsync(
            "update public.sales_orders set customer_location_id = @outlet where id = @id", ("outlet", mine.SpareOutletId), ("id", orderId));

        await IntegrationDatabase.ExecuteAsync("delete from public.customer_locations where id = @id", ("id", mine.SpareOutletId));

        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            $"select customer_location_id is null and organization_id = '{mine.Farm.OrganizationId}' from public.sales_orders where id = @id", orderId));

        var leaving = await mine.Farm.CreateCustomerAsync("Closing cafe");
        Assert.True(await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.customer_locations where customer_id = @id", leaving) > 0);
        await IntegrationDatabase.ExecuteAsync("delete from public.customers where id = @id", ("id", leaving));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.customer_locations where customer_id = @id", leaving));
    }

    private sealed record Tenant(TestFarm Farm, Guid CustomerId, Guid OutletId, Guid SpareOutletId, Guid ZoneId, Guid GroupId);

    private async Task<Tenant> FarmAsync(string label)
    {
        var farm = await factory.CreateFarmAsync(label);
        var customerId = await farm.CreateCustomerAsync();
        var outletId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.customer_locations where customer_id = @id order by is_primary desc limit 1", customerId);
        var zone = await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name = "Central",
            deliveryDays = new[] { 1, 4 },
            minimumOrderAmount = 0m,
            postalCodes = new[] { "560001" },
        }, HttpStatusCode.Created);
        var group = await farm.Client.PostExpectingAsync("/api/v1/customer-groups", new { name = $"Brand {Guid.NewGuid():N}"[..20] }, HttpStatusCode.Created);
        var spareOutletId = (await farm.Client.PostExpectingAsync($"/api/v1/customers/{customerId}/locations", new
        {
            name = "Spare",
            address = "Spare road",
            city = "Hyderabad",
            postalCode = "500084",
            contactName = "Asha Rao",
            phone = "+91 98480 11223",
        }, HttpStatusCode.Created)).Id();
        return new Tenant(farm, customerId, outletId, spareOutletId, zone.Id(), group.Id());
    }

    private static async Task<Guid> ProductAsync(TestFarm farm) =>
        await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 100m);

    private static async Task<Guid> CreditRequestAsync(Tenant tenant)
    {
        var userId = await IntegrationDatabase.CreateAuthUserAsync($"buyer-fk-{Guid.NewGuid().ToString("N")[..12]}@integration.test");
        var businessId = await IntegrationDatabase.ScalarAsync<Guid>(
            "insert into public.buyer_businesses (name, created_by) values ('FK test', @id) returning id", userId);
        var requestId = Guid.NewGuid();
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.buyer_credit_requests (id, organization_id, customer_id, customer_location_id, buyer_business_id, requested_days)
            values (@id, @org_id, @customer_id, @outlet_id, @business_id, 15)
            """,
            ("id", requestId),
            ("org_id", tenant.Farm.OrganizationId),
            ("customer_id", tenant.CustomerId),
            ("outlet_id", tenant.OutletId),
            ("business_id", businessId));
        return requestId;
    }
}
