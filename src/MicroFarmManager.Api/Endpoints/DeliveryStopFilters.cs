namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Shared SQL for the deliveries board: prepaid cards stay off the run until
/// the farm confirms a first delivery date (or auto-activate writes one).
/// </summary>
internal static class DeliveryStopFilters
{
    /// <summary>
    /// Append after a <c>sales_orders o</c> filter. Excludes purchases still
    /// awaiting payment or farm confirmation.
    /// </summary>
    public const string NotAwaitingPrepaid = """
        and not exists (
            select 1 from public.customer_subscription_purchases csp
            where csp.sales_order_id = o.id
              and csp.organization_id = o.organization_id
              and csp.status in ('awaiting_payment', 'awaiting_confirmation'))
        and not exists (
            select 1 from public.branded_subscription_purchases bsp
            where bsp.sales_order_id = o.id
              and bsp.organization_id = o.organization_id
              and bsp.status = 'awaiting_confirmation')
        """;
}
