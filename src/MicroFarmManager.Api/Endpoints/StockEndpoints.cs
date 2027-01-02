using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Errors;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Stock for brands that don't grow what they sell: what each size has, what came in, counts, changes and
/// their history. A size isn't counted until someone adds or counts it. The numbers and every rule about
/// them live in the database (<c>private.stock_numbers</c>, <c>receive_stock</c>, <c>count_stock</c>,
/// <c>change_stock</c>, <c>fill_packs</c>, <c>undo_stock_change</c>), so checkout, orders and these pages can't disagree.
/// Brands with the farm part on keep <see cref="PackagedStockEndpoints"/>. Every number of a loose size is in grams or
/// millilitres, and its cost is per kg or per litre.
/// </summary>
public static partial class StockEndpoints
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 100;
    private const int MaxLines = 500;
    private const int MaxUnits = ProductGroupRules.MaxUnits;
    private const int MaxLooseUnits = ProductGroupRules.MaxLooseUnits;
    private const int MaxWarning = 100_000;
    private const int MaxDeliveries = 50;
    private const int DefaultHistoryLimit = 30;
    private const int MaxHistoryLimit = 100;
    private const int MaxAttempts = 4;

    /// <summary>Indian food rules ask for 45 days left when food is delivered, so that's when to look.</summary>
    internal const int ExpiringWithinDays = 45;

    private static readonly string[] Shows = ["all", "low", "sold_out", "expiring", "not_counted"];

    // What a person can say happened. "expired" is one of them so it can be taken out on purpose.
    private static readonly string[] TakeAway = ["damaged", "expired", "given_away", "used"];
    private static readonly string[] ChangeKinds = [.. TakeAway, "came_back", "other"];

    public static IEndpointRouteBuilder MapStockEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/stock").RequireAuthorization().RequireActiveMember().AddEndpointFilter(RefuseFarmsAsync);

        group.MapGet("/", ListAsync).WithName("ListStock").RequirePermission("inventory:view");
        group.MapGet("/left", LeftAsync).WithName("ListStockLeft").RequirePermission("inventory:view", "orders:create", "orders:view");
        group.MapGet("/suppliers", SuppliersAsync).WithName("ListStockSuppliers").RequirePermission("inventory:view", "inventory:receive");
        group.MapGet("/sizes/{productId:guid}", GetSizeAsync).WithName("GetStockSize").RequirePermission("inventory:view");
        group.MapGet("/sizes/{productId:guid}/history", HistoryAsync).WithName("ListStockHistory").RequirePermission("inventory:view");

        group.MapPost("/received", ReceiveAsync).WithName("ReceiveStock").RequirePermission("inventory:receive").WithIdempotency();
        group.MapPost("/count", CountAsync).WithName("CountStock").RequirePermission("inventory:adjust").WithIdempotency();
        group.MapPost("/sizes/{productId:guid}/change", ChangeAsync).WithName("ChangeStock").RequirePermission("inventory:adjust").WithIdempotency();
        group.MapPost("/sizes/{productId:guid}/stop", StopAsync).WithName("StopCountingStock").RequirePermission("inventory:adjust");
        group.MapPost("/changes/{id:guid}/undo", UndoAsync).WithName("UndoStockChange").RequirePermission("inventory:adjust", "inventory:receive");
        group.MapPut("/warning", SetBrandWarningAsync).WithName("SetLowStockWarning").RequirePermission("inventory:adjust");
        group.MapPut("/sizes/{productId:guid}/warning", SetSizeWarningAsync).WithName("SetSizeLowStockWarning").RequirePermission("inventory:adjust");
        // A barcode is part of the product, so it needs the same permission as changing one.
        group.MapPut("/sizes/{productId:guid}/barcode", SetBarcodeAsync).WithName("SetStockSizeBarcode").RequirePermission("crops:manage");
        MapRestock(group);
        MapFill(group);
        return app;
    }

    /// <summary>Two ways of counting the same packs would disagree, so a farm keeps its own Inventory page.</summary>
    private static async ValueTask<object?> RefuseFarmsAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var permissions = context.HttpContext.RequestServices.GetRequiredService<IPermissionChecker>();
        return await permissions.IsModuleEnabledAsync(Modules.Farm, context.HttpContext.RequestAborted)
            ? Results.Problem(
                title: "Use Inventory",
                detail: "This brand grows what it sells, so its stock is in Inventory.",
                statusCode: StatusCodes.Status403Forbidden,
                extensions: new Dictionary<string, object?> { ["code"] = "farm_stock" })
            : await next(context);
    }

    // Reading ------------------------------------------------------------------------------

    /// <summary>
    /// Every size on the list, with its numbers and what needs a look. Low leaves out sold out, because
    /// they need different things done. lasts is how many days it has left, when enough was sold to say. The brand's number
    /// is in packs, so a loose size warns by its days, its own number, or when it's all gone. Needs @org_id.
    /// </summary>
    private static readonly string SizesSql = $"""
        sizes as materialized (
            select p.id, p.group_id, g.name as group_name, p.name, nullif(concat_ws(', ', p.option1, p.option2, p.option3), '') as label,
                   p.sku, p.barcode, p.size_order, p.counts_stock, p.sold_out as marked_sold_out,
                   n.in_hand, n.for_orders, n.to_sell, n.expired, n.short, n.next_expiry, p.low_stock_at,
                   p.counts_stock and n.to_sell > 0
                       and private.stock_runs_low(
                           n.to_sell, p.low_stock_at, case when p.loose_unit is null then o.low_stock_at else least(o.low_stock_at, 1) end,
                           o.low_stock_days, pace.lasts) as is_low,
                   p.counts_stock and n.to_sell <= 0 as is_sold_out,
                   p.counts_stock and coalesce(n.next_expiry <= private.brand_today(o.id) + {ExpiringWithinDays}, false) as is_expiring,
                   exists (
                       select 1 from public.integration_shop_items i join public.integration_connections c on c.id = i.connection_id
                       where i.product_id = p.id and i.gone_at is null and i.stock_told is not null and i.stock_problem is null
                         and c.stock_shared_at is not null) as is_shared,
                   n.held_back, pace.lasts, pace.lasts <= o.low_stock_days as goes_soon, coalesce(sales.units_sold, 0) as units_sold, sales.sold_over,
                   coalesce(coming.bought, 0) as coming, coalesce(coming.made, 0) as being_made, p.loose_unit
            from public.products p
            join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id
            join public.organizations o on o.id = p.organization_id
            left join private.stock_numbers(@org_id) n on n.product_id = p.id
            left join private.stock_sales(@org_id) sales on sales.product_id = p.id
            left join private.stock_coming(@org_id) coming on coming.product_id = p.id
            cross join lateral (select private.stock_days_left(n.to_sell, sales.units_sold, sales.sold_over) as lasts) pace
            where p.organization_id = @org_id and p.is_active and g.removed_at is null
        )
        """;

    private const string SizeColumns = """
        s.id, s.name, s.label, s.sku, s.barcode, s.counts_stock, s.marked_sold_out, coalesce(s.in_hand, 0), coalesce(s.for_orders, 0),
        coalesce(s.to_sell, 0), coalesce(s.expired, 0), coalesce(s.short, 0), s.next_expiry, s.low_stock_at,
        s.is_low, s.is_sold_out, s.is_expiring, s.is_shared, coalesce(s.held_back, 0),
        case when s.is_low and s.goes_soon then s.lasts end, s.coming, s.being_made, s.loose_unit
        """;

    private const int SizeColumnCount = 23;

    private static StockSize ReadSize(NpgsqlDataReader reader, int at = 0) => new(
        reader.GetGuid(at),
        reader.GetString(at + 1),
        reader.IsDBNull(at + 2) ? null : reader.GetString(at + 2),
        reader.GetString(at + 3),
        reader.IsDBNull(at + 4) ? null : reader.GetString(at + 4),
        reader.GetBoolean(at + 5),
        reader.GetBoolean(at + 6),
        reader.GetInt32(at + 7),
        reader.GetInt32(at + 8),
        reader.GetInt32(at + 9),
        reader.GetInt32(at + 10),
        reader.GetInt32(at + 11),
        reader.IsDBNull(at + 12) ? null : reader.GetFieldValue<DateOnly>(at + 12),
        reader.IsDBNull(at + 13) ? null : reader.GetInt32(at + 13),
        reader.GetBoolean(at + 14),
        reader.GetBoolean(at + 15),
        reader.GetBoolean(at + 16),
        reader.GetBoolean(at + 17),
        reader.GetInt32(at + 18),
        reader.IsDBNull(at + 19) ? null : reader.GetInt32(at + 19),
        reader.GetInt32(at + 20),
        reader.GetInt32(at + 21),
        reader.IsDBNull(at + 22) ? null : reader.GetString(at + 22));

    /// <summary>
    /// The lists of what needs someone start with the most urgent size: the one that runs out first, sold
    /// most, or expires first. Their pages count sizes, so one product can be in two places. The other
    /// lists go by product, A to Z.
    /// </summary>
    private static async Task<IResult> ListAsync(
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        string? search,
        string? show,
        Guid? categoryId,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        var showKey = EndpointHelpers.TrimOrNull(show)?.ToLowerInvariant() ?? "all";
        if (!Shows.Contains(showKey))
        {
            return EndpointHelpers.Invalid(nameof(show), $"Choose one of: {string.Join(", ", Shows)}.");
        }

        var take = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize);
        var number = Math.Max(page ?? 1, 1);
        var code = EndpointHelpers.ToCode(search ?? string.Empty);

        // Only the sizes that match are listed under their product, so "Low" doesn't also show the ones that are fine.
        await using var command = dataSource.CreateCommand($"""
            with {SizesSql},
            matched as (
                select s.* from sizes s
                where case @show when 'low' then s.is_low when 'sold_out' then s.is_sold_out
                                 when 'expiring' then s.is_expiring when 'not_counted' then not s.counts_stock else true end
                  and (@search::text is null or s.group_name ilike @search or s.name ilike @search or s.sku ilike @search
                       or s.sku ilike @code or s.barcode ilike @search)
                  and (@category_id::uuid is null or exists (
                       select 1 from public.product_group_categories c
                       where c.group_id = s.group_id and c.organization_id = @org_id and c.category_id = @category_id))
            ),
            placed as (
                select m.*, case when @show in ('low', 'sold_out', 'expiring')
                    then row_number() over (order by
                        case @show when 'low' then m.lasts when 'sold_out' then -m.units_sold else m.next_expiry - date '2000-01-01' end nulls last,
                        m.to_sell, lower(m.group_name), m.group_id, m.size_order, m.id)
                    else dense_rank() over (order by lower(m.group_name), m.group_id) end as place
                from matched m
            ),
            counts as (
                select count(*)::int as every, count(*) filter (where counts_stock)::int as counted,
                       count(*) filter (where is_low)::int as low, count(*) filter (where is_sold_out)::int as sold_out,
                       count(*) filter (where is_expiring)::int as expiring, count(*) filter (where not counts_stock)::int as not_counted
                from sizes
            )
            select c.every, c.counted, c.low, c.sold_out, c.expiring, c.not_counted,
                   coalesce((select max(place) from placed), 0)::int,
                   o.low_stock_at, o.low_stock_days,
                   exists (select 1 from public.integration_connections where organization_id = @org_id and provider = 'shopify' and disconnected_at is null
                           and stock_shared_at is null),
                   (select json_agg(json_build_object('id', c.id, 'name', c.name) order by c.sort_order, c.id)::text
                    from public.storefront_categories c
                    where c.organization_id = @org_id and exists (
                        select 1 from public.product_group_categories pc join sizes s on s.group_id = pc.group_id
                        where pc.category_id = c.id and pc.organization_id = c.organization_id)),
                   (select count(*)::int from public.restock_orders where organization_id = @org_id and ended is null),
                   r.*
            from counts c
            join public.organizations o on o.id = @org_id
            left join lateral (
                select s.group_id, s.group_name, img.public_url,
                       array(select pc.category_id from public.product_group_categories pc
                             where pc.group_id = s.group_id and pc.organization_id = @org_id) as category_ids,
                       {SizeColumns}
                from placed s
                left join lateral (
                    select public_url from public.product_group_images i
                    where i.group_id = s.group_id and i.organization_id = @org_id
                    order by i.option_position is not null, i.sort_order
                    limit 1
                ) img on true
                where s.place > @skip and s.place <= @skip + @take
                order by s.place, s.size_order, s.id
            ) r on true
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("show", NpgsqlDbType.Text, showKey)
            .AddTyped("search", NpgsqlDbType.Text, EndpointHelpers.ContainsPattern(search))
            .AddTyped("code", NpgsqlDbType.Text, EndpointHelpers.ContainsPattern(code.Length > 1 ? code : null))
            .AddTyped("category_id", NpgsqlDbType.Uuid, categoryId)
            .AddTyped("take", NpgsqlDbType.Integer, take)
            .AddTyped("skip", NpgsqlDbType.Integer, (int)Math.Min((long)(number - 1) * take, int.MaxValue - MaxPageSize));

        var items = new List<StockProduct>();
        StockCounts counts = new(0, 0, 0, 0, 0, 0);
        var total = 0;
        var (lowStockAt, lowStockDays) = (0, 0);
        var shopify = false;
        var openOrders = 0;
        List<StockCategory> categories = [];
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts = new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5));
            total = reader.GetInt32(6);
            (lowStockAt, lowStockDays) = (reader.GetInt32(7), reader.GetInt32(8));
            shopify = reader.GetBoolean(9);
            if (categories.Count == 0 && !reader.IsDBNull(10))
            {
                categories = JsonSerializer.Deserialize<List<StockCategory>>(reader.GetString(10), JsonSerializerOptions.Web) ?? [];
            }

            openOrders = reader.GetInt32(11);
            if (reader.IsDBNull(12))
            {
                break;
            }

            var groupId = reader.GetGuid(12);
            if (items.Count == 0 || items[^1].Id != groupId)
            {
                items.Add(new StockProduct(
                    groupId, reader.GetString(13), reader.IsDBNull(14) ? null : reader.GetString(14), reader.GetFieldValue<Guid[]>(15), []));
            }

            items[^1].Sizes.Add(ReadSize(reader, 16));
        }

        return Results.Ok(new StockListResponse(items, total, number, take, counts, lowStockAt, lowStockDays, categories, shopify, openOrders));
    }

    /// <summary>What each counted size has left to sell. A size that isn't here isn't counted, so it never runs out.</summary>
    private static async Task<IResult> LeftAsync(
        [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("select product_id, to_sell from private.stock_numbers(@org_id)");
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        var items = new List<StockLeft>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new StockLeft(reader.GetGuid(0), reader.GetInt32(1)));
        }

        return Results.Ok(items);
    }

    private static async Task<IResult> SuppliersAsync(
        [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select id, name from public.suppliers where organization_id = @org_id and is_active order by lower(name) limit 1000
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        var items = new List<StockSupplier>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new StockSupplier(reader.GetGuid(0), reader.GetString(1)));
        }

        return Results.Ok(items);
    }

    private static async Task<IResult> GetSizeAsync(
        Guid productId, [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection);
        foreach (var sql in new[]
        {
            $"""
            with {SizesSql}
            select {SizeColumns}, s.group_id, s.group_name, o.low_stock_at, img.public_url, o.low_stock_days,
                   coalesce(src.made_here, false), u.id, u.name
            from sizes s
            join public.organizations o on o.id = @org_id
            left join private.size_sources(@org_id, array[@id]) src on src.product_id = s.id
            left join public.suppliers u on u.id = src.supplier_id and u.organization_id = @org_id
            left join lateral (
                select i.public_url
                from public.product_group_images i join public.products p on p.id = s.id
                where i.group_id = s.group_id and i.organization_id = @org_id
                order by private.size_photo_rank(i.option_position, i.option_values, p.option1, p.option2, p.option3), i.sort_order
                limit 1
            ) img on true
            where s.id = @id
            """,
            // What's on the shelf, in the order it goes out.
            """
            select k.id, k.units_on_hand, k.units_available, k.best_by_date, k.best_by_date < private.brand_today(@org_id),
                   k.unit_cost * case when p.loose_unit is null then 1 else 1000 end, c.id, c.kind, c.received_on, u.name, c.bill_number, c.created_at,
                   first_in.units, c.undone_at is null and c.kind not in ('found', 'stopped', 'shopify')
            from public.packaged_stock k
            join public.products p on p.id = k.product_id and p.organization_id = k.organization_id
            join public.stock_changes c on c.id = k.stock_change_id and c.organization_id = k.organization_id
            left join public.suppliers u on u.id = c.supplier_id and u.organization_id = c.organization_id
            left join lateral (
                select sum(t.units_delta)::int as units from public.packaged_stock_transactions t
                where t.packaged_stock_id = k.id and t.stock_change_id = c.id and t.reason is distinct from 'undone'
            ) first_in on true
            where k.organization_id = @org_id and k.product_id = @id and k.units_on_hand > 0
            order by k.best_by_date nulls last, k.pack_date, k.created_at, k.id
            limit @deliveries
            """,
            // Newest first, because that's who lets go when something breaks.
            """
            select o.id, o.order_number, o.status::text, sum(l.quantity_allocated)::int, sum(l.quantity_ordered - l.quantity_allocated)::int
            from public.sales_order_lines l
            join public.sales_orders o on o.id = l.sales_order_id and o.organization_id = l.organization_id
            where l.organization_id = @org_id and l.product_id = @id
              and o.status in ('draft', 'confirmed', 'in_preparation', 'packed')
              and private.order_keeps_stock(o.id, o.status, o.pay_by)
            group by o.id, o.order_number, o.status, o.created_at
            order by o.created_at desc, o.id desc
            limit 200
            """,
        })
        {
            var part = new NpgsqlBatchCommand(sql);
            part.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
                .AddTyped("id", NpgsqlDbType.Uuid, productId)
                .AddTyped("deliveries", NpgsqlDbType.Integer, MaxDeliveries);
            batch.BatchCommands.Add(part);
        }

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return NoSuchSize();
        }

        var size = ReadSize(reader);
        var groupId = reader.GetGuid(SizeColumnCount);
        var groupName = reader.GetString(SizeColumnCount + 1);
        var brandWarning = reader.GetInt32(SizeColumnCount + 2);
        var image = reader.IsDBNull(SizeColumnCount + 3) ? null : reader.GetString(SizeColumnCount + 3);
        var brandDays = reader.GetInt32(SizeColumnCount + 4);
        var madeHere = reader.GetBoolean(SizeColumnCount + 5);
        var supplier = reader.IsDBNull(SizeColumnCount + 6) ? null : new StockSupplier(reader.GetGuid(SizeColumnCount + 6), reader.GetString(SizeColumnCount + 7));

        var deliveries = new List<StockDelivery>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            deliveries.Add(new StockDelivery(
                reader.GetGuid(0),
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateOnly>(3),
                !reader.IsDBNull(4) && reader.GetBoolean(4),
                reader.GetDecimal(5) is var cost && cost > 0 ? cost : null,
                reader.GetGuid(6),
                reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetFieldValue<DateOnly>(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetFieldValue<DateTimeOffset>(11),
                reader.IsDBNull(12) ? 0 : reader.GetInt32(12),
                reader.GetBoolean(13)));
        }

        var orders = new List<StockOrder>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            orders.Add(new StockOrder(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), size.CountsStock ? reader.GetInt32(4) : 0));
        }

        return Results.Ok(new StockSizeResponse(size, groupId, groupName, image, brandWarning, brandDays, madeHere, supplier, deliveries, orders));
    }

    /// <summary>
    /// What changed the number in hand, newest first, with the total after each. Keeping items for an
    /// order moves nothing off the shelf, so it isn't a line.
    /// </summary>
    private static async Task<IResult> HistoryAsync(
        Guid productId,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        long? before,
        int? limit,
        CancellationToken cancellationToken)
    {
        var take = Math.Clamp(limit ?? DefaultHistoryLimit, 1, MaxHistoryLimit);
        await using var command = dataSource.CreateCommand("""
            with moves as (
                select t.entry_number, t.units_delta, t.stock_change_id, t.sales_order_id, t.reason = 'undone' as is_undo, t.transacted_at as created_at,
                       t.performed_by_user_id as performed_by, sum(t.units_delta) over (order by t.entry_number) as total
                from public.packaged_stock_transactions t
                join public.packaged_stock k on k.id = t.packaged_stock_id and k.organization_id = t.organization_id
                where t.organization_id = @org_id and k.product_id = @id and k.stock_change_id is not null and t.units_delta <> 0
            ),
            lines as (
                -- One thing a person did can touch several deliveries. It's still one line.
                select max(entry_number) as entry, sum(units_delta)::int as units,
                       (array_agg(total order by entry_number desc))[1]::int as total,
                       stock_change_id, sales_order_id, coalesce(is_undo, false) as is_undo, created_at,
                       (array_agg(performed_by))[1] as performed_by
                from moves
                group by stock_change_id, sales_order_id, coalesce(is_undo, false), created_at
            )
            select l.entry, l.units, l.total, l.created_at, l.is_undo, c.id, c.kind, c.note, c.bill_number, u.name, c.undone_at is not null,
                   o.id, o.order_number,
                   coalesce(nullif(btrim(m.display_name), ''), split_part(who.email, '@', 1)),
                   (select count(distinct k2.product_id)::int from public.packaged_stock_transactions t2
                    join public.packaged_stock k2 on k2.id = t2.packaged_stock_id
                    where t2.stock_change_id = c.id), o.channel, other.name, other.units
            from lines l
            left join public.stock_changes c on c.id = l.stock_change_id and c.organization_id = @org_id
            left join public.suppliers u on u.id = c.supplier_id and u.organization_id = c.organization_id
            left join public.sales_orders o on o.id = l.sales_order_id and o.organization_id = @org_id
            left join auth.users who on who.id = coalesce(case when l.is_undo then c.undone_by else c.created_by end, l.performed_by)
            left join public.organization_memberships m on m.organization_id = @org_id and m.user_id = who.id
            -- Filling packs moves two sizes, so each one's line names the other.
            left join lateral (
                select p3.name, abs(sum(t3.units_delta))::int as units
                from public.packaged_stock_transactions t3
                join public.packaged_stock k3 on k3.id = t3.packaged_stock_id
                join public.products p3 on p3.id = k3.product_id
                where c.kind = 'packed' and t3.stock_change_id = c.id and k3.product_id <> @id and t3.reason is distinct from 'undone'
                group by p3.id
            ) other on true
            where @before::bigint is null or l.entry < @before
            order by l.entry desc
            limit @take + 1
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("id", NpgsqlDbType.Uuid, productId)
            .AddTyped("before", NpgsqlDbType.Bigint, before)
            .AddTyped("take", NpgsqlDbType.Integer, take);

        var items = new List<StockHistoryLine>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var units = reader.GetInt32(1);
                var isUndo = reader.GetBoolean(4);
                var changeId = reader.IsDBNull(5) ? (Guid?)null : reader.GetGuid(5);
                var changeKind = reader.IsDBNull(6) ? null : reader.GetString(6);
                var undone = !reader.IsDBNull(10) && reader.GetBoolean(10);
                items.Add(new StockHistoryLine(
                    reader.GetInt64(0),
                    reader.GetFieldValue<DateTimeOffset>(3),
                    isUndo ? "undone" : changeKind ?? (units < 0 ? "sent" : "brought_back"),
                    isUndo ? changeKind : null,
                    units,
                    reader.GetInt32(2),
                    reader.IsDBNull(13) ? null : reader.GetString(13),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(11) ? null : reader.GetGuid(11),
                    reader.IsDBNull(12) ? null : reader.GetString(12),
                    changeId,
                    reader.IsDBNull(14) ? 0 : reader.GetInt32(14),
                    undone,
                    CanUndo: changeId is not null && !undone && !isUndo && changeKind is not ("found" or "stopped" or "shopify"),
                    reader.IsDBNull(15) ? null : reader.GetString(15),
                    reader.IsDBNull(16) ? null : reader.GetString(16),
                    reader.IsDBNull(17) ? null : reader.GetInt32(17)));
            }
        }

        if (items.Count == 0 && before is null && !await SizeExistsAsync(dataSource, tenant.FarmId.Value, productId, cancellationToken))
        {
            return NoSuchSize();
        }

        var more = items.Count > take;
        return Results.Ok(new StockHistoryResponse(more ? items[..take] : items, more));
    }

    // Changing ------------------------------------------------------------------------------

    private static async Task<IResult> ReceiveAsync(
        [FromBody] ReceiveStockRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (CheckLines(request.Lines?.Count) is { } wrongLines)
        {
            return wrongLines;
        }

        var orgId = tenant.FarmId.Value;
        var today = await TodayAsync(dataSource, orgId, cancellationToken);
        var errors = new Dictionary<string, string[]>();
        for (var i = 0; i < request.Lines!.Count; i++)
        {
            var line = request.Lines[i];
            if (line.ProductId == Guid.Empty)
            {
                errors[$"lines[{i}].productId"] = ["Pick a size."];
            }

            if (line.Units is < 1 or > MaxLooseUnits)
            {
                errors[$"lines[{i}].units"] = [HowManyCame];
            }

            if (line.UnitCost is < 0 or > 10_000_000)
            {
                errors[$"lines[{i}].unitCost"] = ["The cost can't be below zero."];
            }

            if (line.BestBy < today)
            {
                errors[$"lines[{i}].bestBy"] = ["This date has passed, so it couldn't be sold."];
            }
        }

        if (request.ReceivedOn > today)
        {
            errors["receivedOn"] = ["Pick today or an earlier day."];
        }

        if (EndpointHelpers.TrimOrNull(request.BillNumber) is { Length: > 80 })
        {
            errors["billNumber"] = ["Keep the bill number to 80 characters."];
        }

        if (EndpointHelpers.TrimOrNull(request.SupplierName) is { Length: > 150 })
        {
            errors["supplierName"] = ["Keep the supplier's name to 150 characters."];
        }

        CheckNote(request.Note, errors);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var payload = JsonSerializer.Serialize(request.Lines.Select(l => new
        {
            product_id = l.ProductId,
            units = l.Units,
            unit_cost = l.UnitCost,
            best_by = l.BestBy?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        }));
        var productIds = request.Lines.Select(l => l.ProductId).Distinct().ToArray();
        var result = await SaveAsync(dataSource, user, async (connection, transaction) =>
        {
            if (await TooManyPacksAsync(
                connection, transaction, orgId, request.Lines.Select(l => (l.ProductId, l.Units)), "lines[{0}].units", HowManyCame, cancellationToken) is { } tooMany)
            {
                return tooMany;
            }

            var (supplierId, supplierError) = await SupplierAsync(connection, transaction, orgId, request.SupplierId, request.SupplierName, cancellationToken);
            if (supplierError is not null)
            {
                return supplierError;
            }

            var function = request.RestockOrderId is null
                ? $"private.receive_stock(@org_id, {PlaceSql}, @lines,"
                : $"private.receive_restock_order(@org_id, {PlaceSql}, @order_id, @keep_waiting, @lines,";
            await using var receive = EndpointHelpers.Sql(
                connection, transaction, $"select {function} @supplier_id, @received_on, @bill_number, @note)");
            if (request.RestockOrderId is { } orderId)
            {
                receive.Parameters
                    .AddTyped("order_id", NpgsqlDbType.Uuid, orderId)
                    .AddTyped("keep_waiting", NpgsqlDbType.Boolean, request.KeepWaiting);
            }

            receive.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("lines", NpgsqlDbType.Jsonb, payload)
                .AddTyped("supplier_id", NpgsqlDbType.Uuid, supplierId)
                .AddTyped("received_on", NpgsqlDbType.Date, request.ReceivedOn)
                .AddTyped("bill_number", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.BillNumber))
                .AddTyped("note", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Note));
            var changeId = (Guid)(await receive.ExecuteScalarAsync(cancellationToken))!;
            return Results.Ok(new StockChangeResponse(changeId, request.Lines.Sum(l => (long)l.Units), productIds.Length));
        }, cancellationToken);
        return Published(result, realtime, orgId, productIds);
    }

    private static async Task<IResult> CountAsync(
        [FromBody] CountStockRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (CheckLines(request.Lines?.Count) is { } wrongLines)
        {
            return wrongLines;
        }

        var errors = new Dictionary<string, string[]>();
        for (var i = 0; i < request.Lines!.Count; i++)
        {
            if (request.Lines[i].Counted is < 0 or > MaxLooseUnits)
            {
                errors[$"lines[{i}].counted"] = [HowManyCounted];
            }
        }

        CheckNote(request.Note, errors);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var orgId = tenant.FarmId.Value;
        var payload = JsonSerializer.Serialize(request.Lines.Select(l => new { product_id = l.ProductId, counted = l.Counted, expected = l.Expected }));
        var result = await SaveAsync(dataSource, user, async (connection, transaction) =>
        {
            if (await TooManyPacksAsync(
                connection, transaction, orgId, request.Lines.Select(l => (l.ProductId, l.Counted)), "lines[{0}].counted", HowManyCounted, cancellationToken) is { } tooMany)
            {
                return tooMany;
            }

            await using var count = EndpointHelpers.Sql(connection, transaction, $"""
                select private.count_stock(@org_id, {PlaceSql}, @lines, @note)::text
                """);
            count.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("lines", NpgsqlDbType.Jsonb, payload)
                .AddTyped("note", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Note));
            using var answer = JsonDocument.Parse((string)(await count.ExecuteScalarAsync(cancellationToken))!);
            if (answer.RootElement.TryGetProperty("moved", out var moved))
            {
                var items = moved.EnumerateArray()
                    .Select(m => new StockMoved(
                        m.GetProperty("product_id").GetGuid(),
                        m.GetProperty("in_hand") is { ValueKind: JsonValueKind.Number } inHand ? inHand.GetInt32() : null))
                    .ToList();
                return Results.Problem(
                    title: "Changed while you counted",
                    detail: items.Count == 1
                        ? "One size sold or changed while you were counting. Check it again. Nothing was saved."
                        : $"{items.Count} sizes sold or changed while you were counting. Check them again. Nothing was saved.",
                    statusCode: StatusCodes.Status409Conflict,
                    extensions: new Dictionary<string, object?> { ["code"] = "stock_moved", ["items"] = items });
            }

            return Results.Ok(new StockChangeResponse(
                answer.RootElement.GetProperty("change_id").GetGuid(), request.Lines.Sum(l => (long)l.Counted), request.Lines.Count));
        }, cancellationToken);
        return Published(result, realtime, orgId, request.Lines.Select(l => l.ProductId));
    }

    private static async Task<IResult> ChangeAsync(
        Guid productId,
        [FromBody] ChangeStockRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var kind = EndpointHelpers.TrimOrNull(request.Kind)?.ToLowerInvariant() ?? string.Empty;
        if (!ChangeKinds.Contains(kind))
        {
            errors["kind"] = [$"Pick what happened: {string.Join(", ", ChangeKinds)}."];
        }

        if (request.Units == 0 || Math.Abs((long)request.Units) > MaxLooseUnits
            || (TakeAway.Contains(kind) && request.Units > 0) || (kind == "came_back" && request.Units < 0))
        {
            errors["units"] = [kind == "came_back" ? "Type how many came back." : "Type how many."];
        }

        if (kind == "other" && EndpointHelpers.TrimOrNull(request.Note) is null)
        {
            errors["note"] = ["Say what happened, so the history makes sense later."];
        }

        CheckNote(request.Note, errors);
        if (errors.Count > 0)
        {
            return await SizeExistsAsync(dataSource, tenant.FarmId.Value, productId, cancellationToken)
                ? Results.ValidationProblem(errors)
                : NoSuchSize();
        }

        var orgId = tenant.FarmId.Value;
        var result = await SaveAsync(dataSource, user, async (connection, transaction) =>
        {
            if (await TooManyPacksAsync(
                connection, transaction, orgId, [(productId, Math.Abs(request.Units))], "units", "Type how many, up to 1,000,000.", cancellationToken) is { } tooMany)
            {
                return tooMany;
            }

            await using var change = EndpointHelpers.Sql(connection, transaction, $"""
                select private.change_stock(@org_id, {PlaceSql}, @id, @kind, @units, @note, @stock_id)
                """);
            change.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("id", NpgsqlDbType.Uuid, productId)
                .AddTyped("kind", NpgsqlDbType.Text, kind)
                .AddTyped("units", NpgsqlDbType.Integer, request.Units)
                .AddTyped("note", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Note))
                .AddTyped("stock_id", NpgsqlDbType.Uuid, request.StockId);
            return Results.Ok(new StockChangeResponse((Guid)(await change.ExecuteScalarAsync(cancellationToken))!, request.Units, 1));
        }, cancellationToken);
        return Published(result, realtime, orgId, [productId]);
    }

    private static async Task<IResult> StopAsync(
        Guid productId,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        var result = await SaveAsync(dataSource, user, async (connection, transaction) =>
        {
            await using var stop = EndpointHelpers.Sql(connection, transaction, "select private.stop_counting(@org_id, @id)");
            stop.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("id", NpgsqlDbType.Uuid, productId);
            await stop.ExecuteNonQueryAsync(cancellationToken);
            return Results.NoContent();
        }, cancellationToken);
        return Published(result, realtime, orgId, [productId]);
    }

    private static async Task<IResult> UndoAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        var kind = await KindAsync(dataSource, orgId, id, cancellationToken);
        if (kind is null)
        {
            return EndpointHelpers.NotFound("That change was not found.");
        }

        // Someone who only takes deliveries in can put right what they typed, and nothing else.
        if (kind != "received" && !await permissions.HasPermissionAsync("inventory:adjust", cancellationToken))
        {
            return PermissionAuthorizationExtensions.PermissionDenied("inventory:adjust");
        }

        var result = await SaveAsync(dataSource, user, async (connection, transaction) =>
        {
            await using var undo = EndpointHelpers.Sql(connection, transaction, "select private.undo_stock_change(@org_id, @id)");
            undo.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("id", NpgsqlDbType.Uuid, id);
            await undo.ExecuteNonQueryAsync(cancellationToken);
            return Results.NoContent();
        }, cancellationToken);
        return Published(result, realtime, orgId, []);
    }

    private static async Task<IResult> SetBrandWarningAsync(
        [FromBody] LowStockWarningRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        if (request.LowStockAt is not { } number || number is < 0 or > MaxWarning)
        {
            return EndpointHelpers.Invalid("lowStockAt", "Type a number from 1 to 100,000, or 0 for no warning.");
        }

        if (request.LowStockDays is < 0 or > 365)
        {
            return EndpointHelpers.Invalid("lowStockDays", "Type a number of days from 1 to 365, or 0 for no warning.");
        }

        await using var command = dataSource.CreateCommand(
            "update public.organizations set low_stock_at = @number, low_stock_days = coalesce(@days, low_stock_days) where id = @org_id");
        command.Parameters
            .AddTyped("number", NpgsqlDbType.Integer, number)
            .AddTyped("days", NpgsqlDbType.Integer, request.LowStockDays)
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Remembers which size a barcode is on, when someone scans one that no product has.</summary>
    private static async Task<IResult> SetBarcodeAsync(
        Guid productId,
        [FromBody] StockBarcodeRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (ProductGroupRules.ReadBarcode(request.Barcode, out var problem) is not { } barcode)
        {
            return EndpointHelpers.Invalid(nameof(request.Barcode), problem ?? "Scan the barcode again.");
        }

        var orgId = tenant.FarmId.Value;
        var callerId = OrganizationAuthorization.CallerId(user);
        var result = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (connection, transaction) =>
            await ProductGroupWriter.SetBarcodeAsync(
                connection, transaction, orgId, productId, barcode, EndpointHelpers.TrimOrNull(request.Replaces), callerId, cancellationToken)
            ?? Results.Ok(new StockBarcodeResponse(barcode)), cancellationToken);
        if (EndpointHelpers.IsSuccess(result))
        {
            realtime.Publish(orgId, "stock.changed", new { productIds = new[] { productId } });
        }

        return result;
    }

    /// <summary>Null goes back to the brand's number. 0 is no warning for this size.</summary>
    private static async Task<IResult> SetSizeWarningAsync(
        Guid productId,
        [FromBody] LowStockWarningRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        const string WrongNumber = "Type a number from 1 to 100,000, or 0 for no warning.";
        if (request.LowStockAt is < 0 or > MaxLooseUnits)
        {
            return EndpointHelpers.Invalid("lowStockAt", WrongNumber);
        }

        await using var command = dataSource.CreateCommand($"""
            update public.products set low_stock_at = @number
            where id = @id and organization_id = @org_id and (loose_unit is not null or @number is null or @number <= {MaxWarning})
            """);
        command.Parameters
            .AddTyped("number", NpgsqlDbType.Integer, request.LowStockAt)
            .AddTyped("id", NpgsqlDbType.Uuid, productId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        if (await command.ExecuteNonQueryAsync(cancellationToken) > 0)
        {
            return Results.NoContent();
        }

        return await SizeExistsAsync(dataSource, tenant.FarmId.Value, productId, cancellationToken)
            ? EndpointHelpers.Invalid("lowStockAt", WrongNumber)
            : NoSuchSize();
    }

    // Small parts ------------------------------------------------------------------------------

    /// <summary>One count for the whole brand, so new stock always goes to its main place.</summary>
    internal const string PlaceSql =
        "(select f.id from public.facilities f where f.organization_id = @org_id and f.is_active order by f.is_primary desc, f.created_at limit 1)";

    /// <summary>
    /// Runs a stock function as this person. When an order it needs is changing at the same moment the
    /// database says so, nothing is saved, and it tries again.
    /// </summary>
    private static async Task<IResult> SaveAsync(
        NpgsqlDataSource dataSource,
        ClaimsPrincipal user,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var busy = false;
            var result = await EndpointHelpers.ExecuteAsCallerAsync(
                dataSource,
                OrganizationAuthorization.CallerId(user),
                async (connection, transaction) =>
                {
                    try
                    {
                        return await work(connection, transaction);
                    }
                    catch (PostgresException exception) when (
                        attempt < MaxAttempts
                        && exception.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
                    {
                        busy = true;
                        return Results.Conflict();
                    }
                    catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InvalidParameterValue)
                    {
                        return Results.Problem(
                            title: "Check this",
                            detail: PostgresProblems.AuthoredMessage(exception.MessageText),
                            statusCode: StatusCodes.Status400BadRequest);
                    }
                },
                cancellationToken);
            if (!busy)
            {
                return result;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(40 * attempt), cancellationToken);
        }
    }

    private static IResult Published(IResult result, IRealtimeEventService realtime, Guid orgId, IEnumerable<Guid> productIds)
    {
        if (EndpointHelpers.IsSuccess(result))
        {
            realtime.Publish(orgId, "stock.changed", new { productIds = productIds.Distinct().ToArray() });
        }

        return result;
    }

    private static IResult? CheckLines(int? count) =>
        count is >= 1 and <= MaxLines ? null : EndpointHelpers.Invalid("lines", $"Send 1 to {MaxLines} sizes at a time.");

    private const string HowManyCame = "Type how many came, from 1 to 1,000,000.";
    private const string HowManyCounted = "Type a number from 0 to 1,000,000.";

    /// <summary>
    /// A million is the most for packs, so a barcode scanned into a number field is caught. A loose size counts grams, so it
    /// may go further.
    /// </summary>
    /// <param name="field">The field to answer with. {0} is the line's place.</param>
    private static async Task<IResult?> TooManyPacksAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, IEnumerable<(Guid ProductId, int Units)> lines,
        [StringSyntax(StringSyntaxAttribute.CompositeFormat)] string field, string message, CancellationToken cancellationToken)
    {
        var big = lines.Select((line, place) => (line.ProductId, line.Units, Place: place)).Where(l => l.Units > MaxUnits).ToArray();
        if (big.Length == 0)
        {
            return null;
        }

        var loose = new HashSet<Guid>();
        await using var read = EndpointHelpers.Sql(connection, transaction,
            "select id from public.products where organization_id = @org_id and id = any(@ids) and loose_unit is not null");
        read.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, big.Select(l => l.ProductId).ToArray());
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            loose.Add(reader.GetGuid(0));
        }

        var errors = big.Where(l => !loose.Contains(l.ProductId))
            .ToDictionary(l => string.Format(CultureInfo.InvariantCulture, field, l.Place), _ => new[] { message });
        return errors.Count == 0 ? null : Results.ValidationProblem(errors);
    }

    private static void CheckNote(string? note, Dictionary<string, string[]> errors)
    {
        if (EndpointHelpers.TrimOrNull(note) is { Length: > 500 })
        {
            errors["note"] = ["Keep the note to 500 characters."];
        }
    }

    private static IResult NoSuchSize() => EndpointHelpers.NotFound("That size was not found.");

    private static async Task<bool> SizeExistsAsync(NpgsqlDataSource dataSource, Guid orgId, Guid productId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("select exists (select 1 from public.products where id = @id and organization_id = @org_id)");
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, productId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<string?> KindAsync(NpgsqlDataSource dataSource, Guid orgId, Guid changeId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("select kind from public.stock_changes where id = @id and organization_id = @org_id");
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, changeId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<DateOnly> TodayAsync(NpgsqlDataSource dataSource, Guid orgId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("select private.brand_today(@org_id)");
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return (DateOnly)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>A supplier by id, or by name: a name that isn't known yet becomes a new supplier.</summary>
    private static async Task<(Guid? Id, IResult? Error)> SupplierAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid? supplierId, string? supplierName, CancellationToken cancellationToken)
    {
        if (supplierId is { } id)
        {
            await using var check = EndpointHelpers.Sql(connection, transaction,
                "select exists (select 1 from public.suppliers where id = @id and organization_id = @org_id)");
            check.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            return await check.ExecuteScalarAsync(cancellationToken) is true
                ? (id, null)
                : (null, EndpointHelpers.Invalid("supplierId", "That supplier was not found."));
        }

        if (EndpointHelpers.TrimOrNull(supplierName) is not { } name)
        {
            return (null, null);
        }

        await using var save = EndpointHelpers.Sql(connection, transaction, """
            insert into public.suppliers (organization_id, name, category) values (@org_id, @name, 'general')
            on conflict (organization_id, lower((name)::text)) do update set is_active = true
            returning id
            """);
        save.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("name", NpgsqlDbType.Varchar, name);
        return ((Guid)(await save.ExecuteScalarAsync(cancellationToken))!, null);
    }
}

/// <param name="Name">The product and its size, e.g. "Forest honey, 500 g".</param>
/// <param name="Label">Only the size, e.g. "500 g". Null when the product has one size.</param>
/// <param name="CountsStock">When false every number is 0 and means nothing: say "Not counted", never 0.</param>
/// <param name="MarkedSoldOut">Someone switched it to sold out by hand, whatever the count says.</param>
/// <param name="InHand">What's on the shelf: ForOrders, ToSell and Expired together.</param>
/// <param name="ToSell">What shoppers can still buy.</param>
/// <param name="HeldBack">How many of ToSell only the counter may sell, while the count is shared with Shopify.</param>
/// <param name="Short">What open orders still wait for.</param>
/// <param name="NextExpiry">The earliest expiry date of what's in hand. In the past when some has expired.</param>
/// <param name="LowStockAt">This size's own warning number. Null uses the brand's, 0 is no warning.</param>
/// <param name="DaysLeft">How many days it lasts at the speed it sells. Only when that's within the brand's days.</param>
/// <param name="Coming">Ordered from a supplier and not here yet.</param>
/// <param name="BeingMade">Asked for from the brand's own kitchen and not ready yet.</param>
/// <param name="LooseUnit">g or ml when it's sold loose: every number here is then in that unit. Null when it's packs.</param>
public sealed record StockSize(
    Guid ProductId,
    string Name,
    string? Label,
    string Sku,
    string? Barcode,
    bool CountsStock,
    bool MarkedSoldOut,
    int InHand,
    int ForOrders,
    int ToSell,
    int Expired,
    int Short,
    DateOnly? NextExpiry,
    int? LowStockAt,
    bool IsLow,
    bool IsSoldOut,
    bool IsExpiring,
    bool IsShared,
    int HeldBack,
    int? DaysLeft,
    int Coming,
    int BeingMade,
    string? LooseUnit);

public sealed record StockProduct(Guid Id, string Name, string? ImageUrl, IReadOnlyList<Guid> CategoryIds, List<StockSize> Sizes);

public sealed record StockCategory(Guid Id, string Name);

/// <summary>How many sizes, whatever is searched for.</summary>
public sealed record StockCounts(int All, int Counted, int Low, int SoldOut, int Expiring, int NotCounted);

/// <param name="Items">A product is here twice when its sizes aren't next to each other on a list that starts with the most urgent.</param>
/// <param name="Total">How many products match, or sizes on a list that starts with the most urgent, for the pages.</param>
/// <param name="LowStockAt">The brand's warning number. 0 is no warning.</param>
/// <param name="LowStockDays">Also warns when a size lasts this many days or fewer. 0 is no warning.</param>
/// <param name="Categories">The ones with something on this list, whatever is searched for.</param>
/// <param name="SellsOnShopify">A Shopify store is connected that doesn't know this count, so the page says so.</param>
/// <param name="OpenOrders">How many restock orders are on their way.</param>
public sealed record StockListResponse(
    IReadOnlyList<StockProduct> Items, int Total, int Page, int PageSize, StockCounts Counts, int LowStockAt, int LowStockDays,
    IReadOnlyList<StockCategory> Categories, bool SellsOnShopify, int OpenOrders);

public sealed record StockLeft(Guid ProductId, int ToSell);

public sealed record StockSupplier(Guid Id, string Name);

/// <param name="Units">How many came in with it.</param>
/// <param name="Free">In hand and not kept for an order.</param>
/// <param name="UnitCost">For one pack, or for a kg or litre of a loose size. Null when nobody typed one.</param>
/// <param name="Kind">received, or how else it appeared, e.g. counted or packed.</param>
public sealed record StockDelivery(
    Guid Id,
    int InHand,
    int Free,
    DateOnly? BestBy,
    bool IsExpired,
    decimal? UnitCost,
    Guid ChangeId,
    string Kind,
    DateOnly? ReceivedOn,
    string? Supplier,
    string? BillNumber,
    DateTimeOffset AddedAt,
    int Units,
    bool CanUndo);

/// <param name="Kept">What the order holds of this size.</param>
/// <param name="Short">What it still waits for.</param>
public sealed record StockOrder(Guid Id, string OrderNumber, string Status, int Kept, int Short);

/// <param name="Supplier">Who it comes from. Null when it's made here, or when nobody has said.</param>
public sealed record StockSizeResponse(
    StockSize Size,
    Guid GroupId,
    string GroupName,
    string? ImageUrl,
    int BrandLowStockAt,
    int BrandLowStockDays,
    bool MadeHere,
    StockSupplier? Supplier,
    IReadOnlyList<StockDelivery> Deliveries,
    IReadOnlyList<StockOrder> Orders);

/// <param name="Kind">
/// received, counted, damaged, expired, given_away, used, came_back, other, found (packed anyway), stopped,
/// shopify (its number changed there, and ours followed), packed (a loose item went into packs), sent (left with an order), brought_back (a driver returned with it) or undone.
/// </param>
/// <param name="UndoneKind">For an undone line, what was undone.</param>
/// <param name="InHand">The total right after it.</param>
/// <param name="Sizes">How many sizes the same change touched. Undo takes back all of them.</param>
/// <param name="Channel">Where its order came from, such as shopify or app.</param>
/// <param name="OtherSize">For packed, the size on the other side: the pack on a loose item's line, the loose item on a pack's.</param>
/// <param name="OtherUnits">How many of it went in or out, never below zero.</param>
public sealed record StockHistoryLine(
    long Entry,
    DateTimeOffset At,
    string Kind,
    string? UndoneKind,
    int Units,
    int InHand,
    string? Person,
    string? Note,
    string? Supplier,
    string? BillNumber,
    Guid? OrderId,
    string? OrderNumber,
    Guid? ChangeId,
    int Sizes,
    bool Undone,
    bool CanUndo,
    string? Channel,
    string? OtherSize,
    int? OtherUnits);

public sealed record StockHistoryResponse(IReadOnlyList<StockHistoryLine> Items, bool More);

/// <param name="UnitCost">For one pack, or for a kg or litre of a loose size.</param>
/// <param name="BestBy">One line for each expiry date: the same size can be on two lines.</param>
public sealed record ReceiveStockLine(Guid ProductId, int Units, decimal? UnitCost = null, DateOnly? BestBy = null);

/// <param name="SupplierName">A new supplier only needs a name. Ignored when SupplierId is sent.</param>
/// <param name="RestockOrderId">The order it came for. Other sizes can be in the same delivery.</param>
/// <param name="KeepWaiting">When less came than was ordered: true if the rest is still coming, false if it isn't.</param>
public sealed record ReceiveStockRequest(
    List<ReceiveStockLine>? Lines,
    Guid? SupplierId = null,
    string? SupplierName = null,
    DateOnly? ReceivedOn = null,
    string? BillNumber = null,
    string? Note = null,
    Guid? RestockOrderId = null,
    bool KeepWaiting = false);

/// <param name="Expected">What the person saw as in hand. Null for a size that wasn't counted yet.</param>
public sealed record CountStockLine(Guid ProductId, int Counted, int? Expected = null);

public sealed record CountStockRequest(List<CountStockLine>? Lines, string? Note = null);

/// <param name="Kind">damaged, expired, given_away, used, came_back or other.</param>
/// <param name="Units">How many to add, or below zero to take away.</param>
/// <param name="StockId">Which delivery. Null takes from the one that expires first.</param>
public sealed record ChangeStockRequest(string? Kind, int Units, string? Note = null, Guid? StockId = null);

/// <param name="Units">Packs, grams and millilitres added together, so it only says something for lines of one kind.</param>
public sealed record StockChangeResponse(Guid ChangeId, long Units, int Sizes);

public sealed record StockMoved(Guid ProductId, int? InHand);

/// <param name="Replaces">The barcode the person saw on the size. Null when it had none.</param>
public sealed record StockBarcodeRequest(string? Barcode, string? Replaces);

public sealed record StockBarcodeResponse(string Barcode);

/// <param name="LowStockDays">Only for the whole brand. Null leaves it as it is.</param>
public sealed record LowStockWarningRequest(int? LowStockAt, int? LowStockDays = null);
