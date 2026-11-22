namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Shared SQL for the deliveries board: prepaid cards stay off the run until
/// the farm confirms a first delivery date (or auto-activate writes one).
/// </summary>
internal static class DeliveryStopFilters
{
    /// <summary>
    /// Append after a <c>sales_orders o</c> filter. Hides a prepaid checkout
    /// only while none of its linked purchases are active, paused, or completed.
    /// One confirmed plan on a multi-plan order is enough to show the stop.
    /// </summary>
    public const string NotAwaitingPrepaid = """
        and not (
            (
                exists (
                    select 1 from public.customer_subscription_purchases csp
                    where csp.sales_order_id = o.id
                      and csp.organization_id = o.organization_id)
                and not exists (
                    select 1 from public.customer_subscription_purchases csp
                    where csp.sales_order_id = o.id
                      and csp.organization_id = o.organization_id
                      and csp.status in ('active', 'paused', 'completed'))
            )
            or (
                exists (
                    select 1 from public.branded_subscription_purchases bsp
                    where bsp.sales_order_id = o.id
                      and bsp.organization_id = o.organization_id)
                and not exists (
                    select 1 from public.branded_subscription_purchases bsp
                    where bsp.sales_order_id = o.id
                      and bsp.organization_id = o.organization_id
                      and bsp.status in ('active', 'paused', 'completed'))
            )
        )
        """;
}
