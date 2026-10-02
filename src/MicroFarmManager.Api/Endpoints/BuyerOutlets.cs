using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>A buyer's outlet as the buyer keeps it.</summary>
public sealed record BuyerLocationRow(
    Guid Id,
    string Name,
    string Address,
    string? City,
    string? StateProvince,
    string PostalCode,
    string? Gstin,
    string? ContactName,
    string? Phone,
    string? ReceivingHours,
    string? Instructions,
    decimal? ApprovalThreshold,
    string? DeliveryPin);

/// <summary>
/// Keeping a buyer's outlets and the farms' copies of them in step: farms see an outlet as a
/// customer location linked by buyer_location_id.
/// </summary>
public static class BuyerOutlets
{
    public const string LocationColumns = """
        id, name, address, city, state_province, postal_code, gstin, contact_name, phone,
        receiving_hours, instructions, approval_threshold, delivery_pin
        """;

    public static BuyerLocationRow Read(NpgsqlDataReader reader, int offset = 0)
    {
        string? Text(int i) => reader.IsDBNull(offset + i) ? null : reader.GetString(offset + i);
        return new BuyerLocationRow(
            reader.GetGuid(offset),
            reader.GetString(offset + 1),
            reader.GetString(offset + 2),
            Text(3),
            Text(4),
            reader.GetString(offset + 5),
            Text(6),
            Text(7),
            Text(8),
            Text(9),
            Text(10),
            reader.IsDBNull(offset + 11) ? null : reader.GetDecimal(offset + 11),
            Text(12));
    }

