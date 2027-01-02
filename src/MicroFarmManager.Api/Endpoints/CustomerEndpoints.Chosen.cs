using System.Text.Json;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Which of a brand's discounts for chosen customers someone who is shopping can have.</summary>
public static partial class CustomerEndpoints
{
    /// <summary>
    /// The coupons for chosen customers that this login is chosen for: by name, by a tag, or by being in a saved group now.
    /// A group or tag that was deleted chooses nobody, and nobody in the archive is chosen. Someone who never joined the
    /// brand isn't one of its customers, so there's nothing for them.
    /// </summary>
    internal static async Task<HashSet<Guid>> CouponsForAsync(
        NpgsqlConnection connection, Guid organizationId, Guid userId, DateOnly today, CancellationToken cancellationToken)
    {
        var coupons = new HashSet<Guid>();
        var groups = new Dictionary<Guid, (CustomerFilters Filters, List<Guid> Coupons)>();
        Guid customerId = default;
        await using (var find = new NpgsqlCommand("""
            select d.coupon_id, c.id, g.id, g.filters::text
            from public.app_customer_farm_links l
            join public.customers c on c.id = l.customer_id and c.organization_id = l.organization_id and c.is_active
            join public.storefront_coupons s on s.organization_id = l.organization_id
                and s.customer_eligibility = 'chosen' and (s.ends_on is null or s.ends_on >= @today)
            join public.storefront_coupon_customers d on d.coupon_id = s.id and d.organization_id = s.organization_id
            left join public.customer_segments g on g.id = d.segment_id and g.organization_id = d.organization_id and g.removed_at is null
            where l.user_id = @user_id and l.organization_id = @org_id
              and (d.customer_id = c.id or g.id is not null or exists (
                  select 1
                  from public.customer_tag_links has
                  join public.customer_tags t on t.id = has.tag_id and t.organization_id = has.organization_id and t.removed_at is null
                  where has.customer_id = c.id and has.tag_id = d.tag_id and has.organization_id = d.organization_id))
            """, connection))
        {
            find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
                .AddTyped("today", NpgsqlDbType.Date, today);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                customerId = reader.GetGuid(1);
                if (reader.IsDBNull(2))
                {
                    coupons.Add(reader.GetGuid(0));
                }
                else if (groups.TryGetValue(reader.GetGuid(2), out var known))
                {
                    known.Coupons.Add(reader.GetGuid(0));
                }
                else if (CheckFilter(JsonSerializer.Deserialize<CustomerFilters>(reader.GetString(3), FilterJson)!, out var filters) is null)
                {
                    groups.Add(reader.GetGuid(2), (filters, [reader.GetGuid(0)]));
                }
            }
        }

        // Groups need their orders added up, so only the ones that could still make a difference are looked at.
        // Who spent the most can't be told from one customer's orders. Every other group can, so those go first.
        foreach (var needsEveryone in (bool[])[false, true])
        {
            var open = groups.Values
                .Where(group => (group.Filters.Group == "top") == needsEveryone && !group.Coupons.All(coupons.Contains))
                .ToList();
            if (open.Count == 0)
            {
                continue;
            }

            await using var command = new NpgsqlCommand(null, connection);
            BindPeople(command.Parameters, organizationId, seesOrders: true, facilityIds: null, needsEveryone ? null : [customerId]);
            command.Parameters.AddTyped("shopper", NpgsqlDbType.Uuid, customerId);
            var isIn = open.Select((group, at) => $"coalesce({Narrow(group.Filters, command.Parameters, $"_{at}")}, false)");
            command.CommandText = $"with {PeopleSql} select {string.Join(",\n", isIn)} from people p where p.id = @shopper";
            await using var answer = await command.ExecuteReaderAsync(cancellationToken);
            if (await answer.ReadAsync(cancellationToken))
            {
                coupons.UnionWith(open.Where((_, at) => answer.GetBoolean(at)).SelectMany(group => group.Coupons));
            }
        }

        return coupons;
    }
}
