using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Orders;

/// <summary>A brand and what we charge it. Everything here follows the brand's own clock.</summary>
/// <param name="AgreedAt">When its owner agreed. Null until then, and nothing counts.</param>
/// <param name="StartsOn">The first day that counts. Null until the first paid order after that.</param>
/// <param name="StartChosen">Our team chose that day.</param>
/// <param name="Price">What holds this month, or what the owner is asked to agree to.</param>
/// <param name="Next">A price that starts in a later month.</param>
/// <param name="LastClosed">The last month that's over and worked out.</param>
/// <param name="Carried">Refunds that month couldn't take off, as zero or less.</param>
/// <param name="StopsOn">The first day that doesn't count, now or later. Null when nothing stops.</param>
/// <param name="ResumesOn">The first day that counts again. Null while nobody chose one.</param>
/// <param name="DaysOff">How many days of this month don't count.</param>
/// <param name="NeedsBill">A month that's over has something to bill, and no bill yet.</param>
internal sealed record FeeBrand(
    Guid OrganizationId,
    string Name,
    DateOnly Today,
    DateTimeOffset? AgreedAt,
    string? AgreedName,
    FeePrice? Agreed,
    DateOnly? StartsOn,
    bool StartChosen,
    FeePrice Price,
    DateOnly? PriceSince,
    FeePrice? Next,
    DateOnly? NextFrom,
    DateOnly? LastClosed,
    decimal Carried,
    DateOnly? StopsOn,
    DateOnly? ResumesOn,
    int DaysOff,
    bool NeedsBill)
{
    public DateOnly Month => FeeMath.FirstOf(Today);

    public bool HasStarted => StartsOn <= Today;

    /// <summary>Nothing it sells today counts.</summary>
    public bool IsStopped => StopsOn <= Today;
}

/// <summary>What a brand sold online in a month that isn't over.</summary>
/// <param name="ByHand">What staff typed in themselves or brought in with a file. It doesn't count.</param>
internal sealed record FeeSales(int Orders, decimal Sold, decimal Returned, decimal ByHand)
{
    public static readonly FeeSales None = new(0, 0m, 0m, 0m);
}

/// <summary>A month that's over, as it was worked out.</summary>
/// <param name="DaysOff">How many of its days didn't count.</param>
internal sealed record FeeMonth(DateOnly Month, DateOnly From, FeePrice Price, int Orders, FeeSum Sum, DateTimeOffset ClosedAt, int DaysOff);

/// <summary>
/// Counts what each brand sold online and works out what it pays us. An order counts when it's delivered, or some days after it
/// was sent if nobody marked it. We keep how much of it each month had, and a month gets what the order is worth now less that.
/// So a refund, a step taken back or a delivery we hear of late is put right once, in the month we work out next.
/// </summary>
internal static class PlatformFees
{
    /// <summary>An order nobody marked delivered counts this many days after it was sent.</summary>
    public const int DaysUntilDelivered = 15;

    /// <summary>Where a customer buys through us. Anywhere else doesn't count.</summary>
    public const string Online = "'app', 'shiso', 'web_store', 'whatsapp', 'instagram'";

    /// <summary>The brand found these customers itself.</summary>
    public const string ByHand = "'staff', 'spreadsheet'";

    /// <summary>Who we charge, for an organization aliased <c>o</c>: brands that sell in rupees. Farms have plans of their own.</summary>
    public const string IsOfferedSql = $"(btrim(o.currency) = 'INR' and {BillMonths.IsBrandSql})";

    /// <summary>What's left of a line <c>l</c> after refunds, before and with tax. The same sums as <see cref="OrderAmounts.Line"/>.</summary>
    private const string LeftSql = """
        (select case when l.price_includes_tax then s.whole - round(s.whole * l.tax_rate_percent / (100 + l.tax_rate_percent), 2) else s.whole end as subtotal,
                case when l.price_includes_tax then s.whole else round(s.exact * (1 + l.tax_rate_percent / 100), 2) end as total
         from (select e.exact, round(e.exact, 2) as whole
               from (select (l.quantity_ordered - l.refunded_quantity) * l.unit_price * (1 - l.discount_percent / 100) as exact) e) s)
        """;

