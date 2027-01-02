using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Payments taken by hand: cash, UPI or card collected by a driver at the stop, or entered
/// by the office. They become <c>payments</c> rows without a gateway, and an order's payment
/// status counts them together with what its payment links collected.
/// </summary>
public static class OrderPayments
{
    public const int MaxReference = 100;
    public const int MaxNotes = 500;

    /// <summary>What the apps send, and the <c>payment_method_type</c> each one is stored as.</summary>
    public static readonly IReadOnlyDictionary<string, string> Methods = new Dictionary<string, string>
    {
        ["cash"] = "cash",
        ["upi"] = "digital_wallet",
        ["card"] = "credit_card",
        ["bank_transfer"] = "bank_transfer_ach",
        ["cheque"] = "check",
        ["other"] = "other",
    };

    /// <summary>
    /// SQL for what has been paid on the order aliased <paramref name="order"/>: live (or sandbox
    /// test) payment-link collections plus succeeded manual payments. Unknown gateway rows and
    /// test money on live farms do not count toward paid status.
    /// </summary>
    public static string PaidSql(string order) =>
        $"(coalesce((select sum(pl.amount_paid) from public.payment_links pl" +
        $" join public.organizations org_pl on org_pl.id = pl.organization_id" +
        $" where pl.sales_order_id = {order}.id and pl.organization_id = {order}.organization_id" +
        " and (pl.gateway_live is true or (pl.gateway_live is false and org_pl.payments_sandbox))), 0)" +
        $" + coalesce((select sum(mp.amount) from public.payments mp where mp.sales_order_id = {order}.id and mp.organization_id = {order}.organization_id" +
        " and mp.status = 'succeeded' and mp.gateway_provider is null), 0))";

    /// <summary>
    /// SQL for what is still to be paid on the order aliased <paramref name="order"/>: what it's worth now, less
    /// what the brand holds for it. Below zero when the brand holds too much.
    /// </summary>
    public static string DueSql(string order) =>
        $"({order}.total_amount - {order}.reduced_amount - greatest({PaidSql(order)} - {order}.refunded_amount, 0))";

