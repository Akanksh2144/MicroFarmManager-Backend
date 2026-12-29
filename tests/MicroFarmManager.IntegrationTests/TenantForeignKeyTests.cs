using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Npgsql;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// The API login bypasses RLS, so the database itself refuses a reference from one farm's row
/// to another farm's outlet, customer, group, delivery area, facility, order or membership.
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

        foreach (var (sql, id, mineValue, theirValue) in new (string, Guid, Guid, Guid)[]
        {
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

    [IntegrationFact]
    public async Task MoreRowsCannotPointAtAnotherFarmsRows()
    {
        var mine = await FarmAsync("fk-more-mine");
        var theirs = await FarmAsync("fk-more-theirs");
        var orderId = await OrderAsync(mine);
        var theirOrderId = await OrderAsync(theirs);
        var invoiceId = await InvoiceAsync(mine);
        var proofId = await ProofAsync(mine, orderId);
        var mineMembership = await MembershipAsync(mine);
        var theirMembership = await MembershipAsync(theirs);
        var permissionId = await FreePermissionAsync(mineMembership, theirMembership);
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.membership_permissions (organization_id, membership_id, permission_id, effect) values (@org_id, @membership_id, @permission_id, 'grant')",
            ("org_id", mine.Farm.OrganizationId),
            ("membership_id", mineMembership),
            ("permission_id", permissionId));

        foreach (var (sql, id, mineValue, theirValue) in new (string, Guid, Guid, Guid)[]
        {
            ("update public.invoices set customer_location_id = @value where id = @id", invoiceId, mine.OutletId, theirs.OutletId),
            ("update public.delivery_proofs set sales_order_id = @value, storage_path = organization_id::text || '/' || @value::text || '/proof.jpg' where id = @id", proofId, orderId, theirOrderId),
            ($"update public.membership_permissions set membership_id = @value where permission_id = @id and organization_id = '{mine.Farm.OrganizationId}'", permissionId, mineMembership, theirMembership),
        })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => IntegrationDatabase.ExecuteAsync(sql, ("value", theirValue), ("id", id)));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, refused.SqlState);
            await IntegrationDatabase.ExecuteAsync(sql, ("value", mineValue), ("id", id));
        }

        var ledger = $"""
            insert into public.customer_account_ledger
                (organization_id, customer_id, customer_location_id, entry_type, invoice_id, currency, description, debit_amount)
            values ('{mine.Farm.OrganizationId}', '{mine.CustomerId}', @outlet, 'invoice_charge', '{invoiceId}', 'INR', 'FK probe', 10)
            """;
        var ledgerRefused = await InRolledBackTransactionAsync(ledger, ("outlet", theirs.OutletId));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, ledgerRefused?.SqlState);
        Assert.Null(await InRolledBackTransactionAsync(ledger, ("outlet", mine.OutletId)));
    }

    [IntegrationFact]
    public async Task DeletingTheParentKeepsTheOldEffects()
    {
        var mine = await FarmAsync("fk-more-delete");
        var invoiceId = await InvoiceAsync(mine);
        await IntegrationDatabase.ExecuteAsync(
            "update public.invoices set customer_location_id = @outlet where id = @id", ("outlet", mine.SpareOutletId), ("id", invoiceId));

        await IntegrationDatabase.ExecuteAsync("delete from public.customer_locations where id = @id", ("id", mine.SpareOutletId));

        var org = mine.Farm.OrganizationId;
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            $"select customer_location_id is null and organization_id = '{org}' from public.invoices where id = @id", invoiceId));
        var orderId = await OrderAsync(mine);
        await ProofAsync(mine, orderId);
        await IntegrationDatabase.ExecuteAsync("delete from public.sales_orders where id = @id", ("id", orderId));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.delivery_proofs where sales_order_id = @id", orderId));

        var membershipId = Guid.NewGuid();
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.organization_memberships (id, organization_id, invited_email) values (@id, @org_id, @email)",
            ("id", membershipId), ("org_id", org), ("email", $"fk-{Guid.NewGuid():N}@integration.test"));
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.membership_permissions (organization_id, membership_id, permission_id, effect) select @org_id, @id, id, 'deny' from public.permissions limit 1",
            ("org_id", org), ("id", membershipId));
        await IntegrationDatabase.ExecuteAsync("delete from public.organization_memberships where id = @id", ("id", membershipId));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.membership_permissions where membership_id = @id", membershipId));

        var ledgerOutletId = (await mine.Farm.Client.PostExpectingAsync($"/api/v1/customers/{mine.CustomerId}/locations", new
        {
            name = "Ledger outlet",
            address = "Ledger road",
            city = "Hyderabad",
            postalCode = "500084",
            contactName = "Asha Rao",
            phone = "+91 98480 11223",
        }, HttpStatusCode.Created)).Id();
        var immutable = await InRolledBackTransactionAsync($"""
            insert into public.customer_account_ledger
                (organization_id, customer_id, customer_location_id, entry_type, invoice_id, currency, description, debit_amount)
            values ('{org}', '{mine.CustomerId}', @outlet, 'invoice_charge', '{invoiceId}', 'INR', 'FK probe', 10);
            delete from public.customer_locations where id = @outlet;
            """, ("outlet", ledgerOutletId));
        Assert.Equal("P0001", immutable?.SqlState);
    }

    private static async Task<PostgresException?> InRolledBackTransactionAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(IntegrationDatabase.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        try
        {
            await command.ExecuteNonQueryAsync();
            return null;
        }
        catch (PostgresException exception)
        {
            return exception;
        }
    }

    private static async Task<Guid> OrderAsync(Tenant tenant) =>
        (await tenant.Farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = tenant.CustomerId,
            lines = new[] { new { productId = await ProductAsync(tenant.Farm), quantityOrdered = 1, unitPrice = 100m, taxRatePercent = 0m } },
        }, HttpStatusCode.Created)).Id();

    private static async Task<Guid> InvoiceAsync(Tenant tenant)
    {
        var invoiceId = Guid.NewGuid();
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.invoices
                (id, organization_id, facility_id, customer_id, invoice_number, due_date, currency,
                 billing_name, billing_address_line1, billing_city, billing_postal_code, billing_country)
            values (@id, @org_id, @facility_id, @customer_id, @number, current_date + 30, 'INR',
                    'FK cafe', '12 MG Road', 'Bengaluru', '560001', 'IN')
            """,
            ("id", invoiceId),
            ("org_id", tenant.Farm.OrganizationId),
            ("facility_id", tenant.Farm.RequireFacility()),
            ("customer_id", tenant.CustomerId),
            ("number", $"fk-{Guid.NewGuid():N}"[..20]));
        return invoiceId;
    }

    private static async Task<Guid> ProofAsync(Tenant tenant, Guid orderId)
    {
        var proofId = Guid.NewGuid();
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.delivery_proofs (id, organization_id, sales_order_id, proof_type, storage_path)
            values (@id, @org_id, @order_id, 'photo', @org_id::text || '/' || @order_id::text || '/proof.jpg')
            """,
            ("id", proofId),
            ("org_id", tenant.Farm.OrganizationId),
            ("order_id", orderId));
        return proofId;
    }

    private static Task<Guid> MembershipAsync(Tenant tenant) =>
        IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.organization_memberships where organization_id = @id order by created_at limit 1", tenant.Farm.OrganizationId);

    private static Task<Guid> FreePermissionAsync(Guid mineMembership, Guid theirMembership) =>
        IntegrationDatabase.ScalarAsync<Guid>($"""
            select p.id from public.permissions p
            where not exists (
                select 1 from public.membership_permissions mp
                where mp.permission_id = p.id and mp.membership_id in (@id, '{theirMembership}'))
            order by p.code limit 1
            """, mineMembership);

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
}