    /// <summary>How many days don't count from one day until another, for an organization.</summary>
    private static string DaysOffSql(string organization, string from, string until) => $"""
        coalesce((select sum(greatest(least(coalesce(k.resumes_on, {until}), {until}) - greatest(k.stops_on, {from}), 0))
                  from public.platform_fee_breaks k where k.organization_id = {organization}), 0)::integer
        """;

    /// <summary>A moment is on a day that doesn't count.</summary>
    private static string IsOffSql(string organization, string moment, string timezone) => $"""
        exists (select 1 from public.platform_fee_breaks k
                where k.organization_id = {organization} and {moment} >= k.stops_on::timestamp at time zone {timezone}
                  and (k.resumes_on is null or {moment} < k.resumes_on::timestamp at time zone {timezone}))
        """;

    private const string Plans = """
        (select 'card' as source, p.id, p.organization_id, p.sales_order_id, p.paid_amount, p.boxes_total from public.customer_subscription_purchases p
         union all
         select 'branded', p.id, p.organization_id, p.sales_order_id, p.paid_amount, p.boxes_total from public.branded_subscription_purchases p)
        """;

    /// <summary>
    /// What a month adds for each order of each brand, as <c>counted</c>: <c>sold</c> and <c>returned</c>, less what months before had.
    /// <c>by_hand</c> has the orders that staff added in the same days. Takes <c>@orgs</c> and <c>@months</c>, one month for each brand.
    /// </summary>
    private static readonly string CountSql = $"""
        with brand as (
            select a.organization_id as org_id, o.timezone,
                   a.starts_on::timestamp at time zone o.timezone as starts_at,
                   greatest(b.month, a.starts_on)::timestamp at time zone o.timezone as from_at,
                   (b.month + interval '1 month') at time zone o.timezone as until_at,
                   -- What changed about older orders since the last month was worked out. An hour earlier, for changes that were being saved then.
                   (select max(m.closed_at) from public.platform_fee_months m where m.organization_id = a.organization_id) - interval '1 hour' as since_at
            from unnest(@orgs, @months) as b(org_id, month)
            join public.platform_fee_accounts a on a.organization_id = b.org_id
            join public.organizations o on o.id = a.organization_id
            where a.starts_on is not null
        ), pick as (
            select b.org_id, so.id from brand b
            join public.sales_orders so on so.organization_id = b.org_id and so.delivered_at >= b.from_at and so.delivered_at < b.until_at
            union
            select b.org_id, so.id from brand b
            join public.sales_orders so on so.organization_id = b.org_id and so.status = 'out_for_delivery'
                and so.delivery_started_at >= b.from_at - interval '{DaysUntilDelivered} days'
                and so.delivery_started_at < least(b.until_at, now()) - interval '{DaysUntilDelivered} days'
            union
            select b.org_id, so.id from brand b
            join public.sales_orders so on so.organization_id = b.org_id and so.updated_at >= b.since_at
            union
            -- Money back for a subscription is money back for its boxes.
            select b.org_id, box.id from brand b
            join public.sales_orders sale on sale.organization_id = b.org_id and sale.updated_at >= b.since_at
            join {Plans} plan on plan.sales_order_id = sale.id and plan.organization_id = sale.organization_id
            join public.sales_orders box on box.organization_id = plan.organization_id and box.subscription_delivery_source = plan.source
                and box.subscription_delivery_purchase_id = plan.id
        ), bought as (
            select b.org_id, b.timezone, b.starts_at, b.from_at, b.until_at, so.id, so.total_amount, so.reduced_amount,
                   -- A box counts for where its subscription was bought.
                   case when so.subscription_delivery_purchase_id is null then so.channel else coalesce(sale.channel, 'staff') end as channel,
                   case when so.status = 'delivered' then so.delivered_at
                        when so.status = 'out_for_delivery' and so.delivery_started_at <= now() - interval '{DaysUntilDelivered} days'
                        then so.delivery_started_at + interval '{DaysUntilDelivered} days' end as counted_at,
                   so.subscription_delivery_purchase_id is not null as is_box, so.subscription_delivery_number as box_number,
                   plan.boxes_total, plan.paid_amount, sale.id as sale_id, sale.total_amount as sale_total, sale.refunded_amount as sale_refunded
            from pick
            join brand b on b.org_id = pick.org_id
            join public.sales_orders so on so.id = pick.id and so.organization_id = pick.org_id
            left join {Plans} plan on plan.source = so.subscription_delivery_source and plan.id = so.subscription_delivery_purchase_id
                and plan.organization_id = so.organization_id
            left join public.sales_orders sale on sale.id = plan.sales_order_id and sale.organization_id = plan.organization_id
        ), worth as (
            select b.org_id, b.id, b.channel, b.from_at, b.until_at, b.counted_at,
                   b.counted_at >= b.starts_at and not {IsOffSql("b.org_id", "b.counted_at", "b.timezone")} as is_on,
                   round(coalesce(case when b.is_box then box.gross else items.sold * least(1, b.total_amount / nullif(items.all_sold, 0)) end, 0), 2) as gross,
                   round(coalesce(case when b.is_box then box.net
                                       else items.still * least(1, greatest(b.total_amount - b.reduced_amount, 0) / nullif(items.all_still, 0)) end, 0), 2) as net
            from bought b
            -- The items before tax, and everything the customer was charged for. What the order is worth less than that is spread over all of it.
            left join lateral (
                select sum(l.line_subtotal) filter (where l.is_item) as sold, sum(l.line_total) as all_sold,
                       sum(l.still_subtotal) filter (where l.is_item) as still, sum(l.still_total) as all_still
                from (select l.line_subtotal, l.line_total, still.subtotal as still_subtotal, still.total as still_total,
                             -- A subscription in a basket counts box by box, when each is delivered.
                             l.line_kind = 'product' and (l.product_id is not null or not exists (
                                 select 1 from {Plans} plan where plan.sales_order_id = b.id and plan.organization_id = b.org_id)) as is_item
                      from public.sales_order_lines l
                      cross join lateral {LeftSql} still
                      where l.sales_order_id = b.id and l.organization_id = b.org_id) l
            ) items on not b.is_box
            -- A box is its share of what was paid, before tax. Money back comes off the boxes that are still to come first.
            left join lateral (
                select upto - before as gross, least(upto, kept) - least(before, kept) as net
                from (select round(p.paid * least(b.box_number, b.boxes_total) / b.boxes_total, 2) as upto,
                             round(p.paid * least(b.box_number - 1, b.boxes_total) / b.boxes_total, 2) as before,
                             round(p.paid * greatest(1 - coalesce(b.sale_refunded / nullif(b.sale_total, 0), 0), 0), 2) as kept
                      from (select round(b.paid_amount * coalesce((
                                select sum(l.line_subtotal) / nullif(sum(l.line_total), 0) from public.sales_order_lines l
                                where l.sales_order_id = b.sale_id and l.organization_id = b.org_id and l.line_kind = 'product' and l.product_id is null), 1), 2) as paid
                           ) p) share
            ) box on b.is_box
        ), had as (
            select r.sales_order_id, r.organization_id, sum(r.sold_amount) as sold, sum(r.returned_amount) as returned
            from pick
            join public.platform_fee_month_orders r on r.sales_order_id = pick.id and r.organization_id = pick.org_id
            group by r.sales_order_id, r.organization_id
        ), counted as (
            select * from (
                select w.org_id, w.id, w.channel, case when is_in then w.counted_at end as counted_at, had.sales_order_id is null as is_new,
                       case when is_in then w.gross else 0 end - coalesce(had.sold, 0) as sold,
                       case when is_in then w.gross - least(w.net, w.gross) else 0 end - coalesce(had.returned, 0) as returned
                from worth w
                left join had on had.sales_order_id = w.id and had.organization_id = w.org_id
                -- One that an earlier month had still counts, whenever it says it was delivered now.
                cross join lateral (select coalesce((w.is_on and w.counted_at < w.until_at) or (w.counted_at is not null and had.sales_order_id is not null), false) as is_in) x
                where w.channel in ({Online})
            ) c
            where c.sold <> 0 or c.returned <> 0
        ), by_hand as (
            select w.org_id, least(w.net, w.gross) as amount
            from worth w
            where w.channel in ({ByHand}) and w.is_on and w.counted_at >= w.from_at and w.counted_at < w.until_at
        )
        """;