    public static async Task<decimal> DueAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select {DueSql("so")}
            from public.sales_orders so
            where so.id = @order_id and so.organization_id = @org_id
            """, conn, tx);
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is decimal due ? due : 0m;
    }

    /// <summary>
    /// Moves an order that isn't paid to partially_paid or paid, from what has been paid and not given back.
    /// Returns the new status, or null when it did not change.
    /// </summary>
    public static async Task<string?> RefreshStatusAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            with totals as (
                select so.id, case when {DueSql("so")} <= 0 then 'paid' else 'partially_paid' end::public.order_payment_status as status
                from public.sales_orders so
                where so.id = @order_id and so.organization_id = @org_id
                  -- Money that comes in after a refund counts too, so the brand sees that it holds some again.
                  and {PaidSql("so")} > so.refunded_amount
            )
            update public.sales_orders so
            set payment_status = totals.status
            from totals
            where so.id = totals.id
              and so.payment_status <> 'paid'
              and so.payment_status <> totals.status
            returning so.payment_status::text
            """, conn, tx);
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        var status = await cmd.ExecuteScalarAsync(cancellationToken) as string;
        await AppCheckoutEndpoints.PromotePaidPurchaseAsync(conn, tx, organizationId, orderId, cancellationToken);
        return status;
    }

    /// <summary>
    /// Records a payment taken by hand against an order whose status is one of
    /// <paramref name="openStatuses"/>, refusing more than is left to pay.
    /// </summary>
    public static async Task<IResult> RecordAsync(
        NpgsqlDataSource dataSource,
        IRealtimeEventService realtime,
        Guid organizationId,
        Guid orderId,
        Guid userId,
        RecordPaymentRequest request,
        IReadOnlyCollection<string> openStatuses,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var method = request.Method?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!Methods.ContainsKey(method))
        {
            errors[nameof(request.Method)] = [$"Method must be one of: {string.Join(", ", Methods.Keys)}."];
        }

        if (request.Amount is not { } amount || amount <= 0 || decimal.Round(amount, 2) != amount)
        {
            errors[nameof(request.Amount)] = ["Enter an amount above zero with at most two decimals."];
            amount = 0;
        }

        var reference = EndpointHelpers.TrimOrNull(request.Reference);
        if (reference is { Length: > MaxReference })
        {
            errors[nameof(request.Reference)] = [$"Keep the reference to {MaxReference} characters."];
        }

        var notes = EndpointHelpers.TrimOrNull(request.Notes);
        if (notes is { Length: > MaxNotes })
        {
            errors[nameof(request.Notes)] = [$"Keep notes to {MaxNotes} characters."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        var (refused, newStatus) = await TakeAsync(
            conn, tx, organizationId, orderId, method, amount, NotesText(reference, notes), userId, openStatuses, cancellationToken,
            request.RiderHasIt);
        if (refused is not null)
        {
            return refused;
        }

        await tx.CommitAsync(cancellationToken);

        realtime.Publish(organizationId, GatewayPayments.PaymentEvent, new { orderId, linkStatus = (string?)null, paymentStatus = newStatus });
        var summary = await LoadSummaryAsync(dataSource, organizationId, orderId, cancellationToken);
        return Results.Ok(summary);
    }

    /// <summary>
    /// Checks a payment taken by hand against the order and saves it, in a transaction of the caller, who commits.
    /// Returns what's wrong, or the order's new payment status when that changed.
    /// </summary>
    /// <param name="riderHasIt">Cash stays with the order's rider, in a brand with its own, until they hand it over. Nothing else does.</param>
    internal static async Task<(IResult? Refused, string? NewStatus)> TakeAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        Guid orderId,
        string method,
        decimal amount,
        string? notes,
        Guid userId,
        IReadOnlyCollection<string> openStatuses,
        CancellationToken cancellationToken,
        bool riderHasIt = false)
    {
        string status;
        string paymentStatus;
        Guid? riderId;
        await using (var load = EndpointHelpers.Sql(conn, tx, """
            select status::text, payment_status::text, case when private.delivers_with_riders(organization_id) then assigned_driver_user_id end
            from public.sales_orders
            where id = @order_id and organization_id = @org_id
            for update
            """))
        {
            load.Parameters.AddWithValue("order_id", orderId);
            load.Parameters.AddWithValue("org_id", organizationId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return (EndpointHelpers.NotFound("Order not found."), null);
            }

            status = reader.GetString(0);
            paymentStatus = reader.GetString(1);
            riderId = reader.IsDBNull(2) ? null : reader.GetGuid(2);
        }

        if (!openStatuses.Contains(status))
        {
            return (Conflict(status switch
            {
                "cancelled" => "This order is cancelled, so it cannot be paid.",
                "draft" => "Confirm this order before taking payment for it.",
                _ => "This order can't take a payment here yet.",
            }), null);
        }

        if (paymentStatus is "paid" or "refunded" or "voided")
        {
            return (Conflict("This order is already settled."), null);
        }

        var due = await DueAsync(conn, tx, organizationId, orderId, cancellationToken);
        if (due <= 0)
        {
            return (Conflict("Nothing is left to pay on this order."), null);
        }

        if (amount > due)
        {
            return (EndpointHelpers.Invalid("Amount", $"Only {due:0.##} is left to pay on this order."), null);
        }

        await SavePaymentAsync(
            conn, tx, organizationId, orderId, method, amount, notes, userId, null, cancellationToken,
            riderId: riderHasIt && method == "cash" ? riderId : null);
        return (null, await RefreshStatusAsync(conn, tx, organizationId, orderId, cancellationToken));
    }

    /// <summary>
    /// Saves money taken by hand, on the order and on the customer's account. The caller has checked it, holds the order
    /// and commits, so a sale at a counter saves its payments together with everything else.
    /// </summary>
    /// <param name="method">One of <see cref="Methods"/>.</param>
    /// <param name="userId">Null when someone without an account took it, at a POS counter.</param>
    /// <param name="cashGiven">What the customer handed over in cash, when there was change.</param>
    /// <param name="paidAt">When they paid, if that was before now. A POS without internet sends its sales later.</param>
    /// <param name="qr">The Razorpay QR at a counter that it was paid with.</param>
    /// <param name="riderId">The brand's own rider who has the cash and brings it back.</param>
    internal static async Task SavePaymentAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        Guid orderId,
        string method,
        decimal amount,
        string? notes,
        Guid? userId,
        decimal? cashGiven,
        CancellationToken cancellationToken,
        DateTimeOffset? paidAt = null,
        PosUpiQr? qr = null,
        Guid? riderId = null)
    {
        await using var save = EndpointHelpers.Sql(conn, tx, """
            with link as (
                -- Money through Razorpay counts as paid by what it paid, as it does for links and checkouts.
                insert into public.payment_links
                    (organization_id, sales_order_id, connection_id, provider, kind, external_id, short_url, amount, amount_paid, currency,
                     status, expires_at, paid_at, gateway_live)
                select so.organization_id, so.id, (
                           select c.id from public.integration_connections c
                           where c.organization_id = so.organization_id and c.provider = @provider and c.credential_type = 'razorpay_keys'),
                       @provider, 'pos_qr', @external_id, @image_url, @amount, @amount, upper(btrim(so.currency)), 'paid', @expires_at, @qr_paid_at, @live
                from public.sales_orders so
                where so.id = @order_id and so.organization_id = @org_id and @provider is not null
            ), paid as (
                insert into public.payments
                    (organization_id, customer_id, sales_order_id, payment_number, payment_method, status, currency, amount,
                     amount_allocated, payment_date, reference_number, notes, updated_by_user_id, cash_given, created_at,
                     gateway_provider, gateway_transaction_id, gateway_fee, gateway_live, collected_by_user_id, collected_at)
                select so.organization_id, so.customer_id, so.id, @number, @type::public.payment_method_type, 'succeeded',
                       upper(btrim(so.currency)), @amount, 0, (coalesce(@paid_at, now()) at time zone coalesce(nullif(org.timezone, ''), 'UTC'))::date,
                       so.order_number, @notes, @user_id, @cash_given,
                       -- Not now(): two payments saved together keep the order they were taken in.
                       coalesce(@paid_at, now()) + (clock_timestamp() - now()),
                       @provider, @transaction_id, coalesce(@fee, 0), @live,
                       @rider_id, case when @rider_id is not null then clock_timestamp() end
                from public.sales_orders so
                join public.organizations org on org.id = so.organization_id
                where so.id = @order_id and so.organization_id = @org_id
                returning id, organization_id, customer_id, currency, amount, reference_number
            )
            insert into public.customer_account_ledger
                (organization_id, customer_id, entry_type, currency, debit_amount, credit_amount, payment_id, description, created_by_user_id)
            select p.organization_id, p.customer_id, 'payment_received', p.currency, 0, p.amount, p.id,
                   'Payment for ' || upper(p.reference_number) || ' received (' || @method || ')', @user_id
            from paid p
            """);
        save.Parameters.AddWithValue("number", qr is null
            ? $"manual-{Guid.NewGuid():N}"[..30]
            : GatewayPayments.PaymentNumber(GatewayPayments.Razorpay, qr.PaymentId!));
        save.Parameters.AddTyped("provider", NpgsqlDbType.Text, qr is null ? null : GatewayPayments.Razorpay);
        save.Parameters.AddTyped("transaction_id", NpgsqlDbType.Text, qr?.PaymentId);
        save.Parameters.AddTyped("external_id", NpgsqlDbType.Text, qr?.ExternalId);
        save.Parameters.AddTyped("image_url", NpgsqlDbType.Text, qr?.ImageUrl);
        save.Parameters.AddTyped("fee", NpgsqlDbType.Numeric, qr?.Fee);
        save.Parameters.AddTyped("live", NpgsqlDbType.Boolean, qr?.GatewayLive);
        save.Parameters.AddTyped("expires_at", NpgsqlDbType.TimestampTz, qr?.ExpiresAt.ToUniversalTime());
        save.Parameters.AddTyped("qr_paid_at", NpgsqlDbType.TimestampTz, qr?.PaidAt?.ToUniversalTime());
        save.Parameters.AddWithValue("type", Methods[method]);
        save.Parameters.AddWithValue("method", method);
        save.Parameters.AddWithValue("amount", amount);
        save.Parameters.AddTyped("notes", NpgsqlDbType.Text, notes);
        save.Parameters.AddTyped("user_id", NpgsqlDbType.Uuid, userId);
        save.Parameters.AddTyped("cash_given", NpgsqlDbType.Numeric, cashGiven);
        save.Parameters.AddTyped("rider_id", NpgsqlDbType.Uuid, riderId);
        save.Parameters.AddTyped("paid_at", NpgsqlDbType.TimestampTz, paidAt?.ToUniversalTime());
        save.Parameters.AddWithValue("order_id", orderId);
        save.Parameters.AddWithValue("org_id", organizationId);
        await save.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task<OrderPaymentsResponse?> LoadSummaryAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        decimal total;
        string currency;
        string paymentStatus;
        decimal paid;
        decimal due;
        decimal refunded;
        decimal reduced;
        await using (var head = new NpgsqlCommand($"""
            select so.total_amount, so.currency, so.payment_status::text, {PaidSql("so")}, {DueSql("so")}, so.refunded_amount, so.reduced_amount
            from public.sales_orders so
            where so.id = @order_id and so.organization_id = @org_id
            """, conn))
        {
            head.Parameters.AddWithValue("order_id", orderId);
            head.Parameters.AddWithValue("org_id", organizationId);
            await using var reader = await head.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            total = reader.GetDecimal(0);
            currency = reader.GetString(1).Trim();
            paymentStatus = reader.GetString(2);
            paid = reader.GetDecimal(3);
            due = reader.GetDecimal(4);
            refunded = reader.GetDecimal(5);
            reduced = reader.GetDecimal(6);
        }

        var payments = new List<OrderPaymentResponse>();
        await using (var list = new NpgsqlCommand("""
            select p.id, p.payment_number, p.payment_method::text, p.status::text, p.amount, p.currency, p.payment_date,
                   p.gateway_provider, p.notes, p.created_at,
                   coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1)),
                   coalesce(nullif(btrim(rm.display_name), ''), split_part(ru.email, '@', 1))
            from public.payments p
            left join lateral (
                select l.created_by_user_id from public.customer_account_ledger l
                where l.payment_id = p.id and l.entry_type = 'payment_received'
                order by l.posted_at limit 1) l on true
            left join auth.users u on u.id = coalesce(l.created_by_user_id, p.updated_by_user_id)
            left join public.organization_memberships m on m.organization_id = p.organization_id and m.user_id = u.id
            left join auth.users ru on ru.id = p.collected_by_user_id
            left join public.organization_memberships rm on rm.organization_id = p.organization_id and rm.user_id = ru.id
            where p.organization_id = @org_id and p.sales_order_id = @order_id
            order by p.created_at desc
            limit 50
            """, conn))
        {
            list.Parameters.AddWithValue("order_id", orderId);
            list.Parameters.AddWithValue("org_id", organizationId);
            await using var reader = await list.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
                payments.Add(new OrderPaymentResponse(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    MethodCode(reader.GetString(2)),
                    reader.GetString(3),
                    reader.GetDecimal(4),
                    reader.GetString(5).Trim(),
                    reader.GetFieldValue<DateOnly>(6),
                    Text(7),
                    Text(8),
                    reader.GetFieldValue<DateTimeOffset>(9),
                    Text(10),
                    Text(11)));
            }
        }

        return new OrderPaymentsResponse(orderId, currency, total, paid, Math.Max(due, 0m), paymentStatus, payments)
        {
            RefundedAmount = refunded,
            ReducedAmount = reduced,
            ToRefund = Math.Max(-due, 0m),
            Refunds = await LoadRefundsAsync(conn, organizationId, orderId, Math.Max(-due, 0m), cancellationToken),
        };
    }

    private static async Task<IReadOnlyList<OrderRefundResponse>> LoadRefundsAsync(
        NpgsqlConnection conn, Guid organizationId, Guid orderId, decimal toRefund, CancellationToken cancellationToken)
    {
        await using var load = new NpgsqlCommand("""
            select r.id, r.amount, r.reduced_by, r.source, r.reason, r.note, r.created_at,
                   coalesce(btrim(s.name), nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1)), private.can_undo_refund(r.id),
                   (select upper(n.credit_note_number) from public.credit_notes n
                    where n.refund_id = r.id and n.organization_id = r.organization_id and n.status = 'issued'),
                   btrim(c.name), btrim(a.name)
            from public.order_refunds r
            left join public.pos_staff s on s.id = r.pos_staff_id and s.organization_id = r.organization_id
            left join public.pos_staff a on a.id = r.pos_approved_by and a.organization_id = r.organization_id
            left join public.pos_counters c on c.id = r.pos_counter_id and c.organization_id = r.organization_id
            left join auth.users u on u.id = r.created_by
            left join public.organization_memberships m on m.organization_id = r.organization_id and m.user_id = u.id
            -- One that was undone never happened. The order's history still has it.
            where r.sales_order_id = @order_id and r.organization_id = @org_id and r.undone_at is null
            order by r.created_at desc, r.id;

            select i.refund_id, i.sales_order_line_id, i.product_id, i.line_kind, i.product_name, i.product_sku, i.quantity, i.amount,
                   i.tax_amount, i.came_back, i.put_in_stock, l.unit
            from public.order_refund_items i
            join public.order_refunds r on r.id = i.refund_id and r.organization_id = i.organization_id
            left join public.sales_order_lines l on l.id = i.sales_order_line_id and l.organization_id = i.organization_id
            where r.sales_order_id = @order_id and r.organization_id = @org_id
            order by i.line_kind = 'delivery_fee', i.product_name, i.id;

            select p.refund_id, p.id, p.method, p.hand_method, paid.payment_method::text, p.amount, p.status, p.gateway_live is false, p.error,
                   p.gateway_refund_id, p.replaced_by is not null, p.created_at, p.settled_at
            from public.order_refund_payments p
            join public.order_refunds r on r.id = p.refund_id and r.organization_id = p.organization_id
            left join public.payments paid on paid.id = p.payment_id and paid.organization_id = p.organization_id
            where r.sales_order_id = @order_id and r.organization_id = @org_id
            order by p.created_at, p.id;
            """, conn);
        load.Parameters.AddTyped("order_id", NpgsqlDbType.Uuid, orderId).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        var refunds = new List<OrderRefundResponse>();
        while (await reader.ReadAsync(cancellationToken))
        {
            refunds.Add(new OrderRefundResponse(
                reader.GetGuid(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetString(3), Text(4), Text(5),
                reader.GetFieldValue<DateTimeOffset>(6), Text(7), [], [])
            {
                CanUndo = reader.GetBoolean(8),
                CreditNote = Text(9),
                Counter = Text(10),
                ApprovedBy = Text(11),
            });
        }

        var items = new List<(Guid Refund, OrderRefundItemResponse Item)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add((reader.GetGuid(0), new OrderRefundItemResponse(
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetInt32(6),
                reader.GetDecimal(7),
                reader.GetDecimal(8),
                reader.IsDBNull(9) ? null : reader.GetBoolean(9),
                reader.GetBoolean(10),
                Text(11))));
        }

        var parts = new List<(Guid Refund, OrderRefundPartResponse Part)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            parts.Add((reader.GetGuid(0), new OrderRefundPartResponse(
                reader.GetGuid(1),
                reader.GetString(2),
                Text(3),
                Text(4) is { } paidWith ? MethodCode(paidWith) : null,
                reader.GetDecimal(5),
                reader.GetString(6),
                !reader.IsDBNull(7) && reader.GetBoolean(7),
                Text(8),
                Text(9),
                reader.GetBoolean(10),
                reader.GetString(6) == RefundStates.Failed && !reader.GetBoolean(10) && reader.GetDecimal(5) <= toRefund,
                reader.GetFieldValue<DateTimeOffset>(11),
                reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12))));
        }

        return refunds.Select(refund => refund with
        {
            Items = items.Where(i => i.Refund == refund.Id).Select(i => i.Item).ToList(),
            Parts = parts.Where(p => p.Refund == refund.Id).Select(p => p.Part).ToList(),
        }).ToList();
    }

    /// <summary>The app-facing method for a stored <c>payment_method_type</c>.</summary>
    public static string MethodCode(string methodType) => methodType switch
    {
        "cash" => "cash",
        "digital_wallet" => "upi",
        "credit_card" => "card",
        "bank_transfer_ach" or "wire_transfer" => "bank_transfer",
        "check" => "cheque",
        _ => "other",
    };

    private static string? NotesText(string? reference, string? notes) =>
        (reference, notes) switch
        {
            (null, null) => null,
            (null, _) => notes,
            (_, null) => $"Ref {reference}",
            _ => $"Ref {reference}. {notes}",
        };

    private static IResult Conflict(string detail) =>
        Results.Problem(detail, statusCode: StatusCodes.Status409Conflict, title: "Cannot take payment");
}

