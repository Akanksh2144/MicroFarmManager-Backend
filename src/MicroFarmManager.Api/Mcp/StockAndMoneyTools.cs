using System.ComponentModel;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Security;
using ModelContextProtocol.Server;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Mcp;

[McpServerToolType]
public sealed class StockTools(McpFarm farm)
{
    public static readonly string[] InventoryKinds = ["all", "seeds", "supplies"];

    public sealed record SeedStock(string Crop, decimal AvailableGrams, decimal? ReorderPointGrams, bool Low, string? Lots, DateOnly? EarliestExpiry);

    public sealed record SupplyStock(string Name, string Category, string Unit, decimal Available, decimal? ReorderPoint, decimal? ReorderQuantity, bool Low);

    public sealed record Inventory(IReadOnlyList<SeedStock>? Seeds, IReadOnlyList<SupplyStock>? Supplies);

    public sealed record PackagedLot(string Lot, string Status, int OnHand, int Reserved, int Available, DateOnly? PackDate, DateOnly? BestBy, string Facility);

    /// <param name="Unit">packs, or g or ml for a product sold loose.</param>
    public sealed record PackagedProduct(string Product, string Unit, int Available, int OnHand, IReadOnlyList<PackagedLot> Lots);

    public sealed record PackagedStockList(int Count, bool Truncated, IReadOnlyList<PackagedProduct> Products);

    private const int MaxPackagedLots = 500;

