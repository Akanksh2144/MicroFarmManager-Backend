using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Infrastructure.Persistence;

/// <summary>
/// The one definition of a plan checkout: an order that only paid for a prepaid plan. Each box has
/// its own order, so a checkout is a payment and not a delivery. It can stay open long after its
/// boxes arrive. An order that also sells catalog products is a delivery and does not count here.
/// </summary>
public static class PlanCheckouts
{
    private const string Purchases = """
        (select id, organization_id, sales_order_id from public.branded_subscription_purchases
         union all
         select id, organization_id, sales_order_id from public.customer_subscription_purchases)
        """;

    private const string IdsSql = $"""
        select purchase.sales_order_id as "Value"
        from {Purchases} purchase
        where purchase.sales_order_id is not null
          and not exists (
              select 1 from public.sales_order_lines line
              where line.sales_order_id = purchase.sales_order_id and line.organization_id = purchase.organization_id
                and line.line_kind = 'product' and line.product_id is not null)
        """;

    /// <summary>A SQL condition, true when the <c>sales_orders</c> row called <paramref name="order"/> is a plan checkout.</summary>
    public static string Is(string order) => $"""
        (not exists (
            select 1 from public.sales_order_lines line
            where line.sales_order_id = {order}.id and line.organization_id = {order}.organization_id
              and line.line_kind = 'product' and line.product_id is not null)
         and (exists (
                select 1 from public.branded_subscription_purchases purchase
                where purchase.sales_order_id = {order}.id and purchase.organization_id = {order}.organization_id)
              or exists (
                select 1 from public.customer_subscription_purchases purchase
                where purchase.sales_order_id = {order}.id and purchase.organization_id = {order}.organization_id)))
        """;

    /// <summary>
    /// The same rule for EF queries. Spans every farm, so only use it to filter orders that are
    /// already limited to the caller's farm.
    /// </summary>
    public static IQueryable<Guid> Ids(MicroFarmDbContext db) => db.Database.SqlQueryRaw<Guid>(IdsSql);

    /// <summary>
    /// Plan checkouts whose first box has its own order. Plans sold before boxes had orders were
    /// delivered through the checkout, so those checkouts still count as a past delivery.
    /// Spans every farm, like <see cref="Ids"/>.
    /// </summary>
    public static IQueryable<Guid> IdsWithFirstBox(MicroFarmDbContext db) => db.Database.SqlQueryRaw<Guid>($"""
        {IdsSql}
          and exists (
              select 1 from public.sales_orders box
              where box.organization_id = purchase.organization_id
                and box.subscription_delivery_purchase_id = purchase.id
                and box.subscription_delivery_number = 1)
        """);
}
