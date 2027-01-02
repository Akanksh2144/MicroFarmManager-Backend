namespace MicroFarmManager.Api.Endpoints;

/// <summary>Shared visibility rules for the delivery panel and route queries.</summary>
internal static class DeliveryStopFilters
{
    public const string NotAwaitingPrepaid = """
        and not o.subscription_delivery_hidden
        -- Handed over at the counter, so nobody delivers it.
        and o.channel <> 'pos'
        -- A courier has it, so no rider does.
        and o.carried_by is distinct from 'courier'
        and (
            o.status = 'delivered'
            or exists (
                select 1 from public.sales_order_lines line
                where line.sales_order_id = o.id and line.organization_id = o.organization_id
                  and line.line_kind = 'product' and line.product_id is not null)
            or (
                not exists (
                    select 1 from public.customer_subscription_purchases purchase
                    where purchase.sales_order_id = o.id and purchase.organization_id = o.organization_id)
                and not exists (
                    select 1 from public.branded_subscription_purchases purchase
                    where purchase.sales_order_id = o.id and purchase.organization_id = o.organization_id)
            )
        )
        """;
}
