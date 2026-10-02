using System.Text;
using MicroFarmManager.Api.Endpoints;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Records what Razorpay reports about a payment link or checkout order: the
/// captured payments become <c>payments</c> rows, the link's status follows
/// Razorpay's, and the sales order's payment status follows what has been paid
/// across all of its links.
/// </summary>
public static class RazorpayPayments
{
    public const string Provider = "razorpay";
    public const string LinkKind = "link";
    public const string CheckoutKind = "checkout";
    public static readonly string[] LinkStatuses = ["created", "partially_paid", "paid", "expired", "cancelled"];

    public sealed record LinkRow(
        Guid Id,
        Guid OrganizationId,
        Guid SalesOrderId,
        Guid? ConnectionId,
        string Kind,
        string ExternalId,
        string? ShortUrl,
        decimal Amount,
        decimal AmountPaid,
        string Currency,
        string Status,
        DateTimeOffset? ExpiresAt,
        DateTimeOffset? PaidAt,
        DateTimeOffset CreatedAt)
    {
        public bool IsOpen => Status is "created" or "partially_paid" && (ExpiresAt is null || ExpiresAt > DateTimeOffset.UtcNow);

        public object ToDto() => new
        {
            id = Id,
            orderId = SalesOrderId,
            kind = Kind,
            externalId = ExternalId,
            shortUrl = ShortUrl,
            amount = Amount,
            amountPaid = AmountPaid,
            currency = Currency,
            status = Status,
            expiresAt = ExpiresAt,
            paidAt = PaidAt,
            createdAt = CreatedAt,
        };
    }

    public sealed record Outcome(string LinkStatus, string? OrderPaymentStatus, int PaymentsRecorded);

    public const string LinkColumns = """
        id, organization_id, sales_order_id, connection_id, kind, external_id, short_url,
        amount, amount_paid, currency, status, expires_at, paid_at, created_at
        """;

