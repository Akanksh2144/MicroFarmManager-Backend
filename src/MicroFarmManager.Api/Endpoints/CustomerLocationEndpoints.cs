using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// A customer's outlets on the farm side: where each one is, which delivery area serves it,
/// whether the farm approved it, and any terms of its own. Also the customer's billing mode,
/// customer groups (one brand across separate customers) and per-outlet statements.
/// </summary>
public static class CustomerLocationEndpoints
{
    private static readonly string[] Statuses = ["pending", "active", "declined", "archived"];
    private static readonly string[] PaymentTerms = ["prepaid", "cod", "due_on_receipt", "net", "custom"];
    private static readonly string[] BillingModes = ["central", "per_location"];

    public sealed record LocationRequest(
        string? Name,
        string? AddressLine1,
        string? AddressLine2,
        string? City,
        string? StateProvince,
        string? PostalCode,
        string? ContactName,
        string? Phone,
        string? Gstin,
        string? ReceivingHours,
        string? Instructions,
        Guid? DeliveryZoneId,
        string? PaymentTerms,
        int? PaymentTermsDays,
        decimal? CreditLimit,
        decimal? StandardDiscountPercent,
        bool? ClearTerms);

    public sealed record ApproveLocationRequest(Guid? ZoneId);

    public sealed record DeclineLocationRequest(string? Reason);

    public sealed record AccountRequest(string? BillingMode, Guid? GroupId, bool? ClearGroup);

    public sealed record GroupRequest(string? Name, decimal? StandardDiscountPercent, bool? ClearDiscount);

    public static IEndpointRouteBuilder MapCustomerLocationEndpoints(this IEndpointRouteBuilder app)
    {
        var customers = app.MapGroup("/api/v1/customers/{customerId:guid}").RequireAuthorization().RequireActiveMember();
        customers.MapGet("/locations", ListAsync).WithName("ListCustomerLocations").RequirePermission("customers:view", "customers:manage", "orders:view");
        customers.MapPost("/locations", CreateAsync).WithName("CreateCustomerLocation").RequirePermission("customers:manage");
        customers.MapPatch("/locations/{locationId:guid}", UpdateAsync).WithName("UpdateCustomerLocation").RequirePermission("customers:manage");
        customers.MapPost("/locations/{locationId:guid}/approve", ApproveAsync).WithName("ApproveCustomerLocation").RequirePermission("customers:manage");
        customers.MapPost("/locations/{locationId:guid}/decline", DeclineAsync).WithName("DeclineCustomerLocation").RequirePermission("customers:manage");
        customers.MapDelete("/locations/{locationId:guid}", ArchiveAsync).WithName("ArchiveCustomerLocation").RequirePermission("customers:manage");
        customers.MapPatch("/account", UpdateAccountAsync).WithName("UpdateCustomerAccount").RequirePermission("customers:manage");
        customers.MapGet("/statement", StatementAsync).WithName("GetCustomerStatement").RequirePermission("customers:view", "customers:manage");

        var groups = app.MapGroup("/api/v1/customer-groups").RequireAuthorization().RequireActiveMember();
        groups.MapGet("/", ListGroupsAsync).WithName("ListCustomerGroups").RequirePermission("customers:view", "customers:manage");
        groups.MapPost("/", CreateGroupAsync).WithName("CreateCustomerGroup").RequirePermission("customers:manage");
        groups.MapPatch("/{id:guid}", UpdateGroupAsync).WithName("UpdateCustomerGroup").RequirePermission("customers:manage");
        groups.MapDelete("/{id:guid}", DeleteGroupAsync).WithName("DeleteCustomerGroup").RequirePermission("customers:manage");
        return app;
    }

    private static async Task<IResult> ListAsync(
        Guid customerId,
        bool? includeArchived,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (!await CustomerExistsAsync(conn, null, tenant.FarmId.Value, customerId, cancellationToken))
        {
            return EndpointHelpers.NotFound("No customer with that id.");
        }

        return Results.Ok(await LoadAsync(conn, null, tenant.FarmId.Value, customerId, null, includeArchived == true, cancellationToken));
    }