public static class OrderPaymentEndpoints
{
    /// <summary>The office can record a payment on any order past draft that is not cancelled.</summary>
    private static readonly string[] OfficeStatuses =
        ["confirmed", "in_preparation", "packed", "out_for_delivery", "delivered"];

    public static IEndpointRouteBuilder MapOrderPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/orders/{orderId:guid}/payments").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            Guid orderId,
            HttpContext http,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            if (!await InScopeAsync(http, dataSource, orgId, orderId, cancellationToken))
            {
                return EndpointHelpers.NotFound("Order not found.");
            }

            return await OrderPayments.LoadSummaryAsync(dataSource, orgId, orderId, cancellationToken) is { } summary
                ? Results.Ok(summary)
                : EndpointHelpers.NotFound("Order not found.");
        })
        .WithName("ListOrderPayments")
        .RequirePermission("orders:view");

        group.MapPost("/", async (
            Guid orderId,
            RecordPaymentRequest request,
            HttpContext http,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            if (caller.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            var orgId = tenant.FarmId.Value;
            if (!await InScopeAsync(http, dataSource, orgId, orderId, cancellationToken))
            {
                return EndpointHelpers.NotFound("Order not found.");
            }

            return await OrderPayments.RecordAsync(dataSource, realtime, orgId, orderId, userId, request, OfficeStatuses, cancellationToken);
        })
        .WithName("RecordOrderPayment")
        .RequirePermission("orders:edit")
        .WithIdempotency();

        return app;
    }

    private static async Task<bool> InScopeAsync(HttpContext http, NpgsqlDataSource dataSource, Guid orgId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand(
            "select facility_id from public.sales_orders where id = @order_id and organization_id = @org_id");
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is Guid facilityId
            && (await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(facilityId);
    }
}

