using System.ComponentModel;
using MicroFarmManager.Api.Security;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Mcp;

[McpServerToolType]
public sealed class OrderTools(McpFarm farm)
{
    public static readonly string[] OrderStatuses =
        ["draft", "confirmed", "in_preparation", "packed", "out_for_delivery", "delivered", "cancelled"];

    public sealed record OrderSummary(
        string Number,
        string Status,
        string Fulfillment,
        string Payment,
        DateOnly? DeliveryDate,
        string? Customer,
        string Currency,
        decimal Total,
        decimal TotalAfterRefunds,
        decimal Refunded,
        string? Items);

    public sealed record OrderList(DateOnly From, DateOnly To, int Count, bool Truncated, IReadOnlyList<OrderSummary> Orders);

    /// <param name="Unit">packs, or g or ml for something weighed. The unit price is then for one gram or millilitre.</param>
    public sealed record OrderLine(
        string Product, string? Sku, int Ordered, int Fulfilled, int Returned, decimal UnitPrice, decimal Total, string Unit);

    public sealed record OrderPaymentLink(string Provider, string Status, decimal Amount, decimal AmountPaid, string Url, DateTimeOffset? ExpiresAt);

    public sealed record OrderDetail(
        string Number,
        string Status,
        string Fulfillment,
        string Payment,
        DateOnly OrderDate,
        DateOnly? DeliveryDate,
        DateOnly? DeliveredOn,
        string? Facility,
        string? Customer,
        string? CustomerPhone,
        string? CustomerEmail,
        string? Recipient,
        string? DeliveryPhone,
        string? DeliveryAddress,
        string? DeliveryInstructions,
        string? CustomerNotes,
        string? InternalNotes,
        string Currency,
        decimal Subtotal,
        decimal Discount,
        decimal Tax,
        decimal Total,
        decimal TotalAfterRefunds,
        decimal Refunded,
        IReadOnlyList<OrderLine> Lines,
        IReadOnlyList<OrderPaymentLink> PaymentLinks);

    public sealed record CustomerSummary(
        Guid Id,
        string Name,
        string? Company,
        string? Contact,
        string? Phone,
        string? Email,
        string Type,
        string? City,
        string PaymentTerms,
        bool Active,
        DateOnly? LastOrderDate,
        int OpenOrders);

    public sealed record CustomerList(int Count, bool Truncated, IReadOnlyList<CustomerSummary> Customers);

    public sealed record CustomerDetail(
        Guid Id,
        string Name,
        string? AccountNumber,
        string? Company,
        string? Contact,
        string? Phone,
        string? Email,
        string? BillingEmail,
        string Type,
        string? DeliveryAddress,
        string? DeliveryInstructions,
        IReadOnlyList<string> PreferredDeliveryDays,
        string PaymentTerms,
        decimal? CreditLimit,
        decimal? StandardDiscountPercent,
        string? TaxId,
        string? Notes,
        bool Active,
        IReadOnlyList<OrderSummary>? RecentOrders);