    [McpServerTool(Name = "list_inventory", Title = "Inventory", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Seed stock per crop variety (grams available across active lots) and supplies such as soil, trays and packaging, each flagged when at or below its reorder point.")]
    public async Task<Inventory> ListInventory(
        [Description("all (default), seeds or supplies.")] string? kind = null,
        [Description("Only items at or below their reorder point. Default false.")] bool lowStockOnly = false,
        CancellationToken cancellationToken = default)
    {
        await farm.RequireAsync("inventory", ReadAccess.Inventory, cancellationToken);
        var which = McpArgs.OneOf(kind, "kind", InventoryKinds) ?? "all";

        List<SeedStock>? seeds = null;
        if (which is "all" or "seeds")
        {
            seeds = await farm.QueryAsync(
                $"""
                select c.name, coalesce(sum(ib.quantity_available), 0), c.reorder_point_grams,
                       string_agg(distinct sl.lot_number, ', '), min(sl.expires_at)
                from public.seed_lots sl
                join public.crops c on c.id = sl.crop_id
                left join public.inventory_balances ib
                       on ib.seed_lot_id = sl.id and ib.organization_id = sl.organization_id and {McpFarm.InScope("ib.facility_id")}
                where sl.organization_id = @org and sl.status = 'active'
                group by c.id, c.name, c.reorder_point_grams
                order by 1
                limit 500
                """,
                _ => { },
                r =>
                {
                    var available = r.GetDecimal(1);
                    var reorder = r.Dec(2);
                    return new SeedStock(r.GetString(0), available, reorder, reorder is { } point && available <= point, r.Str(3), r.Day(4));
                },
                cancellationToken);
            if (lowStockOnly)
            {
                seeds = seeds.Where(s => s.Low).ToList();
            }
        }

        List<SupplyStock>? supplies = null;
        if (which is "all" or "supplies")
        {
            supplies = await farm.QueryAsync(
                $"""
                select ci.name, ci.category::text, ci.base_unit, coalesce(sum(ib.quantity_available), 0),
                       ci.reorder_point, ci.reorder_quantity
                from public.consumable_items ci
                left join public.inventory_balances ib
                       on ib.consumable_item_id = ci.id and ib.organization_id = ci.organization_id and {McpFarm.InScope("ib.facility_id")}
                where ci.organization_id = @org and ci.is_active
                group by ci.id
                order by ci.category, ci.name
                limit 500
                """,
                _ => { },
                r =>
                {
                    var available = r.GetDecimal(3);
                    var reorder = r.Dec(4);
                    return new SupplyStock(r.GetString(0), r.GetString(1), r.GetString(2), available, reorder, r.Dec(5), reorder is { } point && available <= point);
                },
                cancellationToken);
            if (lowStockOnly)
            {
                supplies = supplies.Where(s => s.Low).ToList();
            }
        }

        return new Inventory(seeds, supplies);
    }

    [McpServerTool(Name = "packaged_stock", Title = "Packaged stock", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Packed product ready to sell, per product and lot: units on hand, reserved for orders and available, with pack and best-by dates. Unit says what the numbers count: packs, or g or ml for a product sold loose.")]
    public async Task<PackagedStockList> PackagedStock(
        [Description("Only products whose name contains this text.")] string? product = null,
        [Description("Include depleted, expired, quarantined and recalled lots. Default false.")] bool includeEmpty = false,
        CancellationToken cancellationToken = default)
    {
        await farm.RequireAsync("packaged stock", ReadAccess.PackagedStock, cancellationToken);
        var lots = await farm.QueryAsync(
            $"""
            select p.name, ps.package_lot_number, ps.status::text, ps.units_on_hand, ps.units_reserved, ps.units_available,
                   ps.pack_date, ps.best_by_date, f.name,
                   (sum(ps.units_available) over (partition by p.name))::int, (sum(ps.units_on_hand) over (partition by p.name))::int,
                   coalesce(p.loose_unit, 'packs')
            from public.packaged_stock ps
            join public.products p on p.id = ps.product_id and p.organization_id = ps.organization_id
            join public.facilities f on f.id = ps.facility_id
            where ps.organization_id = @org
              and {McpFarm.InScope("ps.facility_id")}
              and (@empty or (ps.units_on_hand > 0 and ps.status in ('available', 'allocated')))
              and (@product::text is null or p.name ilike @product::text)
            order by p.name, ps.best_by_date nulls last
            limit @take
            """,
            p =>
            {
                p.AddWithValue("take", NpgsqlDbType.Integer, MaxPackagedLots + 1);
                p.AddWithValue("empty", NpgsqlDbType.Boolean, includeEmpty);
                p.AddWithValue("product", NpgsqlDbType.Text, (object?)McpArgs.Like(product) ?? DBNull.Value);
            },
            r => (Product: r.GetString(0), Unit: r.GetString(11), Available: r.GetInt32(9), OnHand: r.GetInt32(10), Lot: new PackagedLot(
                r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.Day(6), r.Day(7), r.GetString(8))),
            cancellationToken);

        var truncated = lots.Count > MaxPackagedLots;
        var shown = lots.Take(MaxPackagedLots).ToList();

        // A product the cap cuts off part-way through its lots is left for a narrower query, unless it's the only one.
        if (truncated && lots[MaxPackagedLots].Product == shown[^1].Product && shown[0].Product != shown[^1].Product)
        {
            var cut = shown[^1].Product;
            shown.RemoveAll(l => l.Product == cut);
        }

        var products = shown
            .GroupBy(l => l.Product)
            .Select(g => new PackagedProduct(g.Key, g.First().Unit, g.First().Available, g.First().OnHand, g.Select(l => l.Lot).ToList()))
            .ToList();
        return new PackagedStockList(products.Count, truncated, products);
    }
}

[McpServerToolType]
public sealed class MoneyTools(McpFarm farm)
{
    public sealed record CurrencyTotals(
        string Currency,
        int Orders,
        decimal Revenue,
        decimal Tax,
        decimal Discounts,
        decimal AverageOrder,
        decimal Paid,
        decimal Unpaid,
        decimal Refunded);

    /// <param name="Unit">packs, kg or litres for a product. Null for a customer, whose orders are counted.</param>
    public sealed record Ranked(string Name, string Currency, decimal Quantity, decimal Revenue, string? Unit = null);

    public sealed record SalesSummary(
        DateOnly From,
        DateOnly To,
        IReadOnlyList<CurrencyTotals> Totals,
        IReadOnlyList<Ranked> TopProducts,
        IReadOnlyList<Ranked> TopCustomers);

    public sealed record UnpaidOrder(
        string Number,
        string? Customer,
        string? CustomerPhone,
        string Status,
        string Payment,
        DateOnly OrderDate,
        DateOnly? DeliveryDate,
        string Currency,
        decimal Total,
        decimal Paid,
        decimal Due);

    public sealed record UnpaidOrders(int Count, IReadOnlyList<CurrencyAmount> Outstanding, bool Truncated, IReadOnlyList<UnpaidOrder> Orders);

    public sealed record CurrencyAmount(string Currency, int Orders, decimal Total);

    public sealed record OpenLink(
        string Order,
        string? Customer,
        string Provider,
        string Kind,
        string Status,
        string Currency,
        decimal Amount,
        decimal AmountPaid,
        string Url,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ExpiresAt);

    public sealed record OpenLinks(int Count, bool Truncated, IReadOnlyList<OpenLink> Links);

    [McpServerTool(Name = "sales_summary", Title = "Sales summary", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Sales for a period by order date (drafts and cancelled orders excluded): order count, revenue, tax, discounts, average order, paid vs unpaid, money refunded on those orders, and the top 10 products and customers by revenue. Refunds and returned items are already taken off revenue, tax, the average and the top 10. Defaults to the last 30 days.")]
    public async Task<SalesSummary> GetSalesSummary(
        [Description("First order date, yyyy-MM-dd. Defaults to 29 days ago.")] string? from = null,
        [Description("Last order date, yyyy-MM-dd. Defaults to today.")] string? to = null,
        CancellationToken cancellationToken = default)
    {
        await farm.RequireAsync("sales reports", ReadAccess.Reports, cancellationToken);
        var today = await farm.TodayAsync(cancellationToken);
        var (start, end) = McpArgs.Range(from, to, today.AddDays(-29), today);
        void Bind(Npgsql.NpgsqlParameterCollection p)
        {
            p.AddWithValue("from", NpgsqlDbType.Date, start);
            p.AddWithValue("to", NpgsqlDbType.Date, end);
        }

        var sold = $"""
            o.organization_id = @org
              and {McpFarm.InScope("o.facility_id")}
              and o.status not in ('draft', 'cancelled')
              and o.order_date between @from and @to
            """;

        var totals = await farm.QueryAsync(
            $"""
            select o.currency, count(*)::int, sum(o.total_amount - o.reduced_amount), sum(o.tax_amount - returned.tax), sum(o.discount_amount),
                   coalesce(sum(o.total_amount - o.reduced_amount) filter (where o.payment_status in ('paid', 'refunded')), 0),
                   sum(o.refunded_amount)
            from public.sales_orders o
            cross join lateral (
                -- What came off before the order was sent isn't in its tax any more.
                select coalesce(sum(i.tax_amount), 0) as tax
                from public.sales_order_lines l
                join public.order_refund_items i on i.sales_order_line_id = l.id and i.organization_id = l.organization_id
                join public.order_refunds r on r.id = i.refund_id and r.organization_id = i.organization_id and r.undone_at is null
                where l.sales_order_id = o.id and l.organization_id = o.organization_id and l.refunded_quantity > 0
                  and (i.came_back is not null or i.line_kind = 'delivery_fee')
            ) returned
            where {sold}
            group by o.currency
            order by 3 desc
            """,
            Bind,
            r =>
            {
                var orders = r.GetInt32(1);
                var revenue = r.GetDecimal(2);
                var paid = r.GetDecimal(5);
                return new CurrencyTotals(
                    r.GetString(0), orders, revenue, r.GetDecimal(3), r.GetDecimal(4),
                    orders == 0 ? 0 : Math.Round(revenue / orders, 2), paid, revenue - paid, r.GetDecimal(6));
            },
            cancellationToken);

        var products = await farm.QueryAsync(
            $"""
            select l.product_name, o.currency,
                   case when l.unit is null then sum(l.quantity_ordered - l.refunded_quantity)
                        else sum(l.quantity_ordered - l.refunded_quantity) / 1000.0 end,
                   sum(round(l.line_total * (l.quantity_ordered - l.refunded_quantity) / l.quantity_ordered, 2)),
                   case l.unit when 'g' then 'kg' when 'ml' then 'litres' else 'packs' end
            from public.sales_order_lines l
            join public.sales_orders o on o.id = l.sales_order_id and o.organization_id = l.organization_id
            where {sold} and l.line_kind = 'product'
            group by l.product_name, o.currency, l.unit
            having sum(l.quantity_ordered - l.refunded_quantity) > 0
            order by 4 desc
            limit 10
            """,
            Bind,
            r => new Ranked(r.GetString(0), r.GetString(1), r.GetDecimal(2), r.GetDecimal(3), r.GetString(4)),
            cancellationToken);

        var customers = await farm.QueryAsync(
            $"""
            select coalesce(c.name, o.delivery_recipient_name, 'Walk-in'), o.currency, count(*), sum(o.total_amount - o.reduced_amount)
            from public.sales_orders o
            left join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            where {sold}
            group by 1, o.currency
            order by 4 desc
            limit 10
            """,
            Bind,
            r => new Ranked(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetDecimal(3)),
            cancellationToken);

        return new SalesSummary(start, end, totals, products, customers);
    }

    [McpServerTool(Name = "unpaid_orders", Title = "Unpaid orders", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Orders not yet fully paid (drafts and cancelled excluded), oldest delivery first, with the customer's phone, what the order is worth, what was paid so far (payment links plus cash, UPI or card taken by hand) and what is still due; plus the total outstanding. All of it is after refunds.")]
    public async Task<UnpaidOrders> ListUnpaidOrders(
        [Description("At most this many orders (1-200, default 50).")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        await farm.RequireAsync("orders", ReadAccess.Orders, cancellationToken);
        var take = McpArgs.Limit(limit);
        var unpaid = $"""
            o.organization_id = @org
              and {McpFarm.InScope("o.facility_id")}
              and o.status not in ('draft', 'cancelled')
              and o.payment_status in ('pending', 'partially_paid')
            """;

        var outstanding = await farm.QueryAsync(
            $"""
            select o.currency, count(*)::int, sum(greatest({OrderPayments.DueSql("o")}, 0))
            from public.sales_orders o
            where {unpaid}
            group by o.currency
            order by 3 desc
            """,
            _ => { },
            r => new CurrencyAmount(r.GetString(0), r.GetInt32(1), r.GetDecimal(2)),
            cancellationToken);

        var rows = await farm.QueryAsync(
            $"""
            select upper(o.order_number), coalesce(c.name, o.delivery_recipient_name), coalesce(c.phone, o.delivery_phone),
                   o.status::text, o.payment_status::text, o.order_date, o.target_delivery_date, o.currency,
                   o.total_amount - o.reduced_amount, greatest({OrderPayments.PaidSql("o")} - o.refunded_amount, 0),
                   greatest({OrderPayments.DueSql("o")}, 0)
            from public.sales_orders o
            left join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            where {unpaid}
            order by o.target_delivery_date nulls last, o.order_date, o.created_at
            limit @take
            """,
            p => p.AddWithValue("take", NpgsqlDbType.Integer, take + 1),
            r => new UnpaidOrder(
                r.GetString(0), r.Str(1), r.Str(2), r.GetString(3), r.GetString(4), r.GetFieldValue<DateOnly>(5), r.Day(6),
                r.GetString(7), r.GetDecimal(8), r.GetDecimal(9), r.GetDecimal(10)),
            cancellationToken);

        return new UnpaidOrders(outstanding.Sum(o => o.Orders), outstanding, rows.Count > take, rows.Take(take).ToList());
    }

    [McpServerTool(Name = "open_payment_links", Title = "Open payment links", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Razorpay and Stripe payment links and checkouts still waiting for payment, newest first, with the order, customer, amount and link.")]
    public async Task<OpenLinks> OpenPaymentLinks(
        [Description("At most this many links (1-200, default 50).")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        await farm.RequireAsync("orders", ReadAccess.Orders, cancellationToken);
        var take = McpArgs.Limit(limit);
        var rows = await farm.QueryAsync(
            $"""
            select upper(o.order_number), coalesce(c.name, o.delivery_recipient_name), pl.provider, pl.kind, pl.status, pl.currency,
                   pl.amount, pl.amount_paid, pl.short_url, pl.created_at, pl.expires_at
            from public.payment_links pl
            join public.sales_orders o on o.id = pl.sales_order_id and o.organization_id = pl.organization_id
            left join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            where pl.organization_id = @org
              and {McpFarm.InScope("o.facility_id")}
              and pl.status in ('created', 'partially_paid')
              and (pl.expires_at is null or pl.expires_at > now())
            order by pl.created_at desc
            limit @take
            """,
            p => p.AddWithValue("take", NpgsqlDbType.Integer, take + 1),
            r => new OpenLink(
                r.GetString(0), r.Str(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                r.GetDecimal(6), r.GetDecimal(7), r.GetString(8), r.GetFieldValue<DateTimeOffset>(9), r.Time(10)),
            cancellationToken);

        return new OpenLinks(Math.Min(rows.Count, take), rows.Count > take, rows.Take(take).ToList());
    }
}
