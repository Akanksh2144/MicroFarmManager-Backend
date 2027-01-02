using System.Text;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The order list for brands: every order in one place, whichever way it came in, with how many wait at
/// each step. Subscription boxes and spreadsheet stops have their own pages, so they aren't in it.
/// </summary>
public static partial class OrderEndpoints
{
    private const int DefaultOrderPage = 50;
    private const int MaxOrderPage = 100;
    private const int MaxSearchLength = 100;

    private static readonly string[] OrderListSteps =
    [
        "all", OrderSteps.WaitingForPayment, OrderSteps.ToConfirm, OrderSteps.ToPack, OrderSteps.Packed, OrderSteps.Sent,
        OrderSteps.Delivered, OrderSteps.Cancelled, "not_paid", "to_refund",
    ];

    /// <summary>
    /// A plan or a prepaid card: it has a price but nothing to pack. Its boxes are orders of their own.
    /// For an order aliased <c>so</c>.
    /// </summary>
    internal const string IsPlanSaleSql = """
        ((exists (select 1 from public.customer_subscription_purchases plan
                  where plan.sales_order_id = so.id and plan.organization_id = so.organization_id)
          or exists (select 1 from public.branded_subscription_purchases plan
                     where plan.sales_order_id = so.id and plan.organization_id = so.organization_id))
         and not exists (
             select 1 from public.sales_order_lines item
             where item.sales_order_id = so.id and item.organization_id = so.organization_id
               and item.line_kind = 'product' and item.product_id is not null))
        """;

    /// <summary>Where an order aliased <c>so</c> stands, in the words of <see cref="OrderSteps"/>.</summary>
    internal const string StepSql = $"""
        (case when so.status = 'cancelled' then '{OrderSteps.Cancelled}'
              when so.status = 'draft' and so.app_scope is not null then '{OrderSteps.WaitingForPayment}'
              when {IsPlanSaleSql} then '{OrderSteps.Plan}'
              when so.status = 'draft' then '{OrderSteps.ToConfirm}'
              when so.status = 'delivered' then '{OrderSteps.Delivered}'
              when so.status = 'out_for_delivery' then '{OrderSteps.Sent}'
              when so.status = 'packed' then '{OrderSteps.Packed}'
              else '{OrderSteps.ToPack}' end)
        """;

    /// <summary>
    /// What the brand still has to give back on an order aliased <c>so</c>: it was cancelled, a refund failed, or they
    /// paid twice. A shop gives back its own, and a plan isn't refunded here.
    /// </summary>
    private static readonly string ToRefundSql = $"""
        (case when so.payment_status <> 'paid' or so.channel in ('shopify', 'woocommerce') or {IsPartOfPlanSql} then 0
              else greatest(-{OrderPayments.DueSql("so")}, 0) end)
        """;

