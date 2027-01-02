using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>What the product page shows around the product: its cost, first stock, recent sales and the products beside it.</summary>
public static partial class ProductGroupEndpoints
{
    private const int SalesDays = 30;

    /// <summary>The same people who see costs in Stock. Everyone else gets none, and can't change them either.</summary>
    private static readonly string[] CostPermissions = ["inventory:view"];

    /// <summary>The products before and after this one, in the order and with the filters of the list the person came from.</summary>
    private static async Task<IResult> NeighboursAsync(
        Guid id,
        [AsParameters] ListQuery query,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        var seesSales = await permissions.HasAnyPermissionAsync(SalesPermissions, cancellationToken);
        var (filter, problem) = await ListFilter.ReadAsync(tenant.FarmId.Value, query, seesSales, http, cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        // The product itself keeps its place even when it no longer fits the filter, so Next still goes on from there.
        await using var command = dataSource.CreateCommand($"""
            with listed as (
                select g.id, g.name, {filter.SortKeySql} as sort_key, coalesce({ListFilter.Sql}, false) as fits
                from public.product_groups g {filter.SortFromSql}
                where g.organization_id = @org_id and g.removed_at is null
            ),
            placed as (
                select g.id, g.fits,
                       lag(g.id) over near as previous_id, lag(g.name) over near as previous_name,
                       lead(g.id) over near as next_id, lead(g.name) over near as next_name,
                       row_number() over near::int as position,
                       (count(*) filter (where g.fits) over ())::int as total
                from listed g
                where g.fits or g.id = @id
                window near as (order by {filter.OrderSql})
            )
            select previous_id, previous_name, next_id, next_name, case when fits then position end, total
            from placed where id = @id
            """);
        filter.AddTo(command.Parameters);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Results.Ok(new ProductGroupNeighboursResponse(
                reader.IsDBNull(0) ? null : new ProductGroupNeighbour(reader.GetGuid(0), reader.GetString(1)),
                reader.IsDBNull(2) ? null : new ProductGroupNeighbour(reader.GetGuid(2), reader.GetString(3)),
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                reader.GetInt32(5)))
            : EndpointHelpers.NotFound("Product not found.");
    }

    /// <summary>
    /// What it sold in the last 30 days, today included, by the day each order was placed. An online order counts
    /// once it's paid, and a cancelled one never does. Someone who works at some locations sees only theirs.
    /// </summary>
    private static async Task<IResult> SalesAsync(
        Guid id,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        await using var command = dataSource.CreateCommand("""
            select o.currency::text, days.first, days.last, p.id, p.option1, p.option2, p.option3, sold.units, sold.amount
            from public.product_groups g
            join public.organizations o on o.id = g.organization_id
            cross join lateral (select private.brand_today(g.organization_id) - @days + 1 as first, private.brand_today(g.organization_id) as last) days
            left join lateral (
                select l.product_id, sum(l.quantity_ordered)::int as units, sum(l.line_total) as amount
                from public.products mine
                join public.sales_order_lines l on l.product_id = mine.id and l.organization_id = mine.organization_id
                join public.sales_orders so on so.id = l.sales_order_id and so.organization_id = l.organization_id
                where mine.group_id = g.id and mine.organization_id = g.organization_id
                  and l.line_kind = 'product'
                  and so.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery', 'delivered')
                  and so.order_date between days.first and days.last
                  and (@facilities::uuid[] is null or so.facility_id = any(@facilities))
                group by l.product_id) sold on true
            left join public.products p on p.id = sold.product_id
            where g.id = @id and g.organization_id = @org_id and g.removed_at is null
            order by p.size_order, p.name, p.id
            """);
        command.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("days", NpgsqlDbType.Integer, SalesDays)
            .AddTyped("facilities", NpgsqlDbType.Array | NpgsqlDbType.Uuid, scope.AllFacilities ? null : scope.FacilityIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var currency = string.Empty;
        var (first, last) = (default(DateOnly), default(DateOnly));
        var found = false;
        var sizes = new List<ProductSizeSales>();
        while (await reader.ReadAsync(cancellationToken))
        {
            found = true;
            currency = reader.GetString(0).Trim();
            (first, last) = (reader.GetFieldValue<DateOnly>(1), reader.GetFieldValue<DateOnly>(2));
            if (!reader.IsDBNull(3))
            {
                sizes.Add(new ProductSizeSales(
                    reader.GetGuid(3),
                    new[] { Text(reader, 4), Text(reader, 5), Text(reader, 6) }.OfType<string>().ToArray(),
                    reader.GetInt32(7),
                    reader.GetDecimal(8)));
            }
        }

        return found
            ? Results.Ok(new ProductGroupSalesResponse(SalesDays, first, last, sizes.Sum(s => s.Units), sizes.Sum(s => s.Amount), currency, sizes))
            : EndpointHelpers.NotFound("Product not found.");
    }

    /// <summary>A product's first stock can be typed with it. After that there's one place to change it, so the numbers can't disagree.</summary>
    private static async Task<IResult?> RefuseOpeningStockAsync(
        Guid? id, ProductDraft draft, IPermissionChecker permissions, CancellationToken cancellationToken)
    {
        var first = draft.Sizes.FindIndex(s => s.OpeningStock is not null);
        if (first < 0)
        {
            return null;
        }

        var field = $"Sizes[{first}].{nameof(ProductSizeWrite.OpeningStock)}";
        if (id is not null)
        {
            return EndpointHelpers.Invalid(field, "Change this in Stock. Here it's only for a new product.");
        }

        if (await permissions.IsModuleEnabledAsync(Modules.Farm, cancellationToken))
        {
            return EndpointHelpers.Invalid(field, "This brand grows what it sells, so its stock is in Inventory.");
        }

        return await permissions.HasAnyPermissionAsync(["inventory:receive"], cancellationToken)
            ? null
            : PermissionAuthorizationExtensions.PermissionDenied("inventory:receive");
    }

    /// <summary>Saves what was typed beside the sizes, in the same transaction as the product. Returns the sizes that are now counted.</summary>
    private static async Task<Guid[]> SaveCostsAndStockAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, ProductDraft draft,
        bool seesCosts, Guid? callerId, CancellationToken cancellationToken)
    {
        if (draft.Sizes.All(s => s.OpeningStock is null && (s.UnitCost is null || !seesCosts)))
        {
            return [];
        }

        // The writer has just numbered them in the order they were sent.
        var ids = new List<Guid>();
        await using (var read = EndpointHelpers.Sql(connection, transaction, """
            select id from public.products
            where group_id = @id and organization_id = @org_id and is_active
            order by size_order, id
            """))
        {
            read.Parameters.AddTyped("id", NpgsqlDbType.Uuid, groupId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        var sizes = draft.Sizes.Zip(ids, (size, id) => (Id: id, size.UnitCost, size.OpeningStock)).ToList();
        var typed = sizes.Where(s => seesCosts && s.UnitCost is not null).ToList();
        if (typed.Count > 0)
        {
            // Only a changed cost is new. Saving the same one again would hide that it came from a delivery.
            await using var save = EndpointHelpers.Sql(connection, transaction, """
                insert into public.product_costs (organization_id, product_id, unit_cost, set_by, set_at)
                select @org_id, t.id, nullif(t.cost, 0), @by, now()
                from unnest(@ids, @costs) as t(id, cost)
                left join private.product_cost_now(@org_id, @ids) n on n.product_id = t.id
                where nullif(t.cost, 0) is distinct from n.unit_cost
                on conflict (product_id, organization_id) do update
                set unit_cost = excluded.unit_cost, set_by = excluded.set_by, set_at = excluded.set_at
                """);
            save.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("by", NpgsqlDbType.Uuid, callerId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, typed.Select(s => s.Id).ToArray())
                .AddTyped("costs", NpgsqlDbType.Array | NpgsqlDbType.Numeric, typed.Select(s => s.UnitCost!.Value).ToArray());
            await save.ExecuteNonQueryAsync(cancellationToken);
        }

        var here = sizes.Where(s => s.OpeningStock > 0).ToList();
        if (here.Count > 0)
        {
            await using var receive = EndpointHelpers.Sql(connection, transaction,
                $"select private.receive_stock(@org_id, {StockEndpoints.PlaceSql}, @lines)");
            receive.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("lines", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(here.Select(s => new
                {
                    product_id = s.Id,
                    units = s.OpeningStock,
                    unit_cost = seesCosts && s.UnitCost > 0 ? s.UnitCost : null,
                })));
            await receive.ExecuteNonQueryAsync(cancellationToken);
        }

        // "0" means there are none yet, so it starts out counted and sold out.
        var none = sizes.Where(s => s.OpeningStock == 0).ToList();
        if (none.Count > 0)
        {
            await using var count = EndpointHelpers.Sql(connection, transaction,
                $"select private.count_stock(@org_id, {StockEndpoints.PlaceSql}, @lines)");
            count.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("lines", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(none.Select(s => new { product_id = s.Id, counted = 0 })));
            await count.ExecuteNonQueryAsync(cancellationToken);
        }

        return [.. here.Concat(none).Select(s => s.Id)];
    }

    /// <summary>What one of each size costs the brand now, for the warning about selling below it. Sizes without a cost are left out.</summary>
    private static async Task<IResult> CostsAsync(
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select cost.product_id, cost.unit_cost
            from private.product_cost_now(@org_id) cost
            join public.products p on p.id = cost.product_id and p.organization_id = @org_id
            join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id
            where p.is_active and g.removed_at is null
            order by cost.product_id
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        var costs = new List<ProductSizeCost>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            costs.Add(new ProductSizeCost(reader.GetGuid(0), reader.GetDecimal(1)));
        }

        return Results.Ok(costs);
    }

    private static async Task<ProductGroupResponse> WithCostsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid orgId, ProductGroupResponse product, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "select product_id, unit_cost, delivered_on from private.product_cost_now(@org_id, @ids)", connection, transaction);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, product.Sizes.Select(s => s.Id).ToArray());
        var costs = new Dictionary<Guid, (decimal Cost, DateOnly? DeliveredOn)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            costs[reader.GetGuid(0)] = (reader.GetDecimal(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<DateOnly>(2));
        }

        return product with
        {
            Sizes = [.. product.Sizes.Select(s => costs.TryGetValue(s.Id, out var cost)
                ? s with { UnitCost = cost.Cost, CostDeliveredOn = cost.DeliveredOn }
                : s)],
        };
    }
}
