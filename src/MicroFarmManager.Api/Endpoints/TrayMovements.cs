using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Live trays left with customers: one customer_tray_movements row per delivered order, with
/// the live-tray cases dropped and the empties the driver collected.
/// </summary>
public static class TrayMovements
{
    public const int MaxCount = 10_000;

    /// <summary>Live-tray cases on an order (1 case = 1 tray): what was delivered once it is, else what was ordered.</summary>
    public const string LiveTraysSql = """
        (select coalesce(sum(coalesce(nullif(l.quantity_fulfilled, 0), l.quantity_ordered)), 0)
         from public.sales_order_lines l
         join public.products p on p.id = l.product_id
         where l.sales_order_id = {0}.id and l.organization_id = {0}.organization_id
           and l.line_kind = 'product' and p.product_type = 'live_tray')::int
        """;

    /// <summary>
    /// Records the trays for a delivered order: <paramref name="dropped"/> (by default its live-tray cases) and
    /// <paramref name="collected"/> (by default what was recorded before, else 0). Nothing is written for an
    /// order without trays either way.
    /// </summary>
    public static async Task<(int Dropped, int Collected)?> RecordAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid orgId,
        Guid orderId,
        int? dropped,
        int? collected,
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            with o as (
                select so.id, so.organization_id, so.customer_id, so.customer_location_id,
                       {string.Format(System.Globalization.CultureInfo.InvariantCulture, LiveTraysSql, "so")} as live_trays
                from public.sales_orders so
                where so.id = @order_id and so.organization_id = @org_id
            ),
            counts as (
                select o.*,
                       coalesce(@dropped, o.live_trays) as dropped,
                       coalesce(@collected, (select m.collected from public.customer_tray_movements m where m.sales_order_id = o.id), 0) as collected
                from o
            )
            insert into public.customer_tray_movements (
                organization_id, customer_id, customer_location_id, sales_order_id, dropped, collected, recorded_by)
            select organization_id, customer_id, customer_location_id, id, dropped, collected, @user_id
            from counts
            where dropped > 0 or collected > 0 or exists (select 1 from public.customer_tray_movements m where m.sales_order_id = counts.id)
            on conflict (sales_order_id) do update
            set dropped = excluded.dropped, collected = excluded.collected, recorded_by = excluded.recorded_by
            returning dropped, collected
            """, conn, tx);
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddTyped("dropped", NpgsqlDbType.Integer, dropped);
        cmd.Parameters.AddTyped("collected", NpgsqlDbType.Integer, collected);
        cmd.Parameters.AddWithValue("user_id", userId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetInt32(0), reader.GetInt32(1)) : null;
    }
}