/// <param name="Amount">Major units, in the order's currency.</param>
/// <param name="Method">cash, upi, card, bank_transfer, cheque or other.</param>
/// <param name="Reference">A UPI or card reference, if the customer shows one.</param>
/// <param name="RiderHasIt">The cash is with the order's rider, who brings it back later.</param>
public sealed record RecordPaymentRequest(decimal? Amount, string? Method, string? Reference, string? Notes, bool RiderHasIt = false);

/// <param name="TakenBy">The brand's own rider who took this cash at the door.</param>
public sealed record OrderPaymentResponse(
    Guid Id,
    string PaymentNumber,
    string Method,
    string Status,
    decimal Amount,
    string Currency,
    DateOnly PaymentDate,
    string? Gateway,
    string? Notes,
    DateTimeOffset CreatedAt,
    string? RecordedBy,
    string? TakenBy = null);

/// <param name="AmountPaid">What the customer paid, before refunds.</param>
/// <param name="BalanceDue">What they still owe, after refunds.</param>
public sealed record OrderPaymentsResponse(
    Guid OrderId,
    string Currency,
    decimal TotalAmount,
    decimal AmountPaid,
    decimal BalanceDue,
    string PaymentStatus,
    IReadOnlyList<OrderPaymentResponse> Payments)
{
    /// <summary>Money given back, with what is on its way.</summary>
    public decimal RefundedAmount { get; init; }

    /// <summary>How much less the order is worth than <see cref="TotalAmount"/>.</summary>
    public decimal ReducedAmount { get; init; }

    /// <summary>What the brand holds and shouldn't: paid too much, or for an order that was cancelled.</summary>
    public decimal ToRefund { get; init; }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<OrderRefundResponse> Refunds { get; init; } = [];
}