    public static async Task<List<BuyerLocationRow>> ActiveAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid businessId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select {LocationColumns} from public.buyer_locations
            where business_id = @business_id and archived_at is null
            order by created_at, name
            """, conn, tx);
        cmd.Parameters.AddWithValue("business_id", businessId);
        var rows = new List<BuyerLocationRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    /// <summary>
    /// Adds the outlet to a customer as an active (or pending) location. The first outlet of a
    /// customer created from a request takes over the primary location the customer row made.
    /// </summary>
    public static async Task<Guid> AttachAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orgId,
        Guid customerId,
        BuyerLocationRow location,
        Guid? zoneId,
        string status,
        bool takePrimary,
        CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            with buyer_location as (
                select id from public.buyer_locations where id = @buyer_location_id
            ),
            existing as (
                select id from public.customer_locations
                where organization_id = @org_id and customer_id = @customer_id
                  and ((@take_primary and is_primary and buyer_location_id is null) or buyer_location_id = @buyer_location_id)
                  and status <> 'archived'
                order by (buyer_location_id = @buyer_location_id) desc nulls last
                limit 1
            ),
            updated as (
                update public.customer_locations l
                set name = @name, address_line1 = @address, city = coalesce(@city, ''), state_province = @state,
                    postal_code = @postal_code, gstin = @gstin, contact_name = @contact_name, phone = @phone,
                    receiving_hours = @receiving_hours, instructions = @instructions, buyer_location_id = (select id from buyer_location),
                    delivery_zone_id = @zone_id, status = @status, decline_reason = null
                from existing
                where l.id = existing.id
                returning l.id
            ),
            inserted as (
                insert into public.customer_locations
                    (organization_id, customer_id, name, address_line1, city, state_province, postal_code, country, gstin,
                     contact_name, phone, receiving_hours, instructions, buyer_location_id, delivery_zone_id, status)
                select @org_id, @customer_id, @name, @address, coalesce(@city, ''), @state, @postal_code, c.delivery_country, @gstin,
                       @contact_name, @phone, @receiving_hours, @instructions, (select id from buyer_location), @zone_id, @status
                from public.customers c
                where c.id = @customer_id and not exists (select 1 from updated)
                returning id
            )
            select id from updated union all select id from inserted
            """);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("customer_id", customerId);
        cmd.Parameters.AddWithValue("take_primary", takePrimary);
        cmd.Parameters.AddWithValue("buyer_location_id", location.Id);
        cmd.Parameters.AddWithValue("name", Clip(location.Name, 150));
        cmd.Parameters.AddWithValue("address", location.Address);
        cmd.Parameters.AddText("city", location.City);
        cmd.Parameters.AddText("state", location.StateProvince);
        cmd.Parameters.AddWithValue("postal_code", location.PostalCode);
        cmd.Parameters.AddText("gstin", location.Gstin);
        cmd.Parameters.AddText("contact_name", location.ContactName);
        cmd.Parameters.AddText("phone", location.Phone);
        cmd.Parameters.AddText("receiving_hours", location.ReceivingHours);
        cmd.Parameters.AddText("instructions", location.Instructions);
        cmd.Parameters.AddTyped("zone_id", NpgsqlDbType.Uuid, zoneId);
        cmd.Parameters.AddWithValue("status", status);
        return (Guid)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>An outlet whose farm copy now needs the farm's review.</summary>
    public sealed record MovedOutlet(Guid OrganizationId, Guid RequestId, string BusinessName, string OutletName);

    /// <summary>
    /// Copies an edited outlet to every farm that serves it. When the pincode changed, each farm
    /// matches it again: inside an area it stays active (in the new area); outside every area it
    /// goes back to pending for the farm to decide.
    /// </summary>
    public static async Task<List<MovedOutlet>> SyncEditAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        string businessName,
        BuyerLocationRow location,
        bool postalChanged,
        CancellationToken cancellationToken)
    {
        await using (var copy = EndpointHelpers.Sql(conn, tx, """
            update public.customer_locations
            set name = @name, address_line1 = @address, city = coalesce(@city, ''), state_province = @state,
                postal_code = @postal_code, gstin = @gstin, contact_name = @contact_name, phone = @phone,
                receiving_hours = @receiving_hours, instructions = @instructions
            where buyer_location_id = @id and status <> 'archived'
            """))
        {
            copy.Parameters.AddWithValue("id", location.Id);
            copy.Parameters.AddWithValue("name", Clip(location.Name, 150));
            copy.Parameters.AddWithValue("address", location.Address);
            copy.Parameters.AddText("city", location.City);
            copy.Parameters.AddText("state", location.StateProvince);
            copy.Parameters.AddWithValue("postal_code", location.PostalCode);
            copy.Parameters.AddText("gstin", location.Gstin);
            copy.Parameters.AddText("contact_name", location.ContactName);
            copy.Parameters.AddText("phone", location.Phone);
            copy.Parameters.AddText("receiving_hours", location.ReceivingHours);
            copy.Parameters.AddText("instructions", location.Instructions);
            await copy.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var pending = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_connection_request_locations
            set name = @name, address = @address, city = @city, postal_code = @postal_code,
                contact_name = @contact_name, phone = @phone
            where buyer_location_id = @id and decision = 'pending'
            """))
        {
            pending.Parameters.AddWithValue("id", location.Id);
            pending.Parameters.AddWithValue("name", Clip(location.Name, 150));
            pending.Parameters.AddWithValue("address", location.Address);
            pending.Parameters.AddText("city", location.City);
            pending.Parameters.AddWithValue("postal_code", location.PostalCode);
            pending.Parameters.AddText("contact_name", location.ContactName);
            pending.Parameters.AddText("phone", location.Phone);
            await pending.ExecuteNonQueryAsync(cancellationToken);
        }

        var moved = new List<MovedOutlet>();
        if (!postalChanged)
        {
            return moved;
        }

        var served = new List<(Guid LocationId, Guid OrgId)>();
        await using (var list = EndpointHelpers.Sql(conn, tx, """
            select id, organization_id from public.customer_locations
            where buyer_location_id = @id and status = 'active'
            """))
        {
            list.Parameters.AddWithValue("id", location.Id);
            await using var reader = await list.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                served.Add((reader.GetGuid(0), reader.GetGuid(1)));
            }
        }

        foreach (var (customerLocationId, orgId) in served)
        {
            var zoneId = await BuyerAccess.MatchZoneAsync(conn, tx, orgId, location.PostalCode, cancellationToken);
            await using var update = EndpointHelpers.Sql(conn, tx, """
                with loc as (
                    update public.customer_locations
                    set delivery_zone_id = coalesce(@zone_id, delivery_zone_id),
                        status = case when @zone_id is null then 'pending' else 'active' end
                    where id = @id
                    returning id
                ),
                reopened as (
                    update public.buyer_connection_request_locations rl
                    set decision = 'pending', decided_by = null, decided_at = null, matched_zone_id = null
                    where @zone_id is null and rl.customer_location_id = @id and rl.decision = 'approved'
                    returning rl.request_id
                )
                select request_id from reopened
                """);
            update.Parameters.AddWithValue("id", customerLocationId);
            update.Parameters.AddTyped("zone_id", NpgsqlDbType.Uuid, zoneId);
            if (zoneId is null && await update.ExecuteScalarAsync(cancellationToken) is Guid requestId)
            {
                moved.Add(new MovedOutlet(orgId, requestId, businessName, location.Name));
            }
            else if (zoneId is not null)
            {
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        return moved;
    }

    /// <summary>A closed outlet stops being served by every farm and leaves any open request.</summary>
    public static async Task ArchiveAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid locationId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            with farms as (
                update public.customer_locations set status = 'archived'
                where buyer_location_id = @id and status <> 'archived'
            )
            update public.buyer_connection_request_locations set decision = 'withdrawn'
            where buyer_location_id = @id and decision in ('pending', 'approved')
            """);
        cmd.Parameters.AddWithValue("id", locationId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