    public static LinkRow ReadLink(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        reader.IsDBNull(3) ? null : reader.GetGuid(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.GetDecimal(7),
        reader.GetDecimal(8),
        reader.GetString(9).Trim(),
        reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
        reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
        reader.GetFieldValue<DateTimeOffset>(13));

    public static async Task<LinkRow?> FindByExternalIdAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        string externalId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select {LinkColumns}
            from public.payment_links
            where provider = 'razorpay' and external_id = @external_id and organization_id = @org_id
            for update
            """, conn, tx);
        cmd.Parameters.AddWithValue("external_id", externalId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadLink(reader) : null;
    }

    public static async Task<LinkRow?> FindAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid orderId,
        Guid linkId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select {LinkColumns}
            from public.payment_links
            where id = @id and sales_order_id = @order_id and organization_id = @org_id
            """, conn, tx);
        cmd.Parameters.AddWithValue("id", linkId);
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadLink(reader) : null;
    }

    public static string MethodType(string? method) => method switch
    {
        "card" or "emi" => "credit_card",
        "netbanking" => "bank_transfer_ach",
        "upi" or "wallet" => "digital_wallet",
        _ => "other",
    };

    /// <summary>A <c>payments.payment_number</c> for a Razorpay payment id: lower-case, at most 50 characters.</summary>
    public static string PaymentNumber(string paymentId)
    {
        var builder = new StringBuilder("rzp-");
        foreach (var c in paymentId.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            {
                builder.Append(c);
            }
        }

        return builder.Length > 50 ? builder.ToString(0, 50) : builder.ToString();
    }

    /// <summary>
    /// Applies Razorpay's view of a link: records each captured payment once,
    /// moves the link to <paramref name="status"/> (a paid link stays paid) and
    /// recomputes the order's payment status. Call inside a transaction.
    /// </summary>
    public static async Task<Outcome> ApplyAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        LinkRow link,
        string status,
        decimal amountPaid,
        IEnumerable<RazorpayPayment> payments,
        CancellationToken cancellationToken)
    {
        var recorded = 0;
        var capturedTotal = 0m;
        foreach (var payment in payments.Where(p => p.Status == "captured"))
        {
            capturedTotal += payment.Amount;
            await using var insert = new NpgsqlCommand("""
                insert into public.payments
                    (organization_id, customer_id, payment_number, payment_method, status, currency, amount,
                     amount_allocated, payment_date, gateway_provider, gateway_transaction_id, gateway_fee,
                     reference_number, notes)
                select so.organization_id, so.customer_id, @number, @method::public.payment_method_type, 'succeeded',
                       @currency, @amount, 0, current_date, 'razorpay', @transaction_id, @fee,
                       so.order_number, @notes
                from public.sales_orders so
                where so.id = @order_id and so.organization_id = @org_id
                  and not exists (
                      select 1 from public.payments p
                      where p.organization_id = so.organization_id and p.payment_number = @number)
                on conflict (organization_id, gateway_provider, gateway_transaction_id)
                    where gateway_transaction_id is not null
                do nothing
                """, conn, tx);
            insert.Parameters.AddWithValue("number", PaymentNumber(payment.Id));
            insert.Parameters.AddWithValue("method", MethodType(payment.Method));
            insert.Parameters.AddWithValue("currency", (payment.Currency is { Length: 3 } c ? c : link.Currency).ToUpperInvariant());
            insert.Parameters.AddWithValue("amount", payment.Amount);
            insert.Parameters.AddWithValue("transaction_id", payment.Id);
            insert.Parameters.AddWithValue("fee", payment.Fee);
            insert.Parameters.AddWithValue("notes", link.Kind == CheckoutKind ? "Paid in Tatsoi with Razorpay" : "Paid by Razorpay payment link");
            insert.Parameters.AddWithValue("order_id", link.SalesOrderId);
            insert.Parameters.AddWithValue("org_id", link.OrganizationId);
            recorded += await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        var paid = Math.Max(Math.Max(amountPaid, capturedTotal), link.AmountPaid);
        var nextStatus = link.Status == "paid" ? "paid" : LinkStatuses.Contains(status) ? status : link.Status;
        if (nextStatus is "created" or "partially_paid" && paid > 0)
        {
            nextStatus = paid >= link.Amount ? "paid" : "partially_paid";
        }

        await using (var update = new NpgsqlCommand("""
            update public.payment_links
            set status = @status,
                amount_paid = @paid,
                paid_at = case when @status = 'paid' then coalesce(paid_at, now()) else paid_at end
            where id = @id
            """, conn, tx))
        {
            update.Parameters.AddWithValue("id", link.Id);
            update.Parameters.AddWithValue("status", nextStatus);
            update.Parameters.AddWithValue("paid", paid);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        string? orderStatus;
        await using (var order = new NpgsqlCommand("""
            with totals as (
                select coalesce(sum(amount_paid), 0) as paid
                from public.payment_links
                where sales_order_id = @order_id and organization_id = @org_id
            )
            update public.sales_orders so
            set payment_status = case
                    when totals.paid >= so.total_amount then 'paid'::public.order_payment_status
                    else 'partially_paid'::public.order_payment_status end
            from totals
            where so.id = @order_id and so.organization_id = @org_id
              and totals.paid > 0
              and so.payment_status in ('pending', 'partially_paid')
              and so.payment_status <> case
                    when totals.paid >= so.total_amount then 'paid'::public.order_payment_status
                    else 'partially_paid'::public.order_payment_status end
            returning so.payment_status::text
            """, conn, tx))
        {
            order.Parameters.AddWithValue("order_id", link.SalesOrderId);
            order.Parameters.AddWithValue("org_id", link.OrganizationId);
            orderStatus = await order.ExecuteScalarAsync(cancellationToken) as string;
        }

        return new Outcome(nextStatus, orderStatus, recorded);
    }

    public static async Task<LinkRow> InsertAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid orderId,
        Guid connectionId,
        string kind,
        string externalId,
        string? shortUrl,
        decimal amount,
        string currency,
        DateTimeOffset? expiresAt,
        Guid? createdBy,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            insert into public.payment_links
                (organization_id, sales_order_id, connection_id, provider, kind, external_id, short_url,
                 amount, amount_paid, currency, status, expires_at, created_by)
            values (@org_id, @order_id, @connection_id, 'razorpay', @kind, @external_id, @short_url,
                    @amount, 0, @currency, 'created', @expires_at, @created_by)
            returning {LinkColumns}
            """, conn, tx);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("connection_id", connectionId);
        cmd.Parameters.AddWithValue("kind", kind);
        cmd.Parameters.AddWithValue("external_id", externalId);
        cmd.Parameters.AddTyped("short_url", NpgsqlDbType.Text, shortUrl);
        cmd.Parameters.AddWithValue("amount", amount);
        cmd.Parameters.AddWithValue("currency", currency);
        cmd.Parameters.AddTyped("expires_at", NpgsqlDbType.TimestampTz, expiresAt);
        cmd.Parameters.AddTyped("created_by", NpgsqlDbType.Uuid, createdBy);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadLink(reader);
    }
}