    private static readonly string BrandSql = $"""
        select o.id, o.name, private.brand_today(o.id), a.agreed_at, a.agreed_name, a.agreed_rate_percent, a.agreed_minimum_amount, a.agreed_maximum_amount,
               a.starts_on, a.starts_set_at is not null,
               price.rate_percent, price.minimum_amount, price.maximum_amount, price.starts_on,
               coming.rate_percent, coming.minimum_amount, coming.maximum_amount, coming.starts_on,
               last.month, last.carried_out,
               off.stops_on, off.resumes_on, {DaysOffSql("o.id", "greatest(month.first, a.starts_on)", "(month.first + interval '1 month')::date")},
               exists (select 1 from public.platform_details) and (
                   exists (select 1 from public.platform_fee_months m
                           where m.organization_id = o.id and m.fee_amount > 0
                             and not exists (select 1 from public.platform_bills b where b.organization_id = m.organization_id and b.month = m.month))
                   or exists (select 1 from public.platform_fee_extras e
                              where e.organization_id = o.id and e.cancelled_at is null and e.kind <> '{BillLineKinds.Off}'
                                and e.added_at < month.first::timestamp at time zone o.timezone
                                and not exists (select 1 from public.platform_bill_lines l where l.extra_id = e.id)))
        from public.organizations o
        cross join lateral (select date_trunc('month', private.brand_today(o.id))::date as first) month
        left join public.platform_fee_accounts a on a.organization_id = o.id
        left join lateral (
            select p.* from public.platform_fee_prices p
            where p.organization_id = o.id and p.cancelled_at is null and p.starts_on <= private.brand_today(o.id)
            order by p.starts_on desc limit 1) price on true
        left join lateral (
            select p.* from public.platform_fee_prices p
            where p.organization_id = o.id and p.cancelled_at is null and p.starts_on > private.brand_today(o.id)
            order by p.starts_on limit 1) coming on true
        left join lateral (
            select m.month, m.carried_out from public.platform_fee_months m where m.organization_id = o.id order by m.month desc limit 1) last on true
        left join lateral (
            select k.stops_on, k.resumes_on from public.platform_fee_breaks k
            where k.organization_id = o.id and k.resumes_on is distinct from k.stops_on and (k.resumes_on is null or k.resumes_on > private.brand_today(o.id))
            order by k.stops_on limit 1) off on true
        """;

