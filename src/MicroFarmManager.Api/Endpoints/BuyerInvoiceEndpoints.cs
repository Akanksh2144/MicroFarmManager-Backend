using System.Security.Claims;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The invoices a farm issued a buyer (one per delivered order, created by the
/// database when the order is marked delivered). Buyers pay them through the order's
/// checkout, or report a UPI payment that the farm then confirms or rejects.
/// </summary>
public static class BuyerInvoiceEndpoints
{
    public const string ReportEvent = "buyer.payment_report";
    public const string AlertType = "buyer_payment_report";

    public static class Statuses
    {
        public const string Due = "due";
        public const string Overdue = "overdue";
        public const string Reported = "reported";
        public const string Paid = "paid";
    }

    public sealed record ReportPaymentRequest(decimal? Amount, string? Reference);

    public sealed record RejectReportRequest(string? Reason);

    public static IEndpointRouteBuilder MapBuyerInvoiceEndpoints(this IEndpointRouteBuilder app)
    {
        var buyer = app.MapGroup("/api/v1/buyer/invoices").RequireAuthorization();
        buyer.MapGet("/", ListMineAsync).WithName("ListMyInvoices");
        buyer.MapGet("/{id:guid}", GetMineAsync).WithName("GetMyInvoice");
        buyer.MapPost("/{id:guid}/report-payment", ReportPaymentAsync).WithName("ReportInvoicePayment");

        var farm = app.MapGroup("/api/v1/payment-reports").RequireAuthorization().RequireActiveMember();
        farm.MapGet("/", ListReportsAsync)
            .WithName("ListPaymentReports")
            .RequirePermission("orders:view");
        farm.MapPost("/{id:guid}/confirm", ConfirmReportAsync)
            .WithName("ConfirmPaymentReport")
            .RequirePermission("orders:edit");
        farm.MapPost("/{id:guid}/reject", RejectReportAsync)
            .WithName("RejectPaymentReport")
            .RequirePermission("orders:edit");

        return app;
    }

    /// <summary>Who sees and pays invoices: admins, accounts, and outlet managers for their own outlets.</summary>
    public static bool CanSeeMoney(BuyerMembership member) =>
        member.Role is BuyerAccess.Roles.Admin or BuyerAccess.Roles.Accounts or BuyerAccess.Roles.OutletManager;

    // ---------------------------------------------------------------------------- buyer

    private static async Task<IResult> ListMineAsync(
        Guid? farmId,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : BuyerAccess.NoBusiness();
        }

        if (!CanSeeMoney(member))
        {
            return BuyerAccess.NotAllowed("Invoices are for admins, accounts and outlet managers.");
        }

        return Results.Ok(await LoadForBuyerAsync(conn, null, member, null, farmId, cancellationToken));
    }

    private static async Task<IResult> GetMineAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : BuyerAccess.NoBusiness();
        }

        if (!CanSeeMoney(member))
        {
            return BuyerAccess.NotAllowed("Invoices are for admins, accounts and outlet managers.");
        }

        return (await LoadForBuyerAsync(conn, null, member, id, null, cancellationToken)).FirstOrDefault() is { } invoice
            ? Results.Ok(invoice)
            : NotFound();
    }

    private static async Task<IResult> ReportPaymentAsync(
        Guid id,
        [FromBody] ReportPaymentRequest? request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var reference = EndpointHelpers.TrimOrNull(request?.Reference);
        if (reference is { Length: > 100 })
        {
            return EndpointHelpers.Invalid("reference", "Keep the UPI reference under 100 characters.");
        }

        if (request?.Amount is { } asked && asked <= 0)
        {
            return EndpointHelpers.Invalid("amount", "Report an amount above zero.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : BuyerAccess.NoBusiness();
        }

        if (!CanSeeMoney(member))
        {
            return BuyerAccess.NotAllowed("Ask an admin or accounts to report the payment.");
        }

        Guid orgId;
        string number, currency, status;
        decimal balance;
        Guid? locationId;
        await using (var load = EndpointHelpers.Sql(conn, tx, """
            select i.organization_id, i.invoice_number, i.currency, i.status::text, i.balance_due, bo.buyer_location_id
            from public.invoices i
            join public.buyer_orders bo on bo.sales_order_id = i.sales_order_id and bo.organization_id = i.organization_id
            where i.id = @id and bo.buyer_business_id = @business_id
            for update of i
            """))
        {
            load.Parameters.AddWithValue("id", id);
            load.Parameters.AddWithValue("business_id", member.BusinessId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return NotFound();
            }

            (orgId, number, currency, status, balance) =
                (reader.GetGuid(0), reader.GetString(1), reader.GetString(2).Trim(), reader.GetString(3), reader.GetDecimal(4));
            locationId = reader.IsDBNull(5) ? null : reader.GetGuid(5);
        }

        if (locationId is { } location && !BuyerAccess.Covers(member.LocationIds, location))
        {
            return BuyerAccess.NotAllowed("You can only report payments for your own outlets.");
        }

        if (status is not ("issued" or "partially_paid" or "overdue") || balance <= 0)
        {
            return Results.Problem("This invoice is already paid.", statusCode: StatusCodes.Status409Conflict, title: "Already paid");
        }

        var amount = decimal.Round(request?.Amount ?? balance, 2);
        if (amount > balance)
        {
            return EndpointHelpers.Invalid("amount", $"This invoice has {Money(balance, currency)} left to pay.");
        }

        var name = await MemberNameAsync(conn, tx, member.MemberId, cancellationToken);
        Guid reportId;
        try
        {
            await using var insert = EndpointHelpers.Sql(conn, tx, """
                insert into public.invoice_payment_reports
                    (organization_id, invoice_id, buyer_business_id, reported_by, reported_by_name, amount, reference)
                values (@org_id, @invoice_id, @business_id, @by, @name, @amount, @reference)
                returning id
                """);
            insert.Parameters.AddWithValue("org_id", orgId);
            insert.Parameters.AddWithValue("invoice_id", id);
            insert.Parameters.AddWithValue("business_id", member.BusinessId);
            insert.Parameters.AddTyped("by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
            insert.Parameters.AddText("name", name);
            insert.Parameters.AddWithValue("amount", amount);
            insert.Parameters.AddText("reference", reference);
            reportId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Problem(
                "You already reported a payment for this invoice. The farm confirms it in their app.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Already reported");
        }

        var title = BuyerOutlets.Clip($"{member.BusinessName} paid {number.ToUpperInvariant()} by UPI", 255);
        var message = $"{Money(amount, currency)}" + (reference is null ? "" : $", reference {reference}") + ". Check it arrived, then confirm or reject.";
        var (alertId, at) = await RaiseAlertAsync(conn, tx, orgId, reportId, title, message, cancellationToken);
        var invoice = (await LoadForBuyerAsync(conn, tx, member, id, null, cancellationToken)).Single();
        await tx.CommitAsync(cancellationToken);

        realtime.Publish(orgId, AlertCreatedEvent.EventType, AlertCreatedEvent.Create(alertId, null, AlertType, "info", title, message, AlertType, reportId, at));
        realtime.Publish(orgId, ReportEvent, new { reportId, invoiceId = id, status = "pending" });
        return Results.Ok(invoice);
    }

    // ---------------------------------------------------------------------------- farm

    private static async Task<IResult> ListReportsAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand("""
            select r.id, r.invoice_id, i.invoice_number, i.sales_order_id, so.order_number, i.customer_id, c.name, b.name,
                   coalesce(bl.name, cl.name), r.amount, i.balance_due, i.currency, r.reference, r.reported_by_name, r.created_at
            from public.invoice_payment_reports r
            join public.invoices i on i.id = r.invoice_id and i.organization_id = r.organization_id
            join public.customers c on c.id = i.customer_id
            join public.buyer_businesses b on b.id = r.buyer_business_id
            left join public.sales_orders so on so.id = i.sales_order_id
            left join public.buyer_orders bo on bo.sales_order_id = i.sales_order_id
            left join public.buyer_locations bl on bl.id = bo.buyer_location_id
            left join public.customer_locations cl on cl.id = i.customer_location_id
            where r.organization_id = @org_id and r.status = 'pending'
            order by r.created_at
            limit 100
            """, conn);
        cmd.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
        var list = new List<FarmPaymentReportResponse>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new FarmPaymentReportResponse(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2).ToUpperInvariant(),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetString(4).ToUpperInvariant(),
                reader.GetGuid(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetDecimal(9),
                reader.GetDecimal(10),
                reader.GetString(11).Trim(),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.GetFieldValue<DateTimeOffset>(14)));
        }

        return Results.Ok(list);
    }

    private static async Task<IResult> ConfirmReportAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await LockReportAsync(conn, tx, id, orgId, cancellationToken) is not { } report)
        {
            return EndpointHelpers.NotFound("No payment report with that id.");
        }

        if (report.Status != "pending")
        {
            return Settled(report.Status);
        }

        Guid paymentId;
        await using (var pay = EndpointHelpers.Sql(conn, tx, """
            insert into public.payments
                (organization_id, customer_id, sales_order_id, payment_number, payment_method, status, currency, amount,
                 payment_date, reference_number, notes)
            select i.organization_id, i.customer_id, i.sales_order_id, @number, 'digital_wallet', 'succeeded', i.currency, @amount,
                   (now() at time zone coalesce(nullif(o.timezone, ''), 'UTC'))::date, coalesce(@reference, i.invoice_number),
                   'UPI payment reported in the buyer app'
            from public.invoices i
            join public.organizations o on o.id = i.organization_id
            where i.id = @invoice_id and i.organization_id = @org_id
            returning id
            """))
        {
            pay.Parameters.AddWithValue("number", $"upi-{id:N}");
            pay.Parameters.AddWithValue("amount", report.Amount);
            pay.Parameters.AddText("reference", report.Reference);
            pay.Parameters.AddWithValue("invoice_id", report.InvoiceId);
            pay.Parameters.AddWithValue("org_id", orgId);
            paymentId = (Guid)(await pay.ExecuteScalarAsync(cancellationToken))!;
        }

        await using (var ledger = EndpointHelpers.Sql(conn, tx, """
            insert into public.customer_account_ledger
                (organization_id, customer_id, entry_type, currency, debit_amount, credit_amount, payment_id, description, created_by_user_id)
            select p.organization_id, p.customer_id, 'payment_received', p.currency, 0, p.amount, p.id,
                   'UPI payment for ' || upper(@invoice_number) || ' confirmed', @by
            from public.payments p where p.id = @payment_id
            """))
        {
            ledger.Parameters.AddWithValue("invoice_number", report.InvoiceNumber);
            ledger.Parameters.AddTyped("by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
            ledger.Parameters.AddWithValue("payment_id", paymentId);
            await ledger.ExecuteNonQueryAsync(cancellationToken);
        }

        await DecideAsync(conn, tx, id, "confirmed", null, paymentId, OrganizationAuthorization.CallerId(user), cancellationToken);
        await DismissAlertAsync(conn, tx, orgId, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        realtime.Publish(orgId, ReportEvent, new { reportId = id, invoiceId = report.InvoiceId, status = "confirmed" });
        if (report.OrderId is { } orderId)
        {
            realtime.Publish(orgId, GatewayPayments.PaymentEvent, new { orderId, linkStatus = (string?)null, paymentStatus = (string?)null });
        }

        return Results.Ok(new { status = "confirmed", paymentId });
    }

    private static async Task<IResult> RejectReportAsync(
        Guid id,
        [FromBody] RejectReportRequest? request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var reason = EndpointHelpers.TrimOrNull(request?.Reason);
        if (reason is { Length: > 300 })
        {
            return EndpointHelpers.Invalid("reason", "Keep the reason under 300 characters.");
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await LockReportAsync(conn, tx, id, orgId, cancellationToken) is not { } report)
        {
            return EndpointHelpers.NotFound("No payment report with that id.");
        }

        if (report.Status != "pending")
        {
            return Settled(report.Status);
        }

        await DecideAsync(conn, tx, id, "rejected", reason, null, OrganizationAuthorization.CallerId(user), cancellationToken);
        await DismissAlertAsync(conn, tx, orgId, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        realtime.Publish(orgId, ReportEvent, new { reportId = id, invoiceId = report.InvoiceId, status = "rejected" });
        return Results.Ok(new { status = "rejected" });
    }

    // ---------------------------------------------------------------------------- helpers

    /// <summary>The business's invoices at the outlets the caller covers, newest first.</summary>
    public static async Task<List<BuyerInvoiceResponse>> LoadForBuyerAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, BuyerMembership member, Guid? id, Guid? farmId, CancellationToken cancellationToken)
    {
        var invoices = new List<BuyerInvoiceResponse>();
        await using (var cmd = new NpgsqlCommand($"""
            select i.id, i.invoice_number, i.organization_id, o.name, bo.buyer_location_id, coalesce(bl.name, cl.name),
                   i.sales_order_id, so.order_number, i.invoice_date, i.due_date, i.currency, i.total_amount, i.amount_credited,
                   i.amount_paid, i.balance_due, i.status::text, i.paid_at, i.payment_terms_summary,
                   (now() at time zone coalesce(nullif(o.timezone, ''), 'UTC'))::date,
                   last_pay.via,
                   rep.status, rep.amount, rep.reference, rep.created_at, rep.decline_reason,
                   {BuyerCatalogEndpoints.PaymentProvidersSql("i.organization_id")},
                   o.upi_id
            from public.invoices i
            join public.buyer_orders bo on bo.sales_order_id = i.sales_order_id and bo.organization_id = i.organization_id
            join public.organizations o on o.id = i.organization_id
            left join public.sales_orders so on so.id = i.sales_order_id
            left join public.buyer_locations bl on bl.id = bo.buyer_location_id
            left join public.customer_locations cl on cl.id = i.customer_location_id
            left join lateral (
                select case when p.gateway_provider = 'razorpay' then 'Razorpay'
                            when p.gateway_provider = 'stripe' then 'Stripe'
                            when p.payment_method = 'digital_wallet' then 'UPI'
                            when p.payment_method = 'cash' then 'Cash'
                            when p.payment_method in ('bank_transfer_ach', 'wire_transfer') then 'Bank transfer'
                            else 'Recorded by the farm' end
                       || case when p.gateway_provider is not null and p.payment_method = 'digital_wallet' then ' · UPI'
                               when p.gateway_provider is not null and p.payment_method = 'credit_card' then ' · Card'
                               when p.gateway_provider is not null and p.payment_method = 'bank_transfer_ach' then ' · Netbanking'
                               when p.gateway_provider is null and p.payment_method = 'digital_wallet' then ' · confirmed by the farm'
                               else '' end as via
                from public.invoice_payments ip
                join public.payments p on p.id = ip.payment_id
                where ip.invoice_id = i.id
                order by ip.applied_at desc
                limit 1
            ) last_pay on true
            left join lateral (
                select r.status, r.amount, r.reference, r.created_at, r.decline_reason
                from public.invoice_payment_reports r
                where r.invoice_id = i.id and r.status in ('pending', 'rejected')
                order by r.created_at desc
                limit 1
            ) rep on true
            where bo.buyer_business_id = @business_id
              and i.status in ('issued', 'partially_paid', 'overdue', 'paid')
              and (cardinality(@locations) = 0 or bo.buyer_location_id = any(@locations))
              and (@id::uuid is null or i.id = @id)
              and (@farm_id::uuid is null or i.organization_id = @farm_id)
            order by i.invoice_date desc, i.created_at desc
            limit 200
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("business_id", member.BusinessId);
            cmd.Parameters.AddWithValue("locations", member.LocationIds);
            cmd.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id);
            cmd.Parameters.AddTyped("farm_id", NpgsqlDbType.Uuid, farmId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var balance = reader.GetDecimal(14);
                var dbStatus = reader.GetString(15);
                var dueOn = reader.GetFieldValue<DateOnly>(9);
                var today = reader.GetFieldValue<DateOnly>(18);
                var reportStatus = reader.IsDBNull(20) ? null : reader.GetString(20);
                var open = dbStatus != "paid" && balance > 0;
                var status = !open ? Statuses.Paid
                    : reportStatus == "pending" ? Statuses.Reported
                    : dbStatus == "overdue" || dueOn < today ? Statuses.Overdue
                    : Statuses.Due;
                var providers = reader.GetFieldValue<string[]>(25);
                invoices.Add(new BuyerInvoiceResponse(
                    reader.GetGuid(0),
                    reader.GetString(1).ToUpperInvariant(),
                    reader.GetGuid(2),
                    reader.GetString(3),
                    reader.GetGuid(4),
                    reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetGuid(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7).ToUpperInvariant(),
                    reader.GetFieldValue<DateOnly>(8),
                    dueOn,
                    reader.GetString(10).Trim(),
                    reader.GetDecimal(11),
                    reader.GetDecimal(12),
                    reader.GetDecimal(13),
                    balance,
                    status,
                    reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16),
                    open ? null : reader.IsDBNull(19) ? null : reader.GetString(19),
                    reader.IsDBNull(17) ? null : reader.GetString(17),
                    reportStatus is null || !open
                        ? null
                        : new BuyerPaymentReportResponse(
                            reportStatus,
                            reader.GetDecimal(21),
                            reader.IsDBNull(22) ? null : reader.GetString(22),
                            reader.GetFieldValue<DateTimeOffset>(23),
                            reader.IsDBNull(24) ? null : reader.GetString(24)),
                    open && reportStatus != "pending" && providers.Length > 0 && balance >= 1m,
                    providers,
                    [],
                    reader.IsDBNull(26) ? null : reader.GetString(26)));
            }
        }

        if (invoices.Count == 0)
        {
            return invoices;
        }

        var lines = invoices.ToDictionary(i => i.Id, _ => new List<BuyerInvoiceLineResponse>());
        await using (var cmd = new NpgsqlCommand("""
            select invoice_id, product_id, description, quantity, round(unit_price * (1 - discount_percent / 100), 2), line_total,
                   price_includes_tax
            from public.invoice_lines
            where invoice_id = any(@ids)
            order by invoice_id, line_number
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("ids", lines.Keys.ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lines[reader.GetGuid(0)].Add(new BuyerInvoiceLineResponse(
                    reader.IsDBNull(1) ? null : reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetDecimal(3),
                    reader.GetDecimal(4),
                    reader.GetDecimal(5),
                    reader.GetBoolean(6)));
            }
        }

        return invoices.Select(i => i with { Lines = lines[i.Id] }).ToList();
    }

    private sealed record LockedReport(string Status, Guid InvoiceId, string InvoiceNumber, Guid? OrderId, decimal Amount, string? Reference);

    private static async Task<LockedReport?> LockReportAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, Guid orgId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select r.status, r.invoice_id, i.invoice_number, i.sales_order_id, r.amount, r.reference
            from public.invoice_payment_reports r
            join public.invoices i on i.id = r.invoice_id and i.organization_id = r.organization_id
            where r.id = @id and r.organization_id = @org_id
            for update of r, i
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org_id", orgId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new LockedReport(
            reader.GetString(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3),
            reader.GetDecimal(4),
            reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    private static async Task DecideAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, string status, string? reason, Guid? paymentId, Guid? by, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            update public.invoice_payment_reports
            set status = @status, decline_reason = @reason, payment_id = @payment_id, decided_by = @by, decided_at = now()
            where id = @id
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddText("reason", reason);
        cmd.Parameters.AddTyped("payment_id", NpgsqlDbType.Uuid, paymentId);
        cmd.Parameters.AddTyped("by", NpgsqlDbType.Uuid, by);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<string?> MemberNameAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid memberId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select coalesce(nullif(btrim(name), ''), nullif(btrim(invited_email), '')) from public.buyer_business_members where id = @id
            """);
        cmd.Parameters.AddWithValue("id", memberId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<(Guid Id, DateTimeOffset At)> RaiseAlertAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid reportId, string title, string message, CancellationToken cancellationToken)
    {
        await using var alert = EndpointHelpers.Sql(conn, tx, """
            insert into public.system_alerts (organization_id, alert_type, severity, title, message, entity_type, entity_id)
            values (@org_id, @alert_type, 'info', @title, @message, @alert_type, @id)
            on conflict (organization_id, entity_id, alert_type) do update
            set title = excluded.title, message = excluded.message, is_dismissed = false, is_read = false, created_at = now()
            returning id, created_at
            """);
        alert.Parameters.AddWithValue("org_id", orgId);
        alert.Parameters.AddWithValue("alert_type", AlertType);
        alert.Parameters.AddWithValue("title", title);
        alert.Parameters.AddWithValue("message", message);
        alert.Parameters.AddWithValue("id", reportId);
        await using var reader = await alert.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1));
    }

    private static async Task DismissAlertAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid reportId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            update public.system_alerts set is_dismissed = true, updated_at = now()
            where organization_id = @org_id and entity_type = @type and entity_id = @id and not is_dismissed
            """);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("type", AlertType);
        cmd.Parameters.AddWithValue("id", reportId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static IResult NotFound() => EndpointHelpers.NotFound("No invoice with that id.");

    private static IResult Settled(string status) => Results.Problem(
        status == "confirmed" ? "This payment was already confirmed." : "This payment was already rejected.",
        statusCode: StatusCodes.Status409Conflict,
        title: "Already settled");

    private static string Money(decimal value, string currency) =>
        $"{(currency == "INR" ? "₹" : currency + " ")}{value.ToString("#,0.##", System.Globalization.CultureInfo.InvariantCulture)}";
}

/// <param name="Quantity">What the farm delivered and billed.</param>
/// <param name="UnitPrice">After the outlet's discount, as it was priced: with GST inside it or not.</param>
/// <param name="Total">Including tax.</param>
public sealed record BuyerInvoiceLineResponse(Guid? ProductId, string Name, decimal Quantity, decimal UnitPrice, decimal Total, bool PriceIncludesTax);

/// <param name="Status">pending (the farm has not checked yet) or rejected (the farm could not find it).</param>
public sealed record BuyerPaymentReportResponse(string Status, decimal Amount, string? Reference, DateTimeOffset ReportedAt, string? Reason);

/// <param name="Status">due, overdue, reported (a UPI payment waits for the farm) or paid.</param>
/// <param name="PaidVia">How the last payment came in, once paid: "Razorpay · UPI", "UPI · confirmed by the farm", "Cash".</param>
/// <param name="Terms">The terms printed on the invoice, e.g. "Net 15" or "Due on delivery".</param>
/// <param name="Report">The latest UPI payment the buyer reported, while the invoice is open.</param>
/// <param name="PayOnline">The invoice can be paid in the app now, through its order's checkout.</param>
/// <param name="UpiId">The farm's UPI ID, to pay it directly and then report the payment.</param>
public sealed record BuyerInvoiceResponse(
    Guid Id,
    string Number,
    Guid FarmId,
    string FarmName,
    Guid LocationId,
    string LocationName,
    Guid? OrderId,
    string? OrderNumber,
    DateOnly IssuedOn,
    DateOnly DueOn,
    string Currency,
    decimal Total,
    decimal Credited,
    decimal Paid,
    decimal Balance,
    string Status,
    DateTimeOffset? PaidAt,
    string? PaidVia,
    string? Terms,
    BuyerPaymentReportResponse? Report,
    bool PayOnline,
    IReadOnlyList<string> PaymentProviders,
    IReadOnlyList<BuyerInvoiceLineResponse> Lines,
    string? UpiId = null);

public sealed record FarmPaymentReportResponse(
    Guid Id,
    Guid InvoiceId,
    string InvoiceNumber,
    Guid? OrderId,
    string? OrderNumber,
    Guid CustomerId,
    string CustomerName,
    string BusinessName,
    string? OutletName,
    decimal Amount,
    decimal InvoiceBalance,
    string Currency,
    string? Reference,
    string? ReportedBy,
    DateTimeOffset ReportedAt);
