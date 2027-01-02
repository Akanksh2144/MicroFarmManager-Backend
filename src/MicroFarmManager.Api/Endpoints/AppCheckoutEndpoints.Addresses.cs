using System.Security.Claims;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

public static partial class AppCheckoutEndpoints
{
    /// <summary>Which product a link is for. One it had before still finds it, and the answer says the address it has now.</summary>
    private static async Task<IResult> ShopAddressAsync(
        Guid organizationId,
        string address,
        [FromQuery] string? scope,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (NormalizeScope(scope) is not { } appScope)
        {
            return EndpointHelpers.Invalid("scope", "Scope must be shiso or branded.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await LoadPersonAsync(conn, userId, appScope, organizationId, cancellationToken) is null)
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        if (await LoadFarmAsync(conn, organizationId, cancellationToken) is not { } farm)
        {
            return MissingFarm();
        }

        if (appScope == "branded" && farm.BrandedStatus != "active")
        {
            return NotInApp();
        }

        await using var cmd = new NpgsqlCommand("""
            select now.group_id, now.address
            from public.product_addresses typed
            join public.product_addresses now on now.group_id = typed.group_id and now.organization_id = typed.organization_id and now.is_current
            where typed.organization_id = @org_id and typed.address = lower(@address)
              and exists (
                  select 1 from public.products p
                  where p.group_id = typed.group_id and p.organization_id = @org_id and p.is_active and btrim(p.currency) = @currency
                    and case when @scope = 'shiso' then p.publish_shiso else p.publish_branded end)
            """, conn);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("address", address);
        cmd.Parameters.AddWithValue("currency", farm.Currency);
        cmd.Parameters.AddWithValue("scope", appScope);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Results.Ok(new AppShopAddress(reader.GetGuid(0), reader.GetString(1)))
            : EndpointHelpers.NotFound("This product isn't in the shop any more.");
    }

    /// <summary>What to say when the basket has more of a product than one order can. All its sizes count together.</summary>
    private static async Task<string?> OverLimitAsync(
        NpgsqlConnection conn, Guid organizationId, List<AppLineRequest> lines, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select g.name, g.max_per_order::int
            from unnest(@ids, @quantities) as w(product_id, quantity)
            join public.products p on p.id = w.product_id and p.organization_id = @org_id
            join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id
            where g.max_per_order is not null
            group by g.id, g.name, g.max_per_order
            having sum(w.quantity) > g.max_per_order
            order by g.name
            limit 1
            """, conn);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("ids", lines.Select(l => l.ProductId).ToArray());
        cmd.Parameters.AddWithValue("quantities", lines.Select(l => l.Quantity).ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? $"You can buy up to {reader.GetInt32(1)} of {reader.GetString(0).Trim()} in one order." : null;
    }
}

/// <param name="Address">The one it has now. When it isn't the one that was asked for, go there instead.</param>
public sealed record AppShopAddress(Guid GroupId, string Address);
