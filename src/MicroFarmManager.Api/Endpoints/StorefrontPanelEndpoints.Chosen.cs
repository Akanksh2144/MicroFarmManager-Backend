using MicroFarmManager.Api.Orders;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Who a coupon for chosen customers is for: saved groups, tags and people.</summary>
public static partial class StorefrontPanelEndpoints
{
    /// <summary>A tag is the way to choose more people than this.</summary>
    private const int MaxChosenCustomers = 1000;

    /// <summary>The groups, tags and people chosen for a coupon aliased <c>c</c>, as JSON.</summary>
    private const string ChosenCustomersSql = """
        (select coalesce(json_agg(json_build_object('kind', who.kind, 'id', who.id, 'name', who.name, 'isGone', who.is_gone)
                                  order by who.kind, lower(who.name), who.id), '[]')::text
         from (
             select case when g.id is not null then 'group' when t.id is not null then 'tag' else 'person' end as kind,
                    coalesce(g.id, t.id, p.id) as id,
                    coalesce(g.name, t.name, btrim(p.name)) as name,
                    coalesce(g.removed_at, t.removed_at) is not null or p.is_active is false as is_gone
             from public.storefront_coupon_customers d
             left join public.customer_segments g on g.id = d.segment_id and g.organization_id = d.organization_id
             left join public.customer_tags t on t.id = d.tag_id and t.organization_id = d.organization_id
             left join public.customers p on p.id = d.customer_id and p.organization_id = d.organization_id
             where d.coupon_id = c.id and d.organization_id = c.organization_id
         ) who)
        """;

    private static IResult? ChosenCustomersError(string eligibility, StorefrontCouponWrite request, bool wasChosen)
    {
        if (eligibility != StorefrontCouponPricing.Chosen || (request.ChosenCustomers is null && wasChosen))
        {
            return null;
        }

        return request.ChosenCustomers is not { Count: > 0 } chosen
            ? EndpointHelpers.Invalid(nameof(request.ChosenCustomers), "Choose at least one customer, group or tag.")
            : chosen.Count > MaxChosenCustomers
                ? EndpointHelpers.Invalid(nameof(request.ChosenCustomers), $"Choose up to {MaxChosenCustomers:N0}. For more, put a tag on them and choose the tag.")
                : chosen.Any(c => c.Kind is not ("group" or "tag" or "person"))
                    ? EndpointHelpers.Invalid(nameof(request.ChosenCustomers), "Choose groups, tags or people.")
                    : null;
    }

    /// <summary>Replaces who a coupon is for. False when this brand doesn't have one of them.</summary>
    private static async Task<bool> SaveChosenCustomersAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid couponId,
        IReadOnlyList<StorefrontCouponCustomerWrite> chosen,
        CancellationToken cancellationToken)
    {
        // Someone who was joined to another record a moment ago is saved as the one that was kept, so this counts who was found.
        await using var save = EndpointHelpers.Sql(connection, transaction, """
            delete from public.storefront_coupon_customers where coupon_id = @id and organization_id = @org_id;

            with found as (
                select g.id as segment_id, null::uuid as tag_id, null::uuid as customer_id
                from public.customer_segments g where g.organization_id = @org_id and g.id = any(@groups)
                union all
                select null, t.id, null from public.customer_tags t where t.organization_id = @org_id and t.id = any(@tags)
                union all
                select null, null, p.id from public.customers p
                where p.organization_id = @org_id and p.id = any(@people)
                  and p.account_number is distinct from @holder and p.account_number is distinct from @walk_in
            ),
            saved as (
                insert into public.storefront_coupon_customers (organization_id, coupon_id, segment_id, tag_id, customer_id)
                select @org_id, @id, f.segment_id, f.tag_id, f.customer_id from found f
                on conflict do nothing
            )
            select count(*)::integer from found;
            """);
        var (groups, tags, people) = (Ids("group"), Ids("tag"), Ids("person"));
        save.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, couponId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("groups", NpgsqlDbType.Array | NpgsqlDbType.Uuid, groups)
            .AddTyped("tags", NpgsqlDbType.Array | NpgsqlDbType.Uuid, tags)
            .AddTyped("people", NpgsqlDbType.Array | NpgsqlDbType.Uuid, people)
            .AddTyped("holder", NpgsqlDbType.Text, DeliveryImport.RouteHolderAccount)
            .AddTyped("walk_in", NpgsqlDbType.Text, PosCustomers.WalkInAccount);
        return await save.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int found
            && found == groups.Length + tags.Length + people.Length;

        Guid[] Ids(string kind) => [.. chosen.Where(c => c.Kind == kind).Select(c => c.Id).Distinct()];
    }
}

/// <summary>Someone a coupon is for, and who can use it with everyone else who is chosen.</summary>
/// <param name="Kind">group, tag or person.</param>
/// <param name="Name">Null on a person, for someone who can't see customers.</param>
/// <param name="IsGone">The group or tag was deleted, or the person is in the archive. Nobody gets the coupon through it then.</param>
public sealed record StorefrontCouponCustomer(string Kind, Guid Id, string? Name, bool IsGone = false);

/// <param name="Kind">group, tag or person.</param>
public sealed record StorefrontCouponCustomerWrite(string Kind, Guid Id);
