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

    public static async Task<decimal> PaidSoFarAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select {PaidSql("so")}
            from public.sales_orders so
            where so.id = @order_id and so.organization_id = @org_id
            """, conn, tx);
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is decimal paid ? paid : 0m;
    }

    /// <summary>
    /// Moves a pending or partly paid order to partially_paid or paid from what has been paid.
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
                select so.id, {PaidSql("so")} as paid
                from public.sales_orders so
                where so.id = @order_id and so.organization_id = @org_id
            )
            update public.sales_orders so
            set payment_status = case
                    when totals.paid >= so.total_amount then 'paid'::public.order_payment_status
                    else 'partially_paid'::public.order_payment_status end
            from totals
            where so.id = totals.id
              and totals.paid > 0
              and so.payment_status in ('pending', 'partially_paid')
              and so.payment_status <> case
                    when totals.paid >= so.total_amount then 'paid'::public.order_payment_status
                    else 'partially_paid'::public.order_payment_status end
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
        if (!Methods.TryGetValue(method, out var methodType))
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
        string status;
        string paymentStatus;
        decimal total;
        await using (var load = EndpointHelpers.Sql(conn, tx, """
            select status::text, payment_status::text, total_amount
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
                return EndpointHelpers.NotFound("Order not found.");
            }

            status = reader.GetString(0);
            paymentStatus = reader.GetString(1);
            total = reader.GetDecimal(2);
        }

        if (!openStatuses.Contains(status))
        {
            return Conflict(status switch
            {
                "cancelled" => "This order is cancelled, so it cannot be paid.",
                "draft" => "Confirm this order before taking payment for it.",
                _ => "This order can't take a payment here yet.",
            });
        }

        if (paymentStatus is "paid" or "refunded" or "voided")
        {
            return Conflict("This order is already settled.");
        }

        var due = total - await PaidSoFarAsync(conn, tx, organizationId, orderId, cancellationToken);
        if (due <= 0)
        {
            return Conflict("Nothing is left to pay on this order.");
        }

        if (amount > due)
        {
            return EndpointHelpers.Invalid(nameof(request.Amount), $"Only {due:0.##} is left to pay on this order.");
        }

        Guid paymentId;
        await using (var insert = EndpointHelpers.Sql(conn, tx, """
            insert into public.payments
                (organization_id, customer_id, sales_order_id, payment_number, payment_method, status, currency, amount,
                 amount_allocated, payment_date, reference_number, notes, updated_by_user_id)
            select so.organization_id, so.customer_id, so.id, @number, @method::public.payment_method_type, 'succeeded',
                   upper(btrim(so.currency)), @amount, 0, (now() at time zone coalesce(nullif(org.timezone, ''), 'UTC'))::date,
                   so.order_number, @notes, @user_id
            from public.sales_orders so
            join public.organizations org on org.id = so.organization_id
            where so.id = @order_id and so.organization_id = @org_id
            returning id
            """))
        {
            insert.Parameters.AddWithValue("number", $"manual-{Guid.NewGuid():N}"[..30]);
            insert.Parameters.AddWithValue("method", methodType!);
            insert.Parameters.AddWithValue("amount", amount);
            insert.Parameters.AddTyped("notes", NpgsqlDbType.Text, NotesText(reference, notes));
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("order_id", orderId);
            insert.Parameters.AddWithValue("org_id", organizationId);
            paymentId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }

        await using (var ledger = EndpointHelpers.Sql(conn, tx, """
            insert into public.customer_account_ledger
                (organization_id, customer_id, entry_type, currency, debit_amount, credit_amount, payment_id, description, created_by_user_id)
            select p.organization_id, p.customer_id, 'payment_received', p.currency, 0, p.amount, p.id,
                   'Payment for ' || upper(so.order_number) || ' received (' || @method || ')', @user_id
            from public.payments p
            join public.sales_orders so on so.id = p.sales_order_id
            where p.id = @payment_id
            """))
        {
            ledger.Parameters.AddWithValue("method", method);
            ledger.Parameters.AddWithValue("user_id", userId);
            ledger.Parameters.AddWithValue("payment_id", paymentId);
            await ledger.ExecuteNonQueryAsync(cancellationToken);
        }

        var newStatus = await RefreshStatusAsync(conn, tx, organizationId, orderId, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        realtime.Publish(organizationId, GatewayPayments.PaymentEvent, new { orderId, linkStatus = (string?)null, paymentStatus = newStatus });
        var summary = await LoadSummaryAsync(dataSource, organizationId, orderId, cancellationToken);
        return Results.Ok(summary);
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
        await using (var head = new NpgsqlCommand($"""
            select so.total_amount, so.currency, so.payment_status::text, {PaidSql("so")}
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
        }

        var payments = new List<OrderPaymentResponse>();
        await using (var list = new NpgsqlCommand("""
            select p.id, p.payment_number, p.payment_method::text, p.status::text, p.amount, p.currency, p.payment_date,
                   p.gateway_provider, p.notes, p.created_at,
                   coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1))
            from public.payments p
            left join lateral (
                select l.created_by_user_id from public.customer_account_ledger l
                where l.payment_id = p.id and l.entry_type = 'payment_received'
                order by l.posted_at limit 1) l on true
            left join auth.users u on u.id = coalesce(l.created_by_user_id, p.updated_by_user_id)
            left join public.organization_memberships m on m.organization_id = p.organization_id and m.user_id = u.id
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
                    Text(10)));
            }
        }

        return new OrderPaymentsResponse(orderId, currency, total, paid, Math.Max(total - paid, 0m), paymentStatus, payments);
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
public sealed record RecordPaymentRequest(decimal? Amount, string? Method, string? Reference, string? Notes);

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
    string? RecordedBy);

public sealed record OrderPaymentsResponse(
    Guid OrderId,
    string Currency,
    decimal TotalAmount,
    decimal AmountPaid,
    decimal BalanceDue,
    string PaymentStatus,
    IReadOnlyList<OrderPaymentResponse> Payments);