    /// <summary>The brand, once every month that's over is worked out and billed. Null for a farm, or a brand that doesn't sell in rupees.</summary>
    public static async Task<FeeBrand?> LoadAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        var brand = await FindAsync(connection, transaction, organizationId, cancellationToken);
        if (brand is null || !IsDue(brand))
        {
            return brand;
        }

        await LockAsync(connection, transaction, organizationId, cancellationToken);
        return await CloseAsync(connection, transaction, (await FindAsync(connection, transaction, organizationId, cancellationToken))!, cancellationToken);
    }

    /// <summary>One change at a time to what a brand pays, so a price can't change while its owner agrees to it.</summary>
    public static async Task LockAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var wait = EndpointHelpers.Sql(connection, transaction,
            "select 1 from public.organizations where id = @org_id for no key update");
        wait.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await wait.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Every brand we charge, without working anything out.</summary>
    public static async Task<List<FeeBrand>> AllAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var find = new NpgsqlCommand($"{BrandSql} where {IsOfferedSql} order by lower(o.name), o.id", connection, transaction);
        return await ReadBrandsAsync(find, cancellationToken);
    }

    /// <summary>Works out and bills every month that's over, for every brand. Safe to run at any time and as often as you like.</summary>
    /// <returns>How many brands something was done for.</returns>
    public static async Task<int> CloseDueAsync(NpgsqlDataSource dataSource, Action<Guid, Exception> failed, CancellationToken cancellationToken)
    {
        List<FeeBrand> due;
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            due = [.. (await AllAsync(connection, null, cancellationToken)).Where(IsDue)];
        }

        var done = 0;
        foreach (var brand in due)
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                var after = await LoadAsync(connection, transaction, brand.OrganizationId, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                done += after != brand ? 1 : 0;
            }
            // One brand's trouble doesn't keep the others waiting.
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failed(brand.OrganizationId, exception);
            }
        }

        return done;
    }

    /// <summary>What each brand sold online this month so far. A brand that hasn't started isn't in it.</summary>
    public static async Task<Dictionary<Guid, FeeSales>> SalesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, IReadOnlyCollection<FeeBrand> brands, CancellationToken cancellationToken)
    {
        var started = brands.Where(b => b.HasStarted).ToList();
        var sales = new Dictionary<Guid, FeeSales>();
        if (started.Count == 0)
        {
            return sales;
        }

        await using var count = new NpgsqlCommand($"""
            {CountSql}
            select b.org_id,
                   coalesce(c.orders, 0), coalesce(c.sold, 0), coalesce(c.returned, 0),
                   coalesce((select sum(h.amount) from by_hand h where h.org_id = b.org_id), 0)
            from brand b
            left join (select c.org_id, count(*) filter (where c.is_new)::integer as orders, sum(c.sold) as sold, sum(c.returned) as returned
                       from counted c group by c.org_id) c on c.org_id = b.org_id
            """, connection, transaction);
        AddMonths(count, started.Select(b => (b.OrganizationId, b.Month)));
        await using var reader = await count.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sales[reader.GetGuid(0)] = new(reader.GetInt32(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4));
        }

        return sales;
    }

    /// <summary>What this month comes to so far.</summary>
    public static FeeSum SoFar(FeeBrand brand, FeeSales sales)
    {
        var from = brand.StartsOn is { } starts && starts > brand.Month ? starts : brand.Month;
        return FeeMath.Of(brand.Price, brand.Month, from, sales.Sold, sales.Returned, brand.Carried, brand.DaysOff);
    }

    /// <summary>The months that are over, newest first.</summary>
    public static async Task<List<FeeMonth>> MonthsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var load = new NpgsqlCommand($"""
            select m.month, m.from_date, m.rate_percent, m.minimum_amount, m.maximum_amount, m.orders, m.sold_amount, m.returned_amount,
                   m.carried_in, m.carried_out, m.minimum_due, m.percent_amount, m.fee_amount, m.closed_at,
                   {DaysOffSql("m.organization_id", "m.from_date", "(m.month + interval '1 month')::date")}
            from public.platform_fee_months m
            where m.organization_id = @org_id
            order by m.month desc
            """, connection, transaction);
        load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        var months = new List<FeeMonth>();
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var (sold, returned, carriedIn) = (reader.GetDecimal(6), reader.GetDecimal(7), reader.GetDecimal(8));
            months.Add(new(
                reader.GetFieldValue<DateOnly>(0), reader.GetFieldValue<DateOnly>(1),
                new(reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4)), reader.GetInt32(5),
                new(sold, returned, carriedIn, Math.Max(sold - returned + carriedIn, 0m), reader.GetDecimal(9), reader.GetDecimal(10),
                    reader.GetDecimal(11), reader.GetDecimal(12)),
                reader.GetFieldValue<DateTimeOffset>(13), reader.GetInt32(14)));
        }

        return months;
    }

    /// <summary>
    /// The orders behind a month, newest first. A refund has a row of its own with a minus, so the rows add up to the month's sales.
    /// </summary>
    /// <param name="month">This month, or one that's over.</param>
    /// <param name="left">The ones that don't count, each with why, instead.</param>
    public static async Task<(List<FeeOrder> Rows, int Counted, int NotCounted)> OrdersAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, FeeBrand brand, DateOnly month, bool left, int limit, int offset,
        CancellationToken cancellationToken)
    {
        var isOver = month != brand.Month;
        var counted = isOver
            ? """
              with counted as (
                  select r.organization_id as org_id, r.sales_order_id as id, r.channel, r.counted_at, r.sold_amount as sold, r.returned_amount as returned
                  from public.platform_fee_month_orders r
                  where r.organization_id = @org_id and r.month = @month)
              """
            : CountSql;
        // One that isn't in this month because an earlier one had it isn't "not counted".
        await using var load = EndpointHelpers.Sql(connection, transaction, $"""
            {counted}, entries as (
                select c.id, c.channel, case when c.sold > 0 then '{FeeOrderKinds.Sold}' else '{FeeOrderKinds.TakenBack}' end as kind,
                       case when c.sold > 0 then coalesce(c.counted_at, so.updated_at) else so.updated_at end as at, c.sold as amount, null::text as reason, 0 as rank
                from counted c join public.sales_orders so on so.id = c.id and so.organization_id = c.org_id
                where c.sold <> 0
                union all
                select c.id, c.channel, case when c.returned > 0 then '{FeeOrderKinds.Refund}' else '{FeeOrderKinds.RefundUndone}' end,
                       coalesce((select max(case when c.returned > 0 then f.created_at else coalesce(f.undone_at, f.created_at) end)
                                 from public.order_refunds f where f.sales_order_id = c.id and f.organization_id = c.org_id
                                   and (c.returned < 0 or f.undone_at is null)), so.updated_at), -c.returned, null, 1
                from counted c join public.sales_orders so on so.id = c.id and so.organization_id = c.org_id
                where c.returned <> 0
            ), others as (
                select o.id, o.channel, '{FeeOrderKinds.NotCounted}' as kind, o.delivered_at as at, o.worth as amount, o.reason, 0 as rank
                from (
                    select so.id, so.channel, so.delivered_at, greatest(so.total_amount - so.reduced_amount, 0) as worth,
                           case when so.channel in ('shopify', 'woocommerce') then '{FeeReasons.Shop}'
                                when so.channel = '{OrderSources.Pos}' then '{FeeReasons.Pos}'
                                when so.channel = '{OrderSources.Spreadsheet}' then '{FeeReasons.File}'
                                when so.channel not in ({Online}) then '{FeeReasons.ByHand}'
                                when so.delivered_at < (a.starts_on::timestamp at time zone org.timezone) then '{FeeReasons.BeforeStart}'
                                when {IsOffSql("so.organization_id", "so.delivered_at", "org.timezone")} and not exists (
                                    select 1 from public.platform_fee_month_orders had
                                    where had.sales_order_id = so.id and had.organization_id = so.organization_id) then '{FeeReasons.Stopped}' end as reason
                    from public.sales_orders so
                    join public.organizations org on org.id = so.organization_id
                    left join public.platform_fee_accounts a on a.organization_id = so.organization_id
                    where so.organization_id = @org_id and so.status = 'delivered' and so.subscription_delivery_purchase_id is null
                      and so.delivered_at >= (@month::timestamp at time zone org.timezone)
                      and so.delivered_at < ((@month + interval '1 month') at time zone org.timezone)
                ) o
                where o.reason is not null and o.worth > 0
            ), rows as (select * from {(left ? "others" : "entries")})
            select r.id, so.order_number, r.channel, r.kind, r.at, r.amount, r.reason,
                   (select count(*) from entries)::integer, (select count(*) from others)::integer
            from (select 1) always
            left join lateral (select * from rows order by at desc, id, rank limit @limit offset @offset) r on true
            left join public.sales_orders so on so.id = r.id and so.organization_id = @org_id
            order by r.at desc, r.id, r.rank
            """);
        load.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, brand.OrganizationId)
            .AddTyped("month", NpgsqlDbType.Date, month)
            .AddTyped("limit", NpgsqlDbType.Integer, limit)
            .AddTyped("offset", NpgsqlDbType.Integer, offset);
        if (!isOver)
        {
            AddMonths(load, [(brand.OrganizationId, month)]);
        }

        var rows = new List<FeeOrder>();
        var (isCounted, isNot) = (0, 0);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            (isCounted, isNot) = (reader.GetInt32(7), reader.GetInt32(8));
            if (!reader.IsDBNull(0))
            {
                rows.Add(new(
                    reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4),
                    reader.GetDecimal(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
            }
        }

        return (rows, isCounted, isNot);
    }

    /// <summary>Something has to be written down before the brand's page is right: the day it starts, or a month that's over.</summary>
    private static bool IsDue(FeeBrand brand) =>
        brand.AgreedAt is not null && (brand.NeedsBill || brand.StartsOn is not { } starts || NextToClose(brand, starts) < brand.Month);

    private static DateOnly NextToClose(FeeBrand brand, DateOnly starts) => brand.LastClosed?.AddMonths(1) ?? FeeMath.FirstOf(starts);

    private static async Task<FeeBrand> CloseAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, FeeBrand brand, CancellationToken cancellationToken)
    {
        if (brand.AgreedAt is null)
        {
            return brand;
        }

        if (brand.StartsOn is null)
        {
            brand = brand with { StartsOn = await StartAsync(connection, transaction, brand.OrganizationId, cancellationToken) };
        }

        if (brand.StartsOn is { } starts)
        {
            for (var month = NextToClose(brand, starts); month < brand.Month; month = month.AddMonths(1))
            {
                brand = await CloseMonthAsync(connection, transaction, brand, month, starts, cancellationToken);
            }
        }

        await PlatformBills.MakeDueAsync(connection, transaction, brand, cancellationToken);
        return brand with { NeedsBill = false };
    }

    /// <summary>The day of the first paid order since the owner agreed. What another shop sold doesn't start it.</summary>
    private static async Task<DateOnly?> StartAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var start = EndpointHelpers.Sql(connection, transaction, $"""
            update public.platform_fee_accounts a
            set starts_on = (first.at at time zone o.timezone)::date
            from public.organizations o,
                 (select min(paid.at) as at
                  from (select p.created_at as at, p.sales_order_id
                        from public.payments p
                        join public.organizations o on o.id = p.organization_id
                        where p.organization_id = @org_id and p.status in ('succeeded', 'refunded') and p.amount > 0
                          and (p.gateway_live is not false or o.payments_sandbox)
                        union all
                        select so.delivered_at, so.id
                        from public.sales_orders so
                        where so.organization_id = @org_id and so.status = 'delivered' and so.total_amount - so.reduced_amount > 0) paid
                  join public.sales_orders so on so.id = paid.sales_order_id and so.organization_id = @org_id
                  join public.platform_fee_accounts a on a.organization_id = @org_id
                  join public.organizations o on o.id = @org_id
                  where paid.at >= a.agreed_at and so.channel not in ('shopify', 'woocommerce', '{OrderSources.Spreadsheet}')
                    and not {IsOffSql("a.organization_id", "paid.at", "o.timezone")}) first
            where a.organization_id = @org_id and o.id = @org_id and a.starts_on is null and first.at is not null
            returning a.starts_on
            """);
        start.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await start.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? reader.GetFieldValue<DateOnly>(0) : null;
    }

    private static async Task<FeeBrand> CloseMonthAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, FeeBrand brand, DateOnly month, DateOnly starts, CancellationToken cancellationToken)
    {
        FeePrice price;
        await using (var find = EndpointHelpers.Sql(connection, transaction, """
            select rate_percent, minimum_amount, maximum_amount from public.platform_fee_prices
            where organization_id = @org_id and cancelled_at is null and starts_on <= @month
            order by starts_on desc limit 1
            """))
        {
            find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, brand.OrganizationId).AddTyped("month", NpgsqlDbType.Date, month);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            price = await reader.ReadAsync(cancellationToken)
                ? new(reader.GetDecimal(0), reader.GetDecimal(1), reader.GetDecimal(2))
                : brand.Agreed!;
        }

        var from = starts > month ? starts : month;
        int orders, daysOff;
        decimal sold, returned;
        await using (var keep = EndpointHelpers.Sql(connection, transaction, $"""
            {CountSql}, kept as (
                insert into public.platform_fee_month_orders (organization_id, month, sales_order_id, channel, counted_at, sold_amount, returned_amount)
                select c.org_id, @month, c.id, c.channel, c.counted_at, c.sold, c.returned from counted c
                returning sold_amount, returned_amount)
            select (select count(*) from counted c where c.is_new)::integer, coalesce(sum(k.sold_amount), 0), coalesce(sum(k.returned_amount), 0),
                   {DaysOffSql("@org_id", "@from", "(@month + interval '1 month')::date")}
            from kept k
            """))
        {
            keep.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, brand.OrganizationId).AddTyped("month", NpgsqlDbType.Date, month).AddTyped("from", NpgsqlDbType.Date, from);
            AddMonths(keep, [(brand.OrganizationId, month)]);
            await using var reader = await keep.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            (orders, sold, returned, daysOff) = (reader.GetInt32(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetInt32(3));
        }

        var sum = FeeMath.Of(price, month, from, sold, returned, brand.Carried, daysOff);
        await using var close = EndpointHelpers.Sql(connection, transaction, """
            insert into public.platform_fee_months (
                organization_id, month, from_date, rate_percent, minimum_amount, maximum_amount, minimum_due, orders,
                sold_amount, returned_amount, carried_in, carried_out, percent_amount, fee_amount)
            values (@org_id, @month, @from, @rate, @minimum, @maximum, @minimum_due, @orders, @sold, @returned, @carried_in, @carried_out, @percent, @fee)
            """);
        close.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, brand.OrganizationId)
            .AddTyped("month", NpgsqlDbType.Date, month)
            .AddTyped("from", NpgsqlDbType.Date, from)
            .AddTyped("rate", NpgsqlDbType.Numeric, price.RatePercent)
            .AddTyped("minimum", NpgsqlDbType.Numeric, price.MinimumAmount)
            .AddTyped("maximum", NpgsqlDbType.Numeric, price.MaximumAmount)
            .AddTyped("minimum_due", NpgsqlDbType.Numeric, sum.MinimumDue)
            .AddTyped("orders", NpgsqlDbType.Integer, orders)
            .AddTyped("sold", NpgsqlDbType.Numeric, sum.Sold)
            .AddTyped("returned", NpgsqlDbType.Numeric, sum.Returned)
            .AddTyped("carried_in", NpgsqlDbType.Numeric, sum.CarriedIn)
            .AddTyped("carried_out", NpgsqlDbType.Numeric, sum.CarriedOut)
            .AddTyped("percent", NpgsqlDbType.Numeric, sum.PercentAmount)
            .AddTyped("fee", NpgsqlDbType.Numeric, sum.Amount);
        await close.ExecuteNonQueryAsync(cancellationToken);
        return brand with { LastClosed = month, Carried = sum.CarriedOut };
    }

    private static void AddMonths(NpgsqlCommand command, IEnumerable<(Guid Org, DateOnly Month)> months)
    {
        var all = months.ToList();
        command.Parameters
            .AddTyped("orgs", NpgsqlDbType.Array | NpgsqlDbType.Uuid, all.Select(m => m.Org).ToArray())
            .AddTyped("months", NpgsqlDbType.Array | NpgsqlDbType.Date, all.Select(m => m.Month).ToArray());
    }

    private static async Task<FeeBrand?> FindAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var find = EndpointHelpers.Sql(connection, transaction, $"{BrandSql} where o.id = @org_id and {IsOfferedSql}");
        find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        return (await ReadBrandsAsync(find, cancellationToken)).SingleOrDefault();
    }

    private static async Task<List<FeeBrand>> ReadBrandsAsync(NpgsqlCommand find, CancellationToken cancellationToken)
    {
        var brands = new List<FeeBrand>();
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        FeePrice? Price(int at) => reader.IsDBNull(at) ? null : new(reader.GetDecimal(at), reader.GetDecimal(at + 1), reader.GetDecimal(at + 2));
        DateOnly? Day(int at) => reader.IsDBNull(at) ? null : reader.GetFieldValue<DateOnly>(at);
        while (await reader.ReadAsync(cancellationToken))
        {
            brands.Add(new(
                reader.GetGuid(0),
                reader.GetString(1).Trim(),
                reader.GetFieldValue<DateOnly>(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                Price(5),
                Day(8),
                reader.GetBoolean(9),
                Price(10) ?? FeePrice.Usual,
                Day(13),
                Price(14),
                Day(17),
                Day(18),
                reader.IsDBNull(19) ? 0m : reader.GetDecimal(19),
                Day(20),
                Day(21),
                reader.GetInt32(22),
                reader.GetBoolean(23)));
        }

        return brands;
    }
}

