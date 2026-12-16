using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// How prepaid plans are paid. A farm default, optionally overridden per plan,
/// allows <c>online</c>, <c>cod</c> or both. Pay on delivery collects the whole
/// checkout once with its first box, and the checkout order holds the money.
/// </summary>
internal static class SubscriptionPayments
{
    public const string Online = "online";
    public const string Cod = "cod";

    /// <summary>Statuses of a checkout order that can take a pay on delivery collection.</summary>
    public static readonly IReadOnlyCollection<string> CheckoutStatuses =
        ["confirmed", "in_preparation", "packed", "out_for_delivery", "delivered"];

    /// <summary>Null when the list is empty or holds anything but online and cod.</summary>
    public static string[]? Normalize(IEnumerable<string?>? methods)
    {
        var picked = methods?.Select(m => m?.Trim().ToLowerInvariant()).ToHashSet();
        if (picked is null || picked.Count == 0 || picked.Any(m => m is not (Online or Cod)))
        {
            return null;
        }

        return new[] { Online, Cod }.Where(picked.Contains).ToArray();
    }

    /// <summary>
    /// The methods every plan in the cart allows. An id with no card (an old
    /// branded plan) is online only.
    /// </summary>
    public static async Task<string[]> AllowedForCardsAsync(
        NpgsqlConnection conn,
        Guid organizationId,
        IReadOnlyList<Guid> variantIds,
        CancellationToken cancellationToken)
    {
        var allowed = new HashSet<string> { Online, Cod };
        var found = new HashSet<Guid>();
        await using var cmd = new NpgsqlCommand("""
            select v.id, coalesce(pl.payment_methods, s.payment_methods, '{online}'::text[])
            from public.customer_subscription_variants v
            join public.customer_subscription_plans pl
                on pl.id = v.plan_id and pl.organization_id = v.organization_id
            left join public.customer_subscription_settings s on s.organization_id = v.organization_id
            where v.organization_id = @org_id and v.id = any(@ids)
            """, conn);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = variantIds.ToArray() });
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(reader.GetGuid(0));
            allowed.IntersectWith(reader.GetFieldValue<string[]>(1));
        }

        if (variantIds.Any(id => !found.Contains(id)))
        {
            allowed.Remove(Cod);
        }

        return new[] { Online, Cod }.Where(allowed.Contains).ToArray();
    }

    /// <summary>
    /// Lateral join for a delivery stop aliased <c>o</c>. It has one row, the
    /// checkout order to collect from, only on the stop where the money is taken:
    /// the first delivered one, else the next one due.
    /// </summary>
    public const string CollectionJoin = """
        left join lateral (
            select co.id, co.total_amount, co.payment_status, co.organization_id
            from public.customer_subscription_purchases p
            join public.sales_orders co on co.id = p.sales_order_id and co.organization_id = p.organization_id
            where o.subscription_delivery_source = 'card'
              and p.id = o.subscription_delivery_purchase_id
              and p.organization_id = o.organization_id
              and p.payment_method = 'cod'
              and co.status <> 'cancelled'
              and o.id = (
                  select s.id
                  from public.customer_subscription_purchases q
                  join public.sales_orders s
                      on s.organization_id = q.organization_id and s.subscription_delivery_source = 'card'
                      and s.subscription_delivery_purchase_id = q.id
                  where q.sales_order_id = p.sales_order_id and q.organization_id = p.organization_id
                    and not s.subscription_delivery_hidden and s.status <> 'cancelled'
                  order by (s.status = 'delivered') desc, s.target_delivery_date, s.created_at, s.id
                  limit 1)
        ) collect on true
        """;

    /// <summary>The checkout order a payment taken at this stop belongs to, or null for any other stop.</summary>
    public static async Task<Guid?> CollectionOrderAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid stopId,
        CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand($"""
            select collect.id
            from public.sales_orders o
            {CollectionJoin}
            where o.id = @id and o.organization_id = @org_id
            """);
        cmd.Parameters.AddWithValue("id", stopId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as Guid?;
    }
}