/// <param name="Amount">The money that goes back. 0 when they hadn't paid yet.</param>
/// <param name="ReducedBy">How much less the order is worth.</param>
/// <param name="Source">staff, or razorpay or shopify when it was made there.</param>
/// <param name="Reason">One of <see cref="RefundReasons"/>. Null when it wasn't made here.</param>
/// <param name="By">The staff member who made it.</param>
public sealed record OrderRefundResponse(
    Guid Id,
    decimal Amount,
    decimal ReducedBy,
    string Source,
    string? Reason,
    string? Note,
    DateTimeOffset CreatedAt,
    string? By,
    IReadOnlyList<OrderRefundItemResponse> Items,
    IReadOnlyList<OrderRefundPartResponse> Parts)
{
    /// <summary>
    /// If it was recorded by mistake, all of it can still be undone: the price goes back up, and its credit note is
    /// cancelled.
    /// </summary>
    public bool CanUndo { get; init; }

    /// <summary>The number of the credit note that was made for it.</summary>
    public string? CreditNote { get; init; }

    /// <summary>The counter it was made at. Null when it was made on the order's page.</summary>
    public string? Counter { get; init; }

    /// <summary>The manager who approved it at the counter. Null when nobody had to.</summary>
    public string? ApprovedBy { get; init; }
}

