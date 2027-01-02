using System.Text.Json;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>What goes well with a product, its web address, its words for Google, its sale date and its limit for one order.</summary>
public static partial class ProductGroupEndpoints
{
    private const int TogetherDays = 180;
    private const int TogetherAtLeast = 3;

    /// <summary>A product as another one's list shows it. Its alias is other.</summary>
    private const string GoesWithSql = """
        jsonb_build_object(
            'id', other.id, 'name', other.name, 'status', other.status,
            'coverUrl', (select i.public_url from public.product_group_images i
                         where i.group_id = other.id and i.organization_id = other.organization_id order by i.sort_order limit 1),
            'soldOut', not exists (
                select 1 from public.products s
                where s.group_id = other.id and s.organization_id = other.organization_id and s.is_active and not s.sold_out
                  and not exists (select 1 from private.stock_numbers(s.organization_id, array[s.id]) n where n.to_sell <= 0)))
        """;

    /// <summary>A <see cref="ProductExtras"/> of the product g.</summary>
    private const string ExtrasSql = $"""
        jsonb_build_object(
            'goesOnSaleAt', to_char(private.brand_clock(g.organization_id, g.goes_on_sale_at), 'YYYY-MM-DD"T"HH24:MI:SS'),
            'maxPerOrder', g.max_per_order, 'listingTitle', g.listing_title, 'listingText', g.listing_text,
            'webAddress', coalesce((select a.address from public.product_addresses a
                                    where a.group_id = g.id and a.organization_id = g.organization_id and a.is_current), ''),
            'wasOnSale', private.product_was_on_sale(g.id),
            'goesWith', coalesce((
                select jsonb_agg({GoesWithSql} order by w.position)
                from public.product_goes_with w
                join public.product_groups other on other.id = w.with_group_id and other.organization_id = w.organization_id
                where w.group_id = g.id and w.organization_id = g.organization_id), '[]'))::text
        """;

    /// <summary>
    /// What people bought in the same order as this product, most often first. One or two orders say nothing, so it takes three.
    /// </summary>
    private static async Task<IResult> BoughtTogetherAsync(
        Guid id,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            with orders as materialized (
                select distinct l.sales_order_id as id
                from public.products p
                join public.sales_order_lines l on l.product_id = p.id and l.organization_id = p.organization_id
                join public.sales_orders so on so.id = l.sales_order_id and so.organization_id = l.organization_id
                where p.group_id = @id and p.organization_id = @org_id and l.line_kind = 'product'
                  and so.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery', 'delivered')
                  and so.order_date > private.brand_today(@org_id) - @days
            ),
            together as (
                select p.group_id, count(distinct o.id) as times
                from orders o
                join public.sales_order_lines l on l.sales_order_id = o.id and l.organization_id = @org_id
                join public.products p on p.id = l.product_id and p.organization_id = l.organization_id
                where l.line_kind = 'product' and p.group_id <> @id
                group by p.group_id
                having count(distinct o.id) >= @at_least
            )
            select coalesce(jsonb_agg({GoesWithSql} order by t.times desc, lower(other.name), other.id), '[]')::text
            from (select * from together order by times desc, group_id limit 50) t
            join public.product_groups other on other.id = t.group_id and other.organization_id = @org_id
            where other.removed_at is null and other.status = 'on_sale' and other.loose_unit is null
            """);
        command.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("days", NpgsqlDbType.Integer, TogetherDays)
            .AddTyped("at_least", NpgsqlDbType.Integer, TogetherAtLeast);
        var found = JsonSerializer.Deserialize<List<ProductGoesWith>>((string)(await command.ExecuteScalarAsync(cancellationToken))!, Json) ?? [];
        return Results.Ok(found.Where(p => !p.SoldOut).Take(ProductGroupRules.MaxGoesWith));
    }

    /// <summary>What was typed as an address, whether this product can have it, and two free ones when it can't.</summary>
    private static async Task<IResult> CheckAddressAsync(
        string? address,
        Guid? id,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            with typed as (
                select private.address_from(left(@address, 300)) as address
            ),
            tried as (
                select n, t.address || case when n > 1 then '-' || n else '' end as address
                from typed t cross join generate_series(1, 50) as n
                where t.address <> ''
            ),
            free as (
                select tried.n, tried.address from tried
                where not exists (
                    select 1 from public.product_addresses a
                    where a.organization_id = @org_id and a.address = tried.address and a.group_id is distinct from @id)
            )
            select t.address, exists (select 1 from free where n = 1),
                   array(select f.address from free f where f.n > 1 order by f.n limit 2)
            from typed t
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("address", NpgsqlDbType.Text, address ?? string.Empty);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var isFree = reader.GetBoolean(1);
        return Results.Ok(new ProductAddressCheck(reader.GetString(0), isFree, isFree ? [] : reader.GetFieldValue<string[]>(2)));
    }
}

/// <summary>A product beside another one. Shoppers don't see it there while it's hidden or sold out.</summary>
public sealed record ProductGoesWith(Guid Id, string Name, string Status, string? CoverUrl, bool SoldOut);

/// <param name="Address">What was typed, as it would be kept. Empty when it has no English letters or numbers.</param>
/// <param name="Others">Free ones close to it, when another product has it.</param>
public sealed record ProductAddressCheck(string Address, bool IsFree, IReadOnlyList<string> Others);

/// <param name="GoesOnSaleAt">When it goes on sale by itself, on the clock where the brand is. Null without a date.</param>
/// <param name="MaxPerOrder">The most of it a shopper can put in one order, all sizes together.</param>
/// <param name="ListingTitle">What Google and shared links show. Null uses its name.</param>
/// <param name="ListingText">The words under that. Null uses the start of its description.</param>
/// <param name="WebAddress">The last part of its link.</param>
/// <param name="WasOnSale">Shoppers could buy it at some time, so its link stays when its name changes.</param>
public sealed record ProductExtras(
    DateTime? GoesOnSaleAt, int? MaxPerOrder, string? ListingTitle, string? ListingText, string WebAddress, bool WasOnSale,
    IReadOnlyList<ProductGoesWith> GoesWith);

/// <summary>All of them at once: what's empty here is emptied, except the web address.</summary>
public sealed record ProductExtrasWrite
{
    /// <summary>On the clock where the brand is, such as 2027-01-10T09:00. Only a hidden product has one.</summary>
    public DateTime? GoesOnSaleAt { get; init; }
    public int? MaxPerOrder { get; init; }
    public string? ListingTitle { get; init; }
    public string? ListingText { get; init; }

    /// <summary>Left out: it stays as it is. Empty: made from the name again.</summary>
    public string? WebAddress { get; init; }

    /// <summary>In order, 8 at most.</summary>
    public IReadOnlyList<Guid>? GoesWith { get; init; }
}