internal static class FeeOrderKinds
{
    public const string Sold = "sold";
    public const string Refund = "refund";

    /// <summary>It was counted as delivered, and isn't delivered any more.</summary>
    public const string TakenBack = "taken_back";
    public const string RefundUndone = "refund_undone";
    public const string NotCounted = "not_counted";
}

/// <summary>Why an order doesn't count.</summary>
internal static class FeeReasons
{
    public const string ByHand = "by_hand";
    public const string File = "file";
    public const string Pos = "pos";
    public const string Shop = "shop";
    public const string BeforeStart = "before_start";

    /// <summary>We weren't charging the brand that day.</summary>
    public const string Stopped = "stopped";
}

/// <param name="Channel">Where the customer bought.</param>
/// <param name="Kind">sold, refund, taken_back, refund_undone or not_counted.</param>
/// <param name="At">When it was delivered, refunded or changed.</param>
/// <param name="Amount">What it adds to the month: items only, before GST. With a minus when it takes off. For one that doesn't count, the order's total.</param>
/// <param name="Reason">Why it doesn't count: by_hand, file, pos, shop, before_start or stopped.</param>
public sealed record FeeOrder(Guid OrderId, string OrderNumber, string Channel, string Kind, DateTimeOffset At, decimal Amount, string? Reason);
