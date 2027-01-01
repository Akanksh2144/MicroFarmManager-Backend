using MicroFarmManager.Api.Integrations;
using Npgsql;
using ConnectionRow = MicroFarmManager.Api.Integrations.ShopifyConnection;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>How a brand's Shopify orders are doing, for the store's page.</summary>
public static partial class ShopifyEndpoints
{
    /// <param name="Kind">changed, added or cancelled in Shopify and waiting for a person, not_told (Shopify didn't take that it was sent), or not_followed.</param>
    /// <param name="Name">What Shopify calls it, e.g. <c>#1001</c>.</param>
    /// <param name="Error">For not_told: one of <see cref="ShopifyErrors"/> or <see cref="ShopifySendErrors"/>.</param>
    public sealed record OrderNeed(string Kind, Guid OrderId, string OrderNumber, string? Name, string? Error);

    /// <param name="TellWhenSent">Shopify hears that an order was sent from here.</param>
    /// <param name="Error">One of <see cref="ShopifyErrors"/> while orders can't be kept in step.</param>
    /// <param name="MoreNeeds">How many need a look beyond those in <paramref name="Needs"/>.</param>
    public sealed record OrdersInStep(
        bool TellWhenSent, DateTimeOffset? LookedAt, DateTimeOffset? FailingSince, string? Error, IReadOnlyList<OrderNeed> Needs, int MoreNeeds);

    private static async Task<OrdersInStep> OrdersInStepAsync(NpgsqlDataSource dataSource, ConnectionRow connection, CancellationToken cancellationToken)
    {
        // An order with something that isn't linked is under that item, and while nothing gets through, that alone says it all.
        await using var cmd = dataSource.CreateCommand($"""
            with needs as (
                select case when m.look ->> 'kind' = 'cancelled' then 1 else 2 end as place, coalesce(m.look ->> 'kind', 'not_followed') as kind,
                       m.sales_order_id, m.external_order_name as name, null as error
                from public.integration_order_imports m
                join public.sales_orders so on so.id = m.sales_order_id and so.organization_id = m.organization_id
                where m.connection_id = @id and m.status = 'imported' and m.unmatched_keys = '{"{}"}'
                  and ((m.look is not null and {ShopLook.FitsSql("m", "so")}) or m.follow_tries >= 3)
                union all
                select 3, 'not_told', s.sales_order_id, m.external_order_name, s.error
                from public.integration_order_sends s
                left join public.integration_order_imports m on m.connection_id = s.connection_id and m.external_order_id = s.external_order_id
                where s.connection_id = @id and {ShopifySendErrors.NeedsLookSql} and (not @failing or s.error in ('{ShopifyErrors.Refused}', '{ShopifySendErrors.OnHold}'))
            )
            select (select count(*) from needs)::int, n.kind, o.id, o.order_number, n.name, n.error
            from needs n
            join public.sales_orders o on o.id = n.sales_order_id and o.organization_id = @org_id
            order by n.place, o.created_at desc, o.id
            limit @most
            """);
        cmd.Parameters.AddWithValue("id", connection.Id);
        cmd.Parameters.AddWithValue("org_id", connection.OrganizationId);
        cmd.Parameters.AddWithValue("failing", connection.OrdersFailingSince is not null);
        cmd.Parameters.AddWithValue("most", MaxNeeds);
        var needs = new List<OrderNeed>();
        var total = 0;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            total = reader.GetInt32(0);
            needs.Add(new(reader.GetString(1), reader.GetGuid(2), reader.GetString(3), TextOrNull(reader, 4), TextOrNull(reader, 5)));
        }

        return new(
            connection.TellWhenSent, connection.OrdersLookedAt, connection.OrdersFailingSince, connection.OrdersError, needs, total - needs.Count);
    }
}