    /// <summary>
    /// A page of orders. <c>q</c> matches the order number (with or without <c>#</c> and hyphens), the shop's own
    /// order name, the customer, the person it goes to, and a phone number. Orders to pack come late ones first,
    /// everything else newest first. A checkout nobody paid for isn't an order yet, so it only shows under
    /// Cancelled or in a search.
    /// </summary>
    private static async Task<IResult> ListForBrandAsync(
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        string? q,
        string? step,
        string? source,
        Guid? customerId,
        Guid? facilityId,
        [FromQuery(Name = "from")] DateOnly? fromDate,
        [FromQuery(Name = "to")] DateOnly? toDate,
        int? offset,
        int? limit,
        CancellationToken cancellationToken)
    {
        var stepKey = EndpointHelpers.TrimOrNull(step)?.ToLowerInvariant() ?? "all";
        if (!OrderListSteps.Contains(stepKey))
        {
            return EndpointHelpers.Invalid(nameof(step), $"Choose one of: {string.Join(", ", OrderListSteps)}.");
        }

        var sourceKey = EndpointHelpers.TrimOrNull(source)?.ToLowerInvariant();
        if (sourceKey is not null && !OrderSources.All.Contains(sourceKey))
        {
            return EndpointHelpers.Invalid(nameof(source), $"Choose one of: {string.Join(", ", OrderSources.All)}.");
        }

        if (q is { Length: > MaxSearchLength })
        {
            return EndpointHelpers.Invalid(nameof(q), $"Keep the search to {MaxSearchLength} characters.");
        }

        if (limit is <= 0 or > MaxOrderPage)
        {
            return EndpointHelpers.Invalid(nameof(limit), $"Limit must be between 1 and {MaxOrderPage}.");
        }

        if (offset is < 0)
        {
            return EndpointHelpers.Invalid(nameof(offset), "Offset can't be negative.");
        }

        if (fromDate > toDate)
        {
            return EndpointHelpers.Invalid("from", "'from' must be on or before 'to'.");
        }

        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        Guid[]? facilities = scope.AllFacilities ? null : scope.FacilityIds;
        if (facilityId is { } requested)
        {
            if (!scope.Allows(requested))
            {
                return FacilityAccess.Denied();
            }

            facilities = [requested];
        }

        var search = OrderSearch.From(q);
        await using var command = dataSource.CreateCommand($"""
            with mine as materialized (
                select so.id, so.created_at, so.order_date, so.target_delivery_date, so.customer_id, so.channel,
                       so.order_number, so.delivery_recipient_name, so.delivery_phone, {StepSql} as step,
                       so.status = 'delivered' and so.payment_status in ('pending', 'partially_paid') as owes,
                       so.status = 'cancelled' and so.unpaid_cancelled_at is not null as never_paid,
                       {ToRefundSql} as to_refund
                from public.sales_orders so
                where so.organization_id = @org_id
                  and so.subscription_delivery_purchase_id is null
                  and so.channel <> 'spreadsheet'
                  and (@facility_ids::uuid[] is null or so.facility_id = any(@facility_ids))
            ),
            matched as (
                select o.*,
                       row_number() over (order by case when @step = '{OrderSteps.ToPack}' then o.target_delivery_date end,
                                                   case when @step = '{OrderSteps.ToPack}' then o.created_at end,
                                                   o.created_at desc, o.id desc) as place
                from mine o
                where case when @step = 'all' then not o.never_paid or @search::text is not null
                           when @step = 'not_paid' then o.owes
                           when @step = 'to_refund' then o.to_refund > 0
                           else o.step = @step end
                  and (@source::text is null or o.channel = @source)
                  and (@customer_id::uuid is null or o.customer_id = @customer_id)
                  and (@from::date is null or o.order_date >= @from)
                  and (@to::date is null or o.order_date <= @to)
                  and (@search::text is null
                       or o.order_number ilike @search
                       or (@compact::text is not null and replace(o.order_number, '-', '') ilike @compact)
                       or o.delivery_recipient_name ilike @search
                       or (@phone::text is not null and regexp_replace(o.delivery_phone, '[^0-9]', '', 'g') like @phone)
                       or exists (
                           select 1 from public.customers c
                           where c.id = o.customer_id and c.organization_id = @org_id
                             and (c.name ilike @search or c.company_name ilike @search
                                  or (@phone::text is not null and regexp_replace(c.phone, '[^0-9]', '', 'g') like @phone)))
                       or exists (
                           select 1 from public.integration_order_imports i
                           where i.sales_order_id = o.id and i.organization_id = @org_id and i.external_order_name ilike @search))
            )
            select n.*,
                   (select count(*) from matched)::int,
                   exists (select 1 from public.customer_subscription_purchases where organization_id = @org_id)
                       or exists (select 1 from public.branded_subscription_purchases where organization_id = @org_id),
                   r.*
            from (
                select count(*) filter (where not never_paid)::int,
                       count(*) filter (where step = '{OrderSteps.WaitingForPayment}')::int,
                       count(*) filter (where step = '{OrderSteps.ToConfirm}')::int,
                       count(*) filter (where step = '{OrderSteps.ToPack}')::int,
                       count(*) filter (where step = '{OrderSteps.Packed}')::int,
                       count(*) filter (where step = '{OrderSteps.Sent}')::int,
                       count(*) filter (where owes)::int,
                       count(*) filter (where to_refund > 0)::int
                from mine
            ) n
            left join lateral (
                select so.id, so.order_number, imp.external_order_name, so.created_at, so.customer_id, c.name,
                       so.delivery_recipient_name, so.channel, m.step, so.status::text, so.payment_status::text,
                       btrim(so.currency), so.total_amount, lines.units, lines.lines, so.target_delivery_date,
                       m.step in ('{OrderSteps.ToConfirm}', '{OrderSteps.ToPack}', '{OrderSteps.Packed}', '{OrderSteps.Sent}')
                           and so.target_delivery_date < private.brand_today(@org_id),
                       so.pay_by, m.never_paid, case when m.step in ('{OrderSteps.ToPack}', '{OrderSteps.Packed}') then lines.short else 0 end,
                       so.refunded_amount, so.reduced_amount, m.to_refund,
                       exists (select 1 from public.pos_offline_sales f
                               where f.sales_order_id = so.id and f.organization_id = so.organization_id
                                 and f.notes <> '[]' and f.saved_at > now() - interval '7 days'),
                       imp.shop_look, coalesce(imp.tells_shop, false)
                from matched m
                join public.sales_orders so on so.id = m.id
                join public.customers c on c.id = so.customer_id and c.organization_id = so.organization_id
                {OrderChannels.ImportJoin}
                cross join lateral (
                    -- 385 g of dal is one item, not 385.
                    select coalesce(sum(case when l.unit is null then l.quantity_ordered - l.refunded_quantity
                                             else least(l.quantity_ordered - l.refunded_quantity, 1) end), 0)::int as units,
                           count(*)::int as lines,
                           coalesce(sum(l.quantity_ordered - l.quantity_allocated)
                               filter (where p.counts_stock and l.quantity_allocated < l.quantity_ordered), 0)::int as short
                    from public.sales_order_lines l
                    left join public.products p on p.id = l.product_id and p.organization_id = l.organization_id
                    where l.sales_order_id = so.id and l.organization_id = so.organization_id and l.line_kind = 'product'
                ) lines
                where m.place > @offset and m.place <= @offset::bigint + @limit
                order by m.place
            ) r on true
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, facilities)
            .AddTyped("step", NpgsqlDbType.Text, stepKey)
            .AddTyped("source", NpgsqlDbType.Text, sourceKey)
            .AddTyped("customer_id", NpgsqlDbType.Uuid, customerId)
            .AddTyped("from", NpgsqlDbType.Date, fromDate)
            .AddTyped("to", NpgsqlDbType.Date, toDate)
            .AddTyped("search", NpgsqlDbType.Text, search.Term)
            .AddTyped("compact", NpgsqlDbType.Text, search.Compact)
            .AddTyped("phone", NpgsqlDbType.Text, search.Phone)
            .AddTyped("offset", NpgsqlDbType.Integer, offset ?? 0)
            .AddTyped("limit", NpgsqlDbType.Integer, limit ?? DefaultOrderPage);

        var items = new List<OrderListItem>();
        OrderListCounts counts = new(0, 0, 0, 0, 0, 0, 0, 0);
        var total = 0;
        var hasSubscriptions = false;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts = new(
                reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
                reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7));
            total = reader.GetInt32(8);
            hasSubscriptions = reader.GetBoolean(9);
            if (reader.IsDBNull(10))
            {
                break;
            }

            items.Add(new OrderListItem(
                reader.GetGuid(10),
                reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.GetFieldValue<DateTimeOffset>(13),
                reader.GetGuid(14),
                reader.GetString(15),
                reader.GetString(16),
                reader.GetString(17),
                reader.GetString(18),
                reader.GetString(19),
                reader.GetString(20),
                reader.GetString(21),
                reader.GetDecimal(22),
                reader.GetInt32(23),
                reader.GetInt32(24),
                reader.GetFieldValue<DateOnly>(25),
                reader.GetBoolean(26),
                reader.IsDBNull(27) ? null : reader.GetFieldValue<DateTimeOffset>(27),
                reader.GetBoolean(28),
                reader.GetInt32(29),
                reader.GetDecimal(30),
                reader.GetDecimal(31),
                reader.GetDecimal(32),
                reader.GetBoolean(33),
                reader.IsDBNull(34) ? null : reader.GetString(34),
                reader.GetBoolean(35)));
        }

        return Results.Ok(new OrderListResponse(items, total, counts, hasSubscriptions));
    }

    /// <summary>One search box: an order number, a name or a phone number, as LIKE patterns.</summary>
    internal sealed record OrderSearch(string? Term, string? Compact, string? Phone)
    {
        private const int PhoneDigits = 10;

        public static OrderSearch From(string? typed)
        {
            var term = EndpointHelpers.TrimOrNull(typed)?.TrimStart('#').Trim();
            if (string.IsNullOrEmpty(term))
            {
                return new(null, null, null);
            }

            var compact = string.Concat(term.Where(c => c is not ('-' or ' ')));
            var digits = new StringBuilder();
            var onlyPhone = true;
            foreach (var c in term)
            {
                if (char.IsAsciiDigit(c))
                {
                    digits.Append(c);
                }
                else if (c is not ('+' or '-' or ' ' or '(' or ')'))
                {
                    onlyPhone = false;
                }
            }

            // A saved number may have the country code or not, so only the last ten digits have to agree.
            var phone = onlyPhone && digits.Length >= 4 ? digits.ToString() : null;
            return new(
                EndpointHelpers.ContainsPattern(term),
                compact.Length >= 2 ? EndpointHelpers.ContainsPattern(compact) : null,
                phone is null ? null : $"%{(phone.Length > PhoneDigits ? phone[^PhoneDigits..] : phone)}%");
        }
    }
}

/// <summary>Where an order stands, in the words the panel uses.</summary>
internal static class OrderSteps
{
    /// <summary>An app order that isn't paid yet. It cancels itself when its time is up.</summary>
    public const string WaitingForPayment = "waiting_for_payment";
    public const string ToConfirm = "to_confirm";
    public const string ToPack = "to_pack";
    public const string Packed = "packed";
    public const string Sent = "sent";
    public const string Delivered = "delivered";
    public const string Cancelled = "cancelled";

    /// <summary>A subscription or a prepaid card that was sold. There is nothing to pack.</summary>
    public const string Plan = "plan";
}

/// <summary>Where an order came from: the values of <c>sales_orders.channel</c>.</summary>
internal static class OrderSources
{
    public const string App = "app";
    public const string Shiso = "shiso";
    public const string Staff = "staff";
    public const string Spreadsheet = "spreadsheet";
    public const string Pos = "pos";

    public static readonly string[] All =
    [
        App, Shiso, "shopify", "woocommerce", "whatsapp", Spreadsheet, "subscription", Staff, Pos, "web_store", "instagram",
    ];
}

/// <param name="All">Every order except checkouts nobody paid for.</param>
/// <param name="NotPaid">Delivered with money still due.</param>
/// <param name="ToRefund">The brand still holds money it has to give back.</param>
public sealed record OrderListCounts(
    int All, int WaitingForPayment, int ToConfirm, int ToPack, int Packed, int Sent, int NotPaid, int ToRefund);

/// <param name="Total">How many match the search and filters.</param>
/// <param name="Counts">How many there are at each step, whatever the search and filters say.</param>
/// <param name="HasSubscriptions">The brand has sold a subscription, in either app.</param>
public sealed record OrderListResponse(IReadOnlyList<OrderListItem> Items, int Total, OrderListCounts Counts, bool HasSubscriptions);

/// <param name="ExternalOrderName">The shop's own order name, e.g. <c>#1001</c> in Shopify.</param>
/// <param name="Source">app, shiso, shopify, woocommerce, whatsapp, staff, pos, web_store or instagram.</param>
/// <param name="Step">waiting_for_payment, to_confirm, to_pack, packed, sent, delivered, cancelled or plan.</param>
/// <param name="Units">Items in all. <paramref name="Lines"/> is how many different ones.</param>
/// <param name="Late">Its delivery date has passed and it isn't delivered.</param>
/// <param name="PayBy">When an unpaid app order cancels itself.</param>
/// <param name="NeverPaid">It was cancelled because nobody paid for it in time.</param>
/// <param name="UnitsShort">Items it still waits for, of the sizes the brand counts.</param>
/// <param name="RefundedAmount">Money given back, with what is on its way.</param>
/// <param name="ReducedAmount">How much less it's worth than <paramref name="TotalAmount"/>.</param>
/// <param name="ToRefund">Money the brand still has to give back.</param>
/// <param name="HasSaleNotes">Sold without internet, and something had changed by the time it was saved. For a week after that.</param>
/// <param name="ShopLook">It changed in Shopify and waits for a person: changed, added or cancelled. Null when nothing waits.</param>
/// <param name="TellsShop">Shopify hears it when this one is sent.</param>
public sealed record OrderListItem(
    Guid Id,
    string OrderNumber,
    string? ExternalOrderName,
    DateTimeOffset PlacedAt,
    Guid CustomerId,
    string CustomerName,
    string DeliveryRecipientName,
    string Source,
    string Step,
    string Status,
    string PaymentStatus,
    string Currency,
    decimal TotalAmount,
    int Units,
    int Lines,
    DateOnly TargetDeliveryDate,
    bool Late,
    DateTimeOffset? PayBy,
    bool NeverPaid,
    int UnitsShort,
    decimal RefundedAmount,
    decimal ReducedAmount,
    decimal ToRefund,
    bool HasSaleNotes,
    string? ShopLook,
    bool TellsShop);
