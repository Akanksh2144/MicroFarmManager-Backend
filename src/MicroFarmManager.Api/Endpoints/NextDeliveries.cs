using MicroFarmManager.Api.Security;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Each customer's earliest delivery that hasn't been made, late ones included.</summary>
internal static class NextDeliveries
{
    /// <summary>
    /// Uses open orders and plan boxes. A plan recorded by staff has no box orders, so its own
    /// next date is used. Stops imported from a spreadsheet aren't in the order list, so they don't count. Paused and cancelled plans have no next delivery.
    /// </summary>
    private static readonly string Sql = $"""
        with plans as (
            select id, organization_id, customer_id, status, next_delivery_date from public.branded_subscription_purchases
            where organization_id = @org_id
            union all
            select id, organization_id, customer_id, status, next_delivery_date from public.customer_subscription_purchases
            where organization_id = @org_id
        )
        select customer_id, min(day)
        from (
            select o.customer_id, o.target_delivery_date as day
            from public.sales_orders o
            where o.organization_id = @org_id
              and o.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery')
              and not o.subscription_delivery_hidden
              and (o.internal_notes is null or o.internal_notes not like '{DeliveryImport.NotesPrefix}%')
              and (@all_facilities or o.facility_id = any(@facility_ids))
              and not {PlanCheckouts.Is("o")}
            union all
            select p.customer_id, p.next_delivery_date
            from plans p
            where p.status = 'active' and p.next_delivery_date is not null
              and not exists (
                  select 1 from public.sales_orders box
                  where box.organization_id = p.organization_id and box.subscription_delivery_purchase_id = p.id)
        ) deliveries
        group by customer_id
        """;

    public static async Task<Dictionary<Guid, DateOnly>> LoadAsync(
        NpgsqlDataSource dataSource, Guid organizationId, FacilityAccessScope scope, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(Sql);
        command.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, organizationId);
        command.Parameters.AddWithValue("all_facilities", NpgsqlDbType.Boolean, scope.AllFacilities);
        command.Parameters.AddWithValue("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, scope.FacilityIds);

        var next = new Dictionary<Guid, DateOnly>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            next[reader.GetGuid(0)] = reader.GetFieldValue<DateOnly>(1);
        }

        return next;
    }
}