/// <param name="LineId">Null once the whole line came off the order.</param>
/// <param name="Kind">product or delivery_fee.</param>
/// <param name="CameBack">Null when it was never sent.</param>
/// <param name="Unit">g or ml when it was weighed. <paramref name="Quantity"/> is then in that.</param>
public sealed record OrderRefundItemResponse(
    Guid? LineId,
    Guid? ProductId,
    string Kind,
    string Name,
    string Sku,
    int Quantity,
    decimal Amount,
    decimal TaxAmount,
    bool? CameBack,
    bool PutInStock,
    string? Unit = null);

/// <param name="Method">razorpay, shopify or by_hand.</param>
/// <param name="HandMethod">How staff gave it back.</param>
/// <param name="PaidWith">How the customer had paid it. Null when nobody knows.</param>
/// <param name="Status">waiting (we're checking with Razorpay), on_its_way, refunded, failed or taken_back.</param>
/// <param name="Error">Why it failed, in Razorpay's words.</param>
/// <param name="GatewayRefundId">Razorpay's number for it.</param>
/// <param name="TriedAgain">It failed, and a later part took its place.</param>
/// <param name="CanTryAgain">It failed, and its money hasn't gone back another way since.</param>
/// <param name="SettledAt">When it was refunded, failed or taken back.</param>
public sealed record OrderRefundPartResponse(
    Guid Id,
    string Method,
    string? HandMethod,
    string? PaidWith,
    decimal Amount,
    string Status,
    bool Test,
    string? Error,
    string? GatewayRefundId,
    bool TriedAgain,
    bool CanTryAgain,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SettledAt);