    private static async Task<IResult> CreateAsync(
        Guid customerId,
        [FromBody] LocationRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (EndpointHelpers.TrimOrNull(request.Name) is null)
        {
            return EndpointHelpers.Invalid("name", "Name the outlet, e.g. Banjara Hills.");
        }

        if (Validate(request) is { } invalid)
        {
            return invalid;
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (!await CustomerExistsAsync(conn, tx, orgId, customerId, cancellationToken))
        {
            return EndpointHelpers.NotFound("No customer with that id.");
        }

        if (request.DeliveryZoneId is { } zone && !await ZoneExistsAsync(conn, tx, orgId, zone, cancellationToken))
        {
            return EndpointHelpers.Invalid("deliveryZoneId", "Pick one of your delivery areas.");
        }

        var zoneId = request.DeliveryZoneId ?? await BuyerAccess.MatchZoneAsync(conn, tx, orgId, request.PostalCode, cancellationToken);
        await using var insert = EndpointHelpers.Sql(conn, tx, """
            insert into public.customer_locations
                (organization_id, customer_id, name, address_line1, address_line2, city, state_province, postal_code, country,
                 contact_name, phone, gstin, receiving_hours, instructions, delivery_zone_id, status,
                 payment_terms, payment_terms_days, credit_limit, standard_discount_percent)
            select @org_id, c.id, @name, coalesce(@address_line1, ''), @address_line2, coalesce(@city, ''), @state_province,
                   coalesce(@postal_code, ''), c.delivery_country, @contact_name, @phone, @gstin, @receiving_hours, @instructions,
                   @zone_id, 'active', @payment_terms::public.payment_terms_type, @payment_terms_days, @credit_limit, @discount
            from public.customers c
            where c.id = @customer_id and c.organization_id = @org_id
            returning id
            """);
        BindLocation(insert.Parameters, request);
        insert.Parameters.AddWithValue("org_id", orgId);
        insert.Parameters.AddWithValue("customer_id", customerId);
        insert.Parameters.AddTyped("zone_id", NpgsqlDbType.Uuid, zoneId);
        Guid id;
        try
        {
            id = (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }
        catch (PostgresException exception)
        {
            return EndpointHelpers.DatabaseProblem(exception);
        }

        var created = (await LoadAsync(conn, tx, orgId, customerId, id, true, cancellationToken)).Single();
        await tx.CommitAsync(cancellationToken);
        return Results.Created($"/api/v1/customers/{customerId}/locations/{id}", created);
    }

    private static async Task<IResult> UpdateAsync(
        Guid customerId,
        Guid locationId,
        [FromBody] LocationRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (request.Name is not null && EndpointHelpers.TrimOrNull(request.Name) is null)
        {
            return EndpointHelpers.Invalid("name", "Name the outlet.");
        }

        if (request.AddressLine1 is not null && EndpointHelpers.TrimOrNull(request.AddressLine1) is null)
        {
            return EndpointHelpers.Invalid("addressLine1", "Enter the street address.");
        }

        if (request.City is not null && EndpointHelpers.TrimOrNull(request.City) is null)
        {
            return EndpointHelpers.Invalid("city", "Enter the city.");
        }

        if (request.PostalCode is not null && EndpointHelpers.TrimOrNull(request.PostalCode) is null)
        {
            return EndpointHelpers.Invalid("postalCode", "Enter the pincode.");
        }

        if (Validate(request) is { } invalid)
        {
            return invalid;
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        var current = await FindAsync(conn, tx, orgId, customerId, locationId, cancellationToken);
        if (current is null)
        {
            return EndpointHelpers.NotFound("No outlet with that id.");
        }

        if (request.DeliveryZoneId is { } zone && !await ZoneExistsAsync(conn, tx, orgId, zone, cancellationToken))
        {
            return EndpointHelpers.Invalid("deliveryZoneId", "Pick one of your delivery areas.");
        }

        var postalChanged = request.PostalCode is not null
            && BuyerAccess.NormalizePostalCode(request.PostalCode) != BuyerAccess.NormalizePostalCode(current.Value.PostalCode);
        Guid? zoneId = request.DeliveryZoneId;
        var setZone = zoneId is not null;
        if (!setZone && postalChanged)
        {
            zoneId = await BuyerAccess.MatchZoneAsync(conn, tx, orgId, request.PostalCode, cancellationToken);
            setZone = zoneId is not null || current.Value.Status == "active";
        }

        await using var update = EndpointHelpers.Sql(conn, tx, """
            update public.customer_locations
            set name = coalesce(@name, name),
                address_line1 = coalesce(@address_line1, address_line1),
                address_line2 = case when @address_line2_set then @address_line2 else address_line2 end,
                city = coalesce(@city, city),
                state_province = case when @state_province_set then @state_province else state_province end,
                postal_code = coalesce(@postal_code, postal_code),
                contact_name = case when @contact_name_set then @contact_name else contact_name end,
                phone = case when @phone_set then @phone else phone end,
                gstin = case when @gstin_set then @gstin else gstin end,
                receiving_hours = case when @receiving_hours_set then @receiving_hours else receiving_hours end,
                instructions = case when @instructions_set then @instructions else instructions end,
                delivery_zone_id = case when @set_zone then @zone_id else delivery_zone_id end,
                payment_terms = case when @clear_terms then null else coalesce(@payment_terms::public.payment_terms_type, payment_terms) end,
                payment_terms_days = case when @clear_terms then null else coalesce(@payment_terms_days, payment_terms_days) end,
                credit_limit = case when @clear_terms then null else coalesce(@credit_limit, credit_limit) end,
                standard_discount_percent = case when @clear_terms then null else coalesce(@discount, standard_discount_percent) end
            where id = @id and organization_id = @org_id
            """);
        BindLocation(update.Parameters, request);
        update.Parameters.AddWithValue("address_line2_set", request.AddressLine2 is not null);
        update.Parameters.AddWithValue("state_province_set", request.StateProvince is not null);
        update.Parameters.AddWithValue("contact_name_set", request.ContactName is not null);
        update.Parameters.AddWithValue("phone_set", request.Phone is not null);
        update.Parameters.AddWithValue("gstin_set", request.Gstin is not null);
        update.Parameters.AddWithValue("receiving_hours_set", request.ReceivingHours is not null);
        update.Parameters.AddWithValue("instructions_set", request.Instructions is not null);
        update.Parameters.AddWithValue("id", locationId);
        update.Parameters.AddWithValue("org_id", orgId);
        update.Parameters.AddWithValue("set_zone", setZone);
        update.Parameters.AddTyped("zone_id", NpgsqlDbType.Uuid, zoneId);
        update.Parameters.AddWithValue("clear_terms", request.ClearTerms == true);
        try
        {
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception)
        {
            return EndpointHelpers.DatabaseProblem(exception);
        }

        var updated = (await LoadAsync(conn, tx, orgId, customerId, locationId, true, cancellationToken)).Single();
        await tx.CommitAsync(cancellationToken);
        return Results.Ok(updated);
    }

    private static async Task<IResult> ApproveAsync(
        Guid customerId,
        Guid locationId,
        [FromBody] ApproveLocationRequest? request,
        HttpContext http,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        var current = await FindAsync(conn, tx, orgId, customerId, locationId, cancellationToken);
        if (current is null)
        {
            return EndpointHelpers.NotFound("No outlet with that id.");
        }

        if (current.Value.Status == "archived")
        {
            return Results.Problem("This outlet was closed.", statusCode: StatusCodes.Status409Conflict, title: "Outlet closed");
        }

        if (request?.ZoneId is { } zone && !await ZoneExistsAsync(conn, tx, orgId, zone, cancellationToken))
        {
            return EndpointHelpers.Invalid("zoneId", "Pick one of your delivery areas.");
        }

        var zoneId = request?.ZoneId
            ?? current.Value.ZoneId
            ?? await BuyerAccess.MatchZoneAsync(conn, tx, orgId, current.Value.PostalCode, cancellationToken);
        await using (var update = EndpointHelpers.Sql(conn, tx, """
            update public.customer_locations set status = 'active', decline_reason = null, delivery_zone_id = @zone_id
            where id = @id and organization_id = @org_id
            """))
        {
            update.Parameters.AddWithValue("id", locationId);
            update.Parameters.AddWithValue("org_id", orgId);
            update.Parameters.AddTyped("zone_id", NpgsqlDbType.Uuid, zoneId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await DecideRequestRowsAsync(conn, tx, orgId, locationId, current.Value.BuyerLocationId, "approved", null,
            OrganizationAuthorization.CallerId(http.User), cancellationToken);
        var approved = (await LoadAsync(conn, tx, orgId, customerId, locationId, true, cancellationToken)).Single();
        await tx.CommitAsync(cancellationToken);
        return Results.Ok(approved);
    }

    private static async Task<IResult> DeclineAsync(
        Guid customerId,
        Guid locationId,
        [FromBody] DeclineLocationRequest? request,
        HttpContext http,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var reason = EndpointHelpers.TrimOrNull(request?.Reason);
        if (reason is { Length: > 300 })
        {
            return EndpointHelpers.Invalid("reason", "Keep the reason under 300 characters.");
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        var current = await FindAsync(conn, tx, orgId, customerId, locationId, cancellationToken);
        if (current is null)
        {
            return EndpointHelpers.NotFound("No outlet with that id.");
        }

        if (current.Value.IsPrimary)
        {
            return Results.Problem("The main outlet holds the customer's own address. Edit or archive the customer instead.",
                statusCode: StatusCodes.Status409Conflict, title: "Main outlet");
        }

        await using (var update = EndpointHelpers.Sql(conn, tx, "update public.customer_locations set status = 'declined', decline_reason = @reason where id = @id and organization_id = @org_id"))
        {
            update.Parameters.AddWithValue("id", locationId);
            update.Parameters.AddWithValue("org_id", orgId);
            update.Parameters.AddText("reason", reason);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await DecideRequestRowsAsync(conn, tx, orgId, locationId, current.Value.BuyerLocationId, "declined", reason,
            OrganizationAuthorization.CallerId(http.User), cancellationToken);
        var declined = (await LoadAsync(conn, tx, orgId, customerId, locationId, true, cancellationToken)).Single();
        await tx.CommitAsync(cancellationToken);
        return Results.Ok(declined);
    }

    private static async Task<IResult> ArchiveAsync(
        Guid customerId,
        Guid locationId,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        var current = await FindAsync(conn, tx, orgId, customerId, locationId, cancellationToken);
        if (current is null)
        {
            return EndpointHelpers.NotFound("No outlet with that id.");
        }

        if (current.Value.IsPrimary)
        {
            return Results.Problem("The main outlet holds the customer's own address. Edit or archive the customer instead.",
                statusCode: StatusCodes.Status409Conflict, title: "Main outlet");
        }

        await using (var update = EndpointHelpers.Sql(conn, tx, "update public.customer_locations set status = 'archived' where id = @id and organization_id = @org_id"))
        {
            update.Parameters.AddWithValue("id", locationId);
            update.Parameters.AddWithValue("org_id", orgId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var withdraw = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_connection_request_locations
            set decision = 'withdrawn', decided_at = now()
            where organization_id = @org_id and decision in ('pending', 'approved')
              and (customer_location_id = @id or (@buyer_location_id::uuid is not null and buyer_location_id = @buyer_location_id))
            """))
        {
            withdraw.Parameters.AddWithValue("org_id", orgId);
            withdraw.Parameters.AddWithValue("id", locationId);
            withdraw.Parameters.AddTyped("buyer_location_id", NpgsqlDbType.Uuid, current.Value.BuyerLocationId);
            await withdraw.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Carries a farm-side decision on an outlet back to the buyer's open request for it.</summary>
    private static async Task DecideRequestRowsAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid locationId, Guid? buyerLocationId, string decision, string? reason,
        Guid? callerId, CancellationToken cancellationToken)
    {
        var requestIds = new List<Guid>();
        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_connection_request_locations
            set decision = @decision, decline_reason = @reason, customer_location_id = @location_id,
                decided_by = @caller, decided_at = now()
            where organization_id = @org_id and decision = 'pending'
              and (customer_location_id = @location_id or (@buyer_location_id::uuid is not null and buyer_location_id = @buyer_location_id))
            returning request_id
            """))
        {
            cmd.Parameters.AddWithValue("decision", decision);
            cmd.Parameters.AddText("reason", reason);
            cmd.Parameters.AddWithValue("location_id", locationId);
            cmd.Parameters.AddTyped("caller", NpgsqlDbType.Uuid, callerId);
            cmd.Parameters.AddWithValue("org_id", orgId);
            cmd.Parameters.AddTyped("buyer_location_id", NpgsqlDbType.Uuid, buyerLocationId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                requestIds.Add(reader.GetGuid(0));
            }
        }

        foreach (var requestId in requestIds.Distinct())
        {
            await using var open = EndpointHelpers.Sql(conn, tx, """
                select exists (select 1 from public.buyer_connection_request_locations where request_id = @id and decision = 'pending')
                """);
            open.Parameters.AddWithValue("id", requestId);
            if (await open.ExecuteScalarAsync(cancellationToken) is false)
            {
                await BuyerRequestEndpoints.DismissAlertAsync(conn, tx, orgId, requestId, cancellationToken);
            }
        }
    }

    private static async Task<IResult> UpdateAccountAsync(
        Guid customerId,
        [FromBody] AccountRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (request.BillingMode is not null && !BillingModes.Contains(request.BillingMode))
        {
            return EndpointHelpers.Invalid("billingMode", "Billing is central or per_location.");
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (request.GroupId is { } groupId)
        {
            await using var check = conn.CreateCommand();
            check.CommandText = "select 1 from public.customer_groups where id = @id and organization_id = @org_id";
            check.Parameters.AddWithValue("id", groupId);
            check.Parameters.AddWithValue("org_id", orgId);
            if (await check.ExecuteScalarAsync(cancellationToken) is null)
            {
                return EndpointHelpers.Invalid("groupId", "Pick one of your customer groups.");
            }
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            update public.customers
            set billing_mode = coalesce(@billing_mode, billing_mode),
                group_id = case when @clear_group then null else coalesce(@group_id, group_id) end
            where id = @id and organization_id = @org_id
            returning billing_mode, group_id
            """;
        cmd.Parameters.AddText("billing_mode", request.BillingMode);
        cmd.Parameters.AddTyped("group_id", NpgsqlDbType.Uuid, request.GroupId);
        cmd.Parameters.AddWithValue("clear_group", request.ClearGroup == true);
        cmd.Parameters.AddWithValue("id", customerId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return EndpointHelpers.NotFound("No customer with that id.");
        }

        return Results.Ok(new CustomerAccountResponse(customerId, reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetGuid(1)));
    }

    private static async Task<IResult> StatementAsync(
        Guid customerId,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var head = conn.CreateCommand();
        head.CommandText = "select name, currency, billing_mode, credit_limit from public.customers where id = @id and organization_id = @org_id";
        head.Parameters.AddWithValue("id", customerId);
        head.Parameters.AddWithValue("org_id", orgId);
        string name, currency, billingMode;
        decimal creditLimit;
        await using (var reader = await head.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return EndpointHelpers.NotFound("No customer with that id.");
            }

            (name, currency, billingMode, creditLimit) = (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetDecimal(3));
        }

        var outlets = await OutletBalancesAsync(conn, null, orgId, customerId, cancellationToken);
        var total = new StatementTotals(
            outlets.Sum(o => o.Uninvoiced),
            outlets.Sum(o => o.InvoicedDue),
            outlets.Sum(o => o.Overdue),
            outlets.Sum(o => o.Outstanding));
        return Results.Ok(new CustomerStatementResponse(customerId, name, currency, billingMode, creditLimit, total, outlets));
    }

    /// <summary>What each outlet owes: delivered or open orders not yet invoiced, plus unpaid invoices.</summary>
    public static async Task<List<OutletStatement>> OutletBalancesAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid orgId, Guid customerId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            with farm_today as (
                select (now() at time zone coalesce(nullif(timezone, ''), 'UTC'))::date as today
                from public.organizations where id = @org_id
            ),
            outlet as (
                select l.id, l.name, l.status, l.is_primary, l.credit_limit
                from public.customer_locations l
                where l.customer_id = @customer_id and l.organization_id = @org_id
            ),
            primary_outlet as (select id from outlet where is_primary),
            orders as (
                select coalesce(o.customer_location_id, (select id from primary_outlet)) as location_id, sum(o.total_amount) as amount
                from public.sales_orders o
                where o.customer_id = @customer_id and o.organization_id = @org_id
                  and o.status not in ('draft', 'cancelled') and o.payment_status in ('pending', 'partially_paid')
                  and not exists (select 1 from public.invoices i where i.sales_order_id = o.id and i.status not in ('void', 'draft'))
                group by 1
            ),
            invoiced as (
                select coalesce(i.customer_location_id, so.customer_location_id, (select id from primary_outlet)) as location_id,
                       sum(i.balance_due) as due,
                       sum(i.balance_due) filter (where i.due_date < (select today from farm_today)) as overdue
                from public.invoices i
                left join public.sales_orders so on so.id = i.sales_order_id
                where i.customer_id = @customer_id and i.organization_id = @org_id
                  and i.status in ('issued', 'partially_paid', 'overdue')
                group by 1
            )
            select outlet.id, outlet.name, outlet.status, outlet.credit_limit,
                   coalesce(orders.amount, 0), coalesce(invoiced.due, 0), coalesce(invoiced.overdue, 0)
            from outlet
            left join orders on orders.location_id = outlet.id
            left join invoiced on invoiced.location_id = outlet.id
            where outlet.status <> 'archived' or orders.amount is not null or invoiced.due is not null
            order by outlet.is_primary desc, outlet.name
            """, conn, tx);
        cmd.Parameters.AddWithValue("customer_id", customerId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        var rows = new List<OutletStatement>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var uninvoiced = reader.GetDecimal(4);
            var due = reader.GetDecimal(5);
            rows.Add(new OutletStatement(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetDecimal(3),
                uninvoiced,
                due,
                reader.GetDecimal(6),
                uninvoiced + due));
        }

        return rows;
    }

    private static async Task<IResult> ListGroupsAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        return Results.Ok(await LoadGroupsAsync(conn, tenant.FarmId.Value, null, cancellationToken));
    }

    private static async Task<IResult> CreateGroupAsync(
        [FromBody] GroupRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (EndpointHelpers.TrimOrNull(request.Name) is not { Length: <= 100 } name)
        {
            return EndpointHelpers.Invalid("name", "Name the group in under 100 characters, e.g. Third Wave Coffee.");
        }

        if (request.StandardDiscountPercent is < 0 or > 100)
        {
            return EndpointHelpers.Invalid("standardDiscountPercent", "Discount is 0 to 100%.");
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            insert into public.customer_groups (organization_id, name, standard_discount_percent)
            values (@org_id, @name, @discount)
            returning id
            """;
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddTyped("discount", NpgsqlDbType.Numeric, request.StandardDiscountPercent);
        Guid id;
        try
        {
            id = (Guid)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return EndpointHelpers.Invalid("name", "You already have a group with that name.");
        }

        var group = (await LoadGroupsAsync(conn, orgId, id, cancellationToken)).Single();
        return Results.Created($"/api/v1/customer-groups/{id}", group);
    }

    private static async Task<IResult> UpdateGroupAsync(
        Guid id,
        [FromBody] GroupRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var name = EndpointHelpers.TrimOrNull(request.Name);
        if (request.Name is not null && name is not { Length: <= 100 })
        {
            return EndpointHelpers.Invalid("name", "Name the group in under 100 characters.");
        }

        if (request.StandardDiscountPercent is < 0 or > 100)
        {
            return EndpointHelpers.Invalid("standardDiscountPercent", "Discount is 0 to 100%.");
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            update public.customer_groups
            set name = coalesce(@name, name),
                standard_discount_percent = case when @clear then null else coalesce(@discount, standard_discount_percent) end
            where id = @id and organization_id = @org_id
            """;
        cmd.Parameters.AddText("name", name);
        cmd.Parameters.AddTyped("discount", NpgsqlDbType.Numeric, request.StandardDiscountPercent);
        cmd.Parameters.AddWithValue("clear", request.ClearDiscount == true);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org_id", orgId);
        try
        {
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return EndpointHelpers.NotFound("No customer group with that id.");
            }
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return EndpointHelpers.Invalid("name", "You already have a group with that name.");
        }

        return Results.Ok((await LoadGroupsAsync(conn, orgId, id, cancellationToken)).Single());
    }

    private static async Task<IResult> DeleteGroupAsync(
        Guid id,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "delete from public.customer_groups where id = @id and organization_id = @org_id";
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 0
            ? EndpointHelpers.NotFound("No customer group with that id.")
            : Results.NoContent();
    }

    private static async Task<List<CustomerGroupResponse>> LoadGroupsAsync(NpgsqlConnection conn, Guid orgId, Guid? id, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select g.id, g.name, g.standard_discount_percent,
                   coalesce((select array_agg(c.id order by c.name) from public.customers c where c.group_id = g.id and c.is_active), '{}'),
                   (select count(*) from public.customer_locations l join public.customers c on c.id = l.customer_id
                    where c.group_id = g.id and c.is_active and l.status = 'active'),
                   coalesce((select sum(o.total_amount) from public.sales_orders o join public.customers c on c.id = o.customer_id
                             where c.group_id = g.id and o.status not in ('draft', 'cancelled')
                               and o.order_date >= date_trunc('month', (select (now() at time zone coalesce(nullif(timezone, ''), 'UTC'))::date from public.organizations where id = @org_id))), 0)
            from public.customer_groups g
            where g.organization_id = @org_id and (@id::uuid is null or g.id = @id)
            order by g.name
            """;
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id);
        var groups = new List<CustomerGroupResponse>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            groups.Add(new CustomerGroupResponse(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetDecimal(2),
                reader.GetFieldValue<Guid[]>(3),
                reader.GetInt64(4),
                reader.GetDecimal(5)));
        }

        return groups;
    }

    private static IResult? Validate(LocationRequest request)
    {
        if (request.Name is { Length: > 150 })
        {
            return EndpointHelpers.Invalid("name", "Keep the outlet name under 150 characters.");
        }

        if (request.PostalCode is { Length: > 20 })
        {
            return EndpointHelpers.Invalid("postalCode", "That is not a pincode.");
        }

        if (request.Gstin is { } gstin && gstin.Trim().Length > 15)
        {
            return EndpointHelpers.Invalid("gstin", "A GSTIN is 15 characters.");
        }

        if (request.PaymentTerms is not null && !PaymentTerms.Contains(request.PaymentTerms))
        {
            return EndpointHelpers.Invalid("paymentTerms", "Payment terms are prepaid, cod, due_on_receipt, net or custom.");
        }

        if (request.PaymentTerms == "net" && request.PaymentTermsDays is not > 0)
        {
            return EndpointHelpers.Invalid("paymentTermsDays", "Net terms need a number of days.");
        }

        if (request.PaymentTermsDays is < 0 or > 365)
        {
            return EndpointHelpers.Invalid("paymentTermsDays", "Payment days are 0 to 365.");
        }

        if (request.CreditLimit is < 0)
        {
            return EndpointHelpers.Invalid("creditLimit", "Credit limit cannot be negative.");
        }

        if (request.StandardDiscountPercent is < 0 or > 100)
        {
            return EndpointHelpers.Invalid("standardDiscountPercent", "Discount is 0 to 100%.");
        }

        return null;
    }

    private static void BindLocation(NpgsqlParameterCollection parameters, LocationRequest request)
    {
        parameters.AddText("name", EndpointHelpers.TrimOrNull(request.Name));
        parameters.AddText("address_line1", request.AddressLine1?.Trim());
        parameters.AddText("address_line2", EndpointHelpers.TrimOrNull(request.AddressLine2));
        parameters.AddText("city", request.City?.Trim());
        parameters.AddText("state_province", EndpointHelpers.TrimOrNull(request.StateProvince));
        parameters.AddText("postal_code", request.PostalCode?.Trim());
        parameters.AddText("contact_name", EndpointHelpers.TrimOrNull(request.ContactName));
        parameters.AddText("phone", EndpointHelpers.TrimOrNull(request.Phone));
        parameters.AddText("gstin", EndpointHelpers.TrimOrNull(request.Gstin)?.ToUpperInvariant());
        parameters.AddText("receiving_hours", EndpointHelpers.TrimOrNull(request.ReceivingHours));
        parameters.AddText("instructions", EndpointHelpers.TrimOrNull(request.Instructions));
        parameters.AddText("payment_terms", request.PaymentTerms);
        parameters.AddTyped("payment_terms_days", NpgsqlDbType.Integer, request.PaymentTermsDays);
        parameters.AddTyped("credit_limit", NpgsqlDbType.Numeric, request.CreditLimit);
        parameters.AddTyped("discount", NpgsqlDbType.Numeric, request.StandardDiscountPercent);
    }

    private static async Task<bool> CustomerExistsAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid orgId, Guid customerId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("select 1 from public.customers where id = @id and organization_id = @org_id", conn, tx);
        cmd.Parameters.AddWithValue("id", customerId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<bool> ZoneExistsAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid orgId, Guid zoneId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("select 1 from public.delivery_zones where id = @id and organization_id = @org_id", conn, tx);
        cmd.Parameters.AddWithValue("id", zoneId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<(string Status, string PostalCode, Guid? ZoneId, Guid? BuyerLocationId, bool IsPrimary)?> FindAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid customerId, Guid locationId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select status, postal_code, delivery_zone_id, buyer_location_id, is_primary
            from public.customer_locations
            where id = @id and customer_id = @customer_id and organization_id = @org_id
            for update
            """);
        cmd.Parameters.AddWithValue("id", locationId);
        cmd.Parameters.AddWithValue("customer_id", customerId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return (reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.GetBoolean(4));
    }

    public static async Task<List<CustomerLocationResponse>> LoadAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid orgId, Guid customerId, Guid? locationId, bool includeArchived, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select l.id, l.name, l.address_line1, l.address_line2, l.city, l.state_province, l.postal_code, l.country,
                   l.contact_name, l.phone, l.gstin, l.receiving_hours, l.instructions,
                   l.delivery_zone_id, z.name, l.status, l.decline_reason, l.buyer_location_id, l.is_primary,
                   l.payment_terms::text, l.payment_terms_days, l.credit_limit, l.standard_discount_percent,
                   l.delivery_zone_id is not null and not exists (
                       select 1 from public.delivery_zone_postal_codes p
                       where p.zone_id = l.delivery_zone_id and p.postal_code = upper(regexp_replace(l.postal_code, '\s', '', 'g'))),
                   l.created_at
            from public.customer_locations l
            left join public.delivery_zones z on z.id = l.delivery_zone_id
            where l.customer_id = @customer_id and l.organization_id = @org_id
              and (@location_id::uuid is null or l.id = @location_id)
              and (@include_archived or l.status <> 'archived')
            order by l.is_primary desc, l.status = 'pending' desc, l.name
            """, conn, tx);
        cmd.Parameters.AddWithValue("customer_id", customerId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddTyped("location_id", NpgsqlDbType.Uuid, locationId);
        cmd.Parameters.AddWithValue("include_archived", includeArchived);
        var rows = new List<CustomerLocationResponse>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            rows.Add(new CustomerLocationResponse(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                Text(3),
                reader.GetString(4),
                Text(5),
                reader.GetString(6),
                reader.GetString(7),
                Text(8),
                Text(9),
                Text(10),
                Text(11),
                Text(12),
                reader.IsDBNull(13) ? null : reader.GetGuid(13),
                Text(14),
                reader.GetString(15),
                Text(16),
                reader.IsDBNull(17) ? null : reader.GetGuid(17),
                reader.GetBoolean(18),
                Text(19),
                reader.IsDBNull(20) ? null : reader.GetInt32(20),
                reader.IsDBNull(21) ? null : reader.GetDecimal(21),
                reader.IsDBNull(22) ? null : reader.GetDecimal(22),
                reader.GetBoolean(23),
                reader.GetFieldValue<DateTimeOffset>(24)));
        }

        return rows;
    }
}

/// <param name="OutsideArea">Served from an area that no longer lists this outlet's pincode. Orders still go through.</param>
/// <param name="PaymentTerms">Null uses the customer's terms; likewise the other terms columns.</param>
public sealed record CustomerLocationResponse(
    Guid Id,
    string Name,
    string AddressLine1,
    string? AddressLine2,
    string City,
    string? StateProvince,
    string PostalCode,
    string Country,
    string? ContactName,
    string? Phone,
    string? Gstin,
    string? ReceivingHours,
    string? Instructions,
    Guid? DeliveryZoneId,
    string? DeliveryZoneName,
    string Status,
    string? DeclineReason,
    Guid? BuyerLocationId,
    bool IsPrimary,
    string? PaymentTerms,
    int? PaymentTermsDays,
    decimal? CreditLimit,
    decimal? StandardDiscountPercent,
    bool OutsideArea,
    DateTimeOffset CreatedAt);

public sealed record CustomerAccountResponse(Guid CustomerId, string BillingMode, Guid? GroupId);

public sealed record CustomerGroupResponse(
    Guid Id,
    string Name,
    decimal? StandardDiscountPercent,
    Guid[] CustomerIds,
    long ActiveOutlets,
    decimal OrdersThisMonth);

public sealed record StatementTotals(decimal Uninvoiced, decimal InvoicedDue, decimal Overdue, decimal Outstanding);

/// <param name="CreditLimit">The outlet's own limit; null uses the customer's.</param>
public sealed record OutletStatement(
    Guid LocationId,
    string Name,
    string Status,
    decimal? CreditLimit,
    decimal Uninvoiced,
    decimal InvoicedDue,
    decimal Overdue,
    decimal Outstanding);

public sealed record CustomerStatementResponse(
    Guid CustomerId,
    string CustomerName,
    string Currency,
    string BillingMode,
    decimal CreditLimit,
    StatementTotals Total,
    IReadOnlyList<OutletStatement> Outlets);
