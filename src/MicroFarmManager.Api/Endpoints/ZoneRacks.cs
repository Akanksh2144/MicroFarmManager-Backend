using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Keeps a grow room's racks and shelves in line with the rack count and total
/// tray slots the settings screen edits. Racks are deactivated rather than
/// deleted because trays and tasks may still point at their shelves.
/// </summary>
internal static class ZoneRacks
{
    private const int DefaultSlotsPerRack = 16;

    public static async Task SyncAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        Guid facilityId,
        Guid zoneId,
        string zoneCode,
        int? racksCount,
        int? totalTraySlots,
        CancellationToken cancellationToken)
    {
        var racks = new List<(Guid Id, bool IsActive, int DisplayOrder)>();
        await using (var cmd = Command(conn, tx, """
            select id, is_active, display_order from public.racks
            where zone_id = @zone_id and organization_id = @org_id
            order by display_order, created_at;
            """, zoneId, organizationId))
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                racks.Add((reader.GetGuid(0), reader.GetBoolean(1), reader.GetInt32(2)));
            }
        }

        var active = racks.Where(rack => rack.IsActive).Select(rack => rack.Id).ToList();
        var currentTotal = await CurrentCapacityAsync(conn, tx, zoneId, organizationId, cancellationToken);

        var targetRacks = Math.Max(1, racksCount ?? active.Count);
        var targetTotal = Math.Max(targetRacks, totalTraySlots ?? (currentTotal > 0 ? currentTotal : targetRacks * DefaultSlotsPerRack));
        if (targetRacks == active.Count && targetTotal == currentTotal)
        {
            return;
        }

        if (targetRacks < active.Count)
        {
            var retired = active.Skip(targetRacks).ToArray();
            await using var cmd = Command(conn, tx, """
                update public.racks set is_active = false, updated_at = now() where id = any(@ids) and organization_id = @org_id;
                update public.shelves set is_active = false, updated_at = now() where rack_id = any(@ids) and organization_id = @org_id;
                """, zoneId, organizationId);
            cmd.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, retired);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            active = active.Take(targetRacks).ToList();
        }

        foreach (var rack in racks.Where(rack => !rack.IsActive).Take(targetRacks - active.Count).ToList())
        {
            await using var cmd = Command(conn, tx, """
                update public.racks set is_active = true, updated_at = now() where id = @rack_id and organization_id = @org_id;
                update public.shelves set is_active = true, updated_at = now() where rack_id = @rack_id and organization_id = @org_id;
                """, zoneId, organizationId);
            cmd.Parameters.AddWithValue("rack_id", NpgsqlDbType.Uuid, rack.Id);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            active.Add(rack.Id);
        }

        var nextOrder = racks.Count == 0 ? 1 : racks.Max(rack => rack.DisplayOrder) + 1;
        while (active.Count < targetRacks)
        {
            var rackId = Guid.NewGuid();
            var rackCode = $"{zoneCode}-r{nextOrder}";
            await using var cmd = Command(conn, tx, """
                insert into public.racks (id, organization_id, facility_id, zone_id, name, code, rack_type, display_order, is_active, created_at, updated_at)
                values (@rack_id, @org_id, @facility_id, @zone_id, @name, @code, 'vertical_rack', @display_order, true, now(), now());
                """, zoneId, organizationId);
            cmd.Parameters.AddWithValue("rack_id", NpgsqlDbType.Uuid, rackId);
            cmd.Parameters.AddWithValue("facility_id", NpgsqlDbType.Uuid, facilityId);
            cmd.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, $"Rack {nextOrder}");
            cmd.Parameters.AddWithValue("code", NpgsqlDbType.Varchar, rackCode);
            cmd.Parameters.AddWithValue("display_order", NpgsqlDbType.Integer, nextOrder);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            active.Add(rackId);
            nextOrder++;
        }

        var rackSlots = Split(targetTotal, active.Count);
        for (var i = 0; i < active.Count; i++)
        {
            await SetRackCapacityAsync(conn, tx, organizationId, facilityId, zoneId, active[i], rackSlots[i], cancellationToken);
        }
    }

    // Divides total as evenly as possible so the parts add back up to it.
    private static int[] Split(int total, int parts) =>
        Enumerable.Range(0, parts).Select(i => total / parts + (i < total % parts ? 1 : 0)).ToArray();

    private static async Task<int> CurrentCapacityAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid zoneId, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = Command(conn, tx, """
            select coalesce(sum(s.tray_capacity), 0)::int
            from public.shelves s
            join public.racks r on r.id = s.rack_id and r.is_active
            where s.zone_id = @zone_id and s.organization_id = @org_id and s.is_active;
            """, zoneId, organizationId);
        return (int)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    // Splits the rack's slots across its active shelves, creating a first
    // shelf when the rack has none.
    private static async Task SetRackCapacityAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        Guid facilityId,
        Guid zoneId,
        Guid rackId,
        int slots,
        CancellationToken cancellationToken)
    {
        var shelves = new List<Guid>();
        await using (var cmd = Command(conn, tx, """
            select id from public.shelves where rack_id = @rack_id and organization_id = @org_id and is_active order by tier_number;
            """, zoneId, organizationId))
        {
            cmd.Parameters.AddWithValue("rack_id", NpgsqlDbType.Uuid, rackId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                shelves.Add(reader.GetGuid(0));
            }
        }

        if (shelves.Count == 0)
        {
            await using var insert = Command(conn, tx, """
                insert into public.shelves (id, organization_id, facility_id, zone_id, rack_id, tier_number, name, code, tray_capacity, has_lights, display_order, is_active, created_at, updated_at)
                select @shelf_id, @org_id, @facility_id, @zone_id, @rack_id,
                       coalesce(max(s.tier_number), 0) + 1,
                       'Level ' || (coalesce(max(s.tier_number), 0) + 1),
                       r.code || '-s' || (coalesce(max(s.tier_number), 0) + 1),
                       @cap, true, 1, true, now(), now()
                from public.racks r
                left join public.shelves s on s.rack_id = r.id and s.organization_id = r.organization_id
                where r.id = @rack_id and r.organization_id = @org_id
                group by r.code;
                """, zoneId, organizationId);
            insert.Parameters.AddWithValue("shelf_id", NpgsqlDbType.Uuid, Guid.NewGuid());
            insert.Parameters.AddWithValue("facility_id", NpgsqlDbType.Uuid, facilityId);
            insert.Parameters.AddWithValue("rack_id", NpgsqlDbType.Uuid, rackId);
            insert.Parameters.AddWithValue("cap", NpgsqlDbType.Integer, slots);
            await insert.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        // A shelf holds at least one tray, so a rack with more shelves than
        // slots keeps one per shelf.
        var shelfSlots = Split(Math.Max(slots, shelves.Count), shelves.Count);
        for (var i = 0; i < shelves.Count; i++)
        {
            await using var update = Command(conn, tx, """
                update public.shelves set tray_capacity = @cap, updated_at = now() where id = @shelf_id and organization_id = @org_id;
                """, zoneId, organizationId);
            update.Parameters.AddWithValue("cap", NpgsqlDbType.Integer, shelfSlots[i]);
            update.Parameters.AddWithValue("shelf_id", NpgsqlDbType.Uuid, shelves[i]);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static NpgsqlCommand Command(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, Guid zoneId, Guid organizationId)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("zone_id", NpgsqlDbType.Uuid, zoneId);
        cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, organizationId);
        return cmd;
    }
}