    [McpServerTool(Name = "list_orders", Title = "List orders", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Sales orders by delivery date, earliest first, with customer, status, payment status, total, what it is worth after refunds (nothing once cancelled), money refunded, and items. Defaults to deliveries from today through the next 14 days.")]
    public async Task<OrderList> ListOrders(
        [Description("First delivery date, yyyy-MM-dd. Defaults to today.")] string? from = null,
        [Description("Last delivery date, yyyy-MM-dd. Defaults to 14 days from today.")] string? to = null,
        [Description("Only this status: draft, confirmed, in_preparation, packed, out_for_delivery, delivered or cancelled.")] string? status = null,
        [Description("Only customers whose name or company contains this text.")] string? customer = null,
        [Description("At most this many orders (1-200, default 50).")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        await farm.RequireAsync("orders", ReadAccess.Orders, cancellationToken);
        var today = await farm.TodayAsync(cancellationToken);
        var (start, end) = McpArgs.Range(from, to, today, today.AddDays(14));
        var state = McpArgs.OneOf(status, "status", OrderStatuses);
        var take = McpArgs.Limit(limit);

        var rows = await farm.QueryAsync(
            $"""
            select upper(o.order_number), o.status::text, o.fulfillment_status::text, o.payment_status::text,
                   o.target_delivery_date, coalesce(c.name, o.delivery_recipient_name), o.currency, o.total_amount,
                   o.total_amount - o.reduced_amount, o.refunded_amount,
                   (select string_agg(l.product_name || ' x' || l.quantity_ordered || coalesce(' ' || l.unit, ''), ', ' order by l.line_number)
                      from public.sales_order_lines l
                     where l.sales_order_id = o.id and l.organization_id = o.organization_id and l.line_kind = 'product')
            from public.sales_orders o
            left join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            where o.organization_id = @org
              and {McpFarm.InScope("o.facility_id")}
              and (o.internal_notes is null or o.internal_notes not like 'spreadsheet:%')
              and o.target_delivery_date between @from and @to
              and (@status::text is null or o.status::text = @status::text)
              and (@customer::text is null or c.name ilike @customer::text or c.company_name ilike @customer::text)
            order by o.target_delivery_date, o.created_at
            limit @take
            """,
            p =>
            {
                p.AddWithValue("from", NpgsqlDbType.Date, start);
                p.AddWithValue("to", NpgsqlDbType.Date, end);
                p.AddWithValue("status", NpgsqlDbType.Text, (object?)state ?? DBNull.Value);
                p.AddWithValue("customer", NpgsqlDbType.Text, (object?)McpArgs.Like(customer) ?? DBNull.Value);
                p.AddWithValue("take", NpgsqlDbType.Integer, take + 1);
            },
            ReadSummary,
            cancellationToken);

        return new OrderList(start, end, Math.Min(rows.Count, take), rows.Count > take, rows.Take(take).ToList());
    }

    [McpServerTool(Name = "get_order", Title = "Get an order", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("One sales order in full: lines with how many were returned, totals before and after refunds, customer contact, delivery address and notes, and its Razorpay or Stripe payment links.")]
    public async Task<OrderDetail> GetOrder(
        [Description("The order number (as shown in the app) or the order id.")] string order,
        CancellationToken cancellationToken = default)
    {
        await farm.RequireAsync("orders", ReadAccess.Orders, cancellationToken);
        var key = McpArgs.Text(order) ?? throw new McpException("Give an order number or id.");
        Guid? id = Guid.TryParse(key, out var parsed) ? parsed : null;

        var found = await farm.QueryAsync(
            $"""
            select o.id, upper(o.order_number), o.status::text, o.fulfillment_status::text, o.payment_status::text,
                   o.order_date, o.target_delivery_date, o.actual_delivery_date, f.name,
                   c.name, c.phone, c.email, o.delivery_recipient_name, o.delivery_phone,
                   nullif(concat_ws(', ', o.delivery_address_line1, o.delivery_address_line2, o.delivery_city,
                                    o.delivery_state_province, o.delivery_postal_code), ''),
                   o.delivery_instructions, o.customer_notes, o.internal_notes, o.currency,
                   o.subtotal_amount, o.discount_amount, o.tax_amount, o.total_amount,
                   o.total_amount - o.reduced_amount, o.refunded_amount
            from public.sales_orders o
            left join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            left join public.facilities f on f.id = o.facility_id
            where o.organization_id = @org
              and {McpFarm.InScope("o.facility_id")}
              and (o.id = @id or lower(o.order_number) = lower(@number))
            limit 1
            """,
            p =>
            {
                p.AddWithValue("id", NpgsqlDbType.Uuid, (object?)id ?? DBNull.Value);
                p.AddWithValue("number", NpgsqlDbType.Text, key);
            },
            r => (Id: r.GetGuid(0), Detail: new OrderDetail(
                r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetFieldValue<DateOnly>(5), r.Day(6), r.Day(7), r.Str(8),
                r.Str(9), r.Str(10), r.Str(11), r.Str(12), r.Str(13), r.Str(14), r.Str(15), r.Str(16), r.Str(17),
                r.GetString(18), r.GetDecimal(19), r.GetDecimal(20), r.GetDecimal(21), r.GetDecimal(22),
                r.GetDecimal(23), r.GetDecimal(24), [], [])),
            cancellationToken);
        if (found.Count == 0)
        {
            throw new McpException($"No order {key} in this farm.");
        }

        var (orderId, detail) = found[0];
        var lines = await farm.QueryAsync(
            """
            select product_name, product_sku, quantity_ordered, quantity_fulfilled, refunded_quantity, unit_price, line_total, coalesce(unit, 'packs')
            from public.sales_order_lines
            where sales_order_id = @order and organization_id = @org
            order by line_number
            """,
            p => p.AddWithValue("order", NpgsqlDbType.Uuid, orderId),
            r => new OrderLine(r.GetString(0), r.Str(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetDecimal(5), r.GetDecimal(6), r.GetString(7)),
            cancellationToken);
        var links = await farm.QueryAsync(
            """
            select provider, status, amount, amount_paid, short_url, expires_at
            from public.payment_links
            where sales_order_id = @order and organization_id = @org
            order by created_at desc
            limit 10
            """,
            p => p.AddWithValue("order", NpgsqlDbType.Uuid, orderId),
            r => new OrderPaymentLink(r.GetString(0), r.GetString(1), r.GetDecimal(2), r.GetDecimal(3), r.GetString(4), r.Time(5)),
            cancellationToken);

        return detail with { Lines = lines, PaymentLinks = links };
    }

    [McpServerTool(Name = "list_customers", Title = "List customers", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("The farm's customers with contact details, payment terms, last order date and number of open orders, by name.")]
    public async Task<CustomerList> ListCustomers(
        [Description("Only customers whose name, company, contact, phone or email contains this text.")] string? search = null,
        [Description("Include customers marked inactive. Default false.")] bool includeInactive = false,
        [Description("At most this many customers (1-200, default 50).")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (!await ReadAccess.MaySeeCustomersAsync(farm.Permissions, cancellationToken))
        {
            await farm.RequireAsync("customers", ReadAccess.Customers, cancellationToken);
        }

        var take = McpArgs.Limit(limit);
        var rows = await farm.QueryAsync(
            $"""
            select c.id, c.name, c.company_name, c.contact_name, c.phone, c.email, c.customer_type::text, c.delivery_city,
                   c.payment_terms::text, c.payment_terms_days, c.is_active,
                   (select max(o.order_date) from public.sales_orders o
                     where o.customer_id = c.id and o.organization_id = c.organization_id
                       and o.status <> 'cancelled' and {McpFarm.InScope("o.facility_id")}),
                   (select count(*) from public.sales_orders o
                     where o.customer_id = c.id and o.organization_id = c.organization_id
                       and o.status not in ('delivered', 'cancelled') and {McpFarm.InScope("o.facility_id")})
            from public.customers c
            where c.organization_id = @org and c.joined_into is null
              and (@inactive or c.is_active)
              and (@search::text is null or c.name ilike @search::text or c.company_name ilike @search::text
                   or c.contact_name ilike @search::text or c.phone ilike @search::text or c.email ilike @search::text)
            order by c.name
            limit @take
            """,
            p =>
            {
                p.AddWithValue("inactive", NpgsqlDbType.Boolean, includeInactive);
                p.AddWithValue("search", NpgsqlDbType.Text, (object?)McpArgs.Like(search) ?? DBNull.Value);
                p.AddWithValue("take", NpgsqlDbType.Integer, take + 1);
            },
            r => new CustomerSummary(
                r.GetGuid(0), r.GetString(1), r.Str(2), r.Str(3), r.Str(4), r.Str(5), r.GetString(6), r.Str(7),
                Terms(r.GetString(8), r.Int(9)), r.GetBoolean(10), r.Day(11), Convert.ToInt32(r.GetInt64(12))),
            cancellationToken);

        return new CustomerList(Math.Min(rows.Count, take), rows.Count > take, rows.Take(take).ToList());
    }

    [McpServerTool(Name = "get_customer", Title = "Get a customer", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("One customer in full: contacts, delivery address, preferred delivery days, payment terms and credit limit, notes, and their 10 most recent orders.")]
    public async Task<CustomerDetail> GetCustomer(
        [Description("The customer's id, or their name (an exact or unique partial match).")] string customer,
        CancellationToken cancellationToken = default)
    {
        if (!await ReadAccess.MaySeeCustomersAsync(farm.Permissions, cancellationToken))
        {
            await farm.RequireAsync("customers", ReadAccess.Customers, cancellationToken);
        }

        var key = McpArgs.Text(customer) ?? throw new McpException("Give a customer name or id.");
        Guid? id = Guid.TryParse(key, out var parsed) ? parsed : null;

        var matches = await farm.QueryAsync(
            """
            select c.id, c.name, c.account_number, c.company_name, c.contact_name, c.phone, c.email, c.billing_email,
                   c.customer_type::text,
                   nullif(concat_ws(', ', c.delivery_address_line1, c.delivery_address_line2, c.delivery_city,
                                    c.delivery_state_province, c.delivery_postal_code), ''),
                   c.delivery_instructions, c.preferred_delivery_days, c.payment_terms::text, c.payment_terms_days,
                   c.credit_limit, c.standard_discount_percent, c.tax_identifier,
                   coalesce(
                       (select string_agg(n.created_at::date || ': ' || n.body, E'\n' order by n.created_at desc)
                        from (select * from public.customer_notes
                              where customer_id = c.id and organization_id = c.organization_id and removed_at is null
                              order by created_at desc limit 20) n),
                       c.notes),
                   c.is_active,
                   lower(c.name) = lower(@name)
            from public.customers c
            where c.organization_id = @org and c.joined_into is null
              and (c.id = @id or (@id::uuid is null and (c.name ilike @like or c.company_name ilike @like)))
            order by lower(c.name) = lower(@name) desc, c.is_active desc, c.name
            limit 6
            """,
            p =>
            {
                p.AddWithValue("id", NpgsqlDbType.Uuid, (object?)id ?? DBNull.Value);
                p.AddWithValue("name", NpgsqlDbType.Text, key);
                p.AddWithValue("like", NpgsqlDbType.Text, McpArgs.Like(key)!);
            },
            r => (Exact: r.GetBoolean(19), Detail: new CustomerDetail(
                r.GetGuid(0), r.GetString(1), r.Str(2), r.Str(3), r.Str(4), r.Str(5), r.Str(6), r.Str(7), r.GetString(8),
                r.Str(9), r.Str(10), Days(r.IsDBNull(11) ? null : r.GetFieldValue<short[]>(11)),
                Terms(r.GetString(12), r.Int(13)), r.Dec(14), r.Dec(15), r.Str(16), r.Str(17), r.GetBoolean(18), null)),
            cancellationToken);

        if (matches.Count == 0)
        {
            throw new McpException($"No customer matches \"{key}\".");
        }

        if (id is null && matches.Count > 1 && !matches[0].Exact)
        {
            throw new McpException(
                $"Several customers match \"{key}\": {string.Join("; ", matches.Select(m => $"{m.Detail.Name} ({m.Detail.Id})"))}. Ask again with one of the ids.");
        }

        var detail = matches[0].Detail;
        if (!await farm.CanAsync(ReadAccess.Orders, cancellationToken))
        {
            return detail;
        }

        var recent = await farm.QueryAsync(
            $"""
            select upper(o.order_number), o.status::text, o.fulfillment_status::text, o.payment_status::text,
                   o.target_delivery_date, c.name, o.currency, o.total_amount,
                   o.total_amount - o.reduced_amount, o.refunded_amount,
                   (select string_agg(l.product_name || ' x' || l.quantity_ordered || coalesce(' ' || l.unit, ''), ', ' order by l.line_number)
                      from public.sales_order_lines l
                     where l.sales_order_id = o.id and l.organization_id = o.organization_id and l.line_kind = 'product')
            from public.sales_orders o
            join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            where o.organization_id = @org and o.customer_id = @customer and {McpFarm.InScope("o.facility_id")}
            order by o.order_date desc, o.created_at desc
            limit 10
            """,
            p => p.AddWithValue("customer", NpgsqlDbType.Uuid, detail.Id),
            ReadSummary,
            cancellationToken);

        return detail with { RecentOrders = recent };
    }

    internal static OrderSummary ReadSummary(Npgsql.NpgsqlDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.Day(4), r.Str(5), r.GetString(6), r.GetDecimal(7), r.GetDecimal(8),
        r.GetDecimal(9), r.Str(10));

    private static string Terms(string terms, int? days) => terms switch
    {
        "net" => days is { } d ? $"net {d} days" : "net",
        "custom" => days is { } d ? $"custom ({d} days)" : "custom",
        "cod" => "cash on delivery",
        "due_on_receipt" => "due on receipt",
        _ => terms,
    };

    private static readonly string[] DayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    private static List<string> Days(short[]? days) =>
        days is null ? [] : days.Where(d => d is >= 0 and <= 6).Select(d => DayNames[d]).ToList();
}
