using System.Security.Cryptography;
using MicroFarmManager.Api.Endpoints;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Orders;

/// <summary>A credit note on an order's bill, or one it had.</summary>
/// <param name="Gst">How much GST came off.</param>
/// <param name="LowersGst">False when the last date was over, so no GST could come off.</param>
internal sealed record GivenNote(
    Guid BillId,
    Guid? RefundId,
    string Number,
    DateOnly Date,
    decimal Total,
    decimal Gst,
    bool LowersGst,
    string Code,
    string Reason,
    bool IsCancelled,
    DateTimeOffset? CancelledAt,
    string? CancelReason);

/// <summary>A credit note that was just made.</summary>
/// <param name="Code">The part of its web address that can't be guessed.</param>
public sealed record CreditNoteMade(string Number, string Code, decimal Total);

/// <summary>The credit note a refund will make, so nobody is surprised by it.</summary>
/// <param name="Gst">How much GST comes off.</param>
/// <param name="LowersGst">False when the last date for that is over.</param>
/// <param name="LowersGstUntil">The law's last date for that bill.</param>
/// <param name="HasGst">The bill has GST that's still to come off.</param>
public sealed record CreditNoteAhead(string BillNumber, decimal Total, decimal Gst, bool LowersGst, DateOnly LowersGstUntil, bool HasGst);

/// <summary>
/// Credit notes for the bills of a brand. A bill never changes, so what a customer got back comes off with a note. Each is
/// worked out from what the ones before it left, and the order is held meanwhile, so two at once can't take off too much.
/// </summary>
internal static class CreditNotes
{
    public const string ItemsRefunded = "Items refunded";
    public const string PriceLowered = "Price lowered";
    public const string OrderCancelled = "Order cancelled";

    /// <summary>
    /// Makes the notes for what came off an order since its bill: one for each refund that has none, and one for the rest,
    /// such as a cancelled order. Together they're <paramref name="off"/>.
    /// </summary>
    /// <param name="reason">Why, when no refund says so.</param>
    public static async Task<IReadOnlyList<CreditNoteMade>> MakeAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, GivenBill bill, decimal off, string reason,
        CancellationToken cancellationToken)
    {
        var made = new List<CreditNoteMade>();
        foreach (var refund in await LoadRefundsAsync(connection, transaction, order, bill, cancellationToken))
        {
            if (off > 0m)
            {
                var part = Math.Min(off, refund.ReducedBy);
                made.Add(await SaveAsync(
                    connection, transaction, order, bill, part, refund.Items, refund.Items.Count > 0 ? ItemsRefunded : PriceLowered, refund.Id, cancellationToken));
                off -= part;
            }
        }

        if (off > 0m)
        {
            made.Add(await SaveAsync(connection, transaction, order, bill, off, [], reason, null, cancellationToken));
        }

        return made;
    }

    /// <summary>Takes off everything that's left of a bill, because the order needs another one.</summary>
    public static Task<CreditNoteMade> TakeOffAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, GivenBill bill, string reason, CancellationToken cancellationToken) =>
        SaveAsync(connection, transaction, order, bill, bill.Left, [], reason, null, cancellationToken);

    /// <summary>
    /// The note that lowering an order's price by <paramref name="off"/> would make. Null when it makes none, because the
    /// order has no bill, or gets a new one before it's sent.
    /// </summary>
    public static async Task<CreditNoteAhead?> AheadAsync(
        NpgsqlConnection connection, OrderForBill order, decimal off, IReadOnlyList<CreditedItem> items, CancellationToken cancellationToken)
    {
        if (order.Live is not { } bill || off <= 0m || (order.IsUnsent && order.CanCancel(bill)))
        {
            return null;
        }

        var credit = await WorkAsync(connection, null, order, bill, Math.Min(off, bill.Left), items, cancellationToken);
        var lastDay = CreditMath.LastDay(bill.Date);
        return new CreditNoteAhead(
            bill.Number, credit.Total, credit.Tax, lastDay >= order.Today, lastDay,
            HasGst: bill.Gst > order.Notes.Where(n => n.BillId == bill.Id && !n.IsCancelled).Sum(n => n.Gst));
    }

    /// <summary>What a note takes off.</summary>
    private static async Task<WorkedOutCredit> WorkAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, OrderForBill order, GivenBill bill, decimal off, IReadOnlyList<CreditedItem> items,
        CancellationToken cancellationToken)
    {
        await using var load = new NpgsqlCommand("""
            select l.id, l.sales_order_line_id, l.product_id, l.line_kind, l.description, l.tax_rate_percent,
                   (l.quantity - coalesce(sum(n.quantity) filter (where n.line_kind <> 'price_lowered'), 0))::integer,
                   l.line_total - coalesce(sum(n.line_total), 0)
            from public.invoice_lines l
            left join lateral (
                select c.quantity, c.line_kind, c.line_total
                from public.credit_note_lines c
                join public.credit_notes cn on cn.id = c.credit_note_id and cn.organization_id = c.organization_id and cn.status = 'issued'
                where c.invoice_line_id = l.id and c.organization_id = l.organization_id
            ) n on true
            where l.invoice_id = @id and l.organization_id = @org_id
            group by l.id
            order by l.line_number;

            select t.tax_rate_percent, t.taxable_amount - coalesce(sum(n.taxable_amount), 0), t.cgst_amount - coalesce(sum(n.cgst_amount), 0),
                   t.sgst_amount - coalesce(sum(n.sgst_amount), 0), t.igst_amount - coalesce(sum(n.igst_amount), 0)
            from public.invoice_taxes t
            left join lateral (
                select c.taxable_amount, c.cgst_amount, c.sgst_amount, c.igst_amount
                from public.credit_note_taxes c
                join public.credit_notes cn on cn.id = c.credit_note_id and cn.organization_id = c.organization_id and cn.status = 'issued'
                where cn.invoice_id = t.invoice_id and cn.organization_id = t.organization_id and c.tax_rate_percent = t.tax_rate_percent
            ) n on true
            where t.invoice_id = @id and t.organization_id = @org_id
            group by t.id
            order by t.tax_rate_percent;
            """, connection, transaction);
        load.Parameters.AddTyped("id", NpgsqlDbType.Uuid, bill.Id).AddTyped("org_id", NpgsqlDbType.Uuid, order.OrganizationId);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        var lines = new List<BilledLine>();
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new BilledLine(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetDecimal(5),
                reader.GetInt32(6),
                reader.GetDecimal(7)));
        }

        var gst = new List<GstPart>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            gst.Add(new GstPart(reader.GetDecimal(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4)));
        }

        return CreditMath.Work(lines, gst, bill.RoundedOff, off, items, CreditMath.LastDay(bill.Date) >= order.Today);
    }

    private sealed record RefundWithoutNote(Guid Id, decimal ReducedBy, List<CreditedItem> Items);

    /// <summary>The refunds since the bill that made the order worth less, and have no note yet. Oldest first.</summary>
    private static async Task<IReadOnlyList<RefundWithoutNote>> LoadRefundsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, GivenBill bill, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(connection, transaction, """
            select r.id, r.reduced_by, i.sales_order_line_id, i.product_id, i.line_kind, i.quantity, i.amount
            from public.order_refunds r
            join public.invoices b on b.id = @bill_id and b.organization_id = r.organization_id
            left join public.order_refund_items i on i.refund_id = r.id and i.organization_id = r.organization_id
            where r.sales_order_id = @id and r.organization_id = @org_id and r.reduced_by > 0 and r.undone_at is null and r.created_at >= b.created_at
              and not exists (select 1 from public.credit_notes n
                              where n.refund_id = r.id and n.organization_id = r.organization_id and n.status <> 'void')
            order by r.created_at, r.id, i.line_kind = 'delivery_fee', i.product_name, i.id
            """);
        load.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, order.Id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, order.OrganizationId)
            .AddTyped("bill_id", NpgsqlDbType.Uuid, bill.Id);
        var refunds = new List<RefundWithoutNote>();
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (refunds.LastOrDefault()?.Id != reader.GetGuid(0))
            {
                refunds.Add(new RefundWithoutNote(reader.GetGuid(0), reader.GetDecimal(1), []));
            }

            if (!reader.IsDBNull(4))
            {
                refunds[^1].Items.Add(new CreditedItem(
                    reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    reader.GetString(4),
                    reader.GetInt32(5),
                    reader.GetDecimal(6)));
            }
        }

        return refunds;
    }

    private static async Task<CreditNoteMade> SaveAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, GivenBill bill, decimal off, IReadOnlyList<CreditedItem> items,
        string reason, Guid? refundId, CancellationToken cancellationToken)
    {
        var credit = await WorkAsync(connection, transaction, order, bill, off, items, cancellationToken);
        var lowersGst = CreditMath.LastDay(bill.Date) >= order.Today;
        var number = await OrderBills.NextNumberAsync(connection, transaction, order, "credit_note", cancellationToken);
        var code = OrderBills.NewCode();
        await using var save = EndpointHelpers.Sql(connection, transaction, """
            insert into public.credit_notes (
                id, organization_id, customer_id, invoice_id, credit_note_number, currency, subtotal_amount, tax_amount, total_amount, reason,
                credit_note_date, refund_id, lowers_gst, rounded_off, public_code)
            select @id, i.organization_id, i.customer_id, i.id, @number, i.currency, @subtotal, @tax, @total, @reason, @today, @refund_id, @lowers_gst,
                   @rounded, @code
            from public.invoices i
            where i.id = @bill_id and i.organization_id = @org_id;

            insert into public.credit_note_lines (
                organization_id, credit_note_id, invoice_line_id, product_id, line_number, line_kind, description, quantity, unit, unit_price,
                tax_rate_percent, price_includes_tax, amount)
            select @org_id, @id, b.id, b.product_id, l.number, l.kind, b.description, l.quantity, w.unit,
                   round(l.amount / l.quantity, case when w.unit is null then 2 else 5 end),
                   -- No GST comes off once the last date is over.
                   case when @lowers_gst then b.tax_rate_percent else 0 end, true, l.amount
            from unnest(@line_ids::uuid[], @kinds::text[], @quantities::int[], @amounts::numeric[])
                with ordinality as l(line_id, kind, quantity, amount, number)
            join public.invoice_lines b on b.id = l.line_id and b.organization_id = @org_id
            -- A lower price for something weighed isn't for a weight.
            cross join lateral (select case when l.kind = b.line_kind then b.unit end as unit) w;

            insert into public.credit_note_taxes (organization_id, credit_note_id, tax_rate_percent, taxable_amount, cgst_amount, sgst_amount, igst_amount)
            select @org_id, @id, g.rate, g.taxable, g.cgst, g.sgst, g.igst
            from unnest(@gst_rates::numeric[], @taxables::numeric[], @cgsts::numeric[], @sgsts::numeric[], @igsts::numeric[])
                as g(rate, taxable, cgst, sgst, igst);

            update public.credit_notes set status = 'issued', issued_at = now() where id = @id and organization_id = @org_id;
            """);
        const NpgsqlDbType Numbers = NpgsqlDbType.Array | NpgsqlDbType.Numeric;
        save.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, Guid.NewGuid())
            .AddTyped("org_id", NpgsqlDbType.Uuid, order.OrganizationId)
            .AddTyped("bill_id", NpgsqlDbType.Uuid, bill.Id)
            .AddTyped("number", NpgsqlDbType.Varchar, number)
            .AddTyped("subtotal", NpgsqlDbType.Numeric, credit.Subtotal)
            .AddTyped("tax", NpgsqlDbType.Numeric, credit.Tax)
            .AddTyped("total", NpgsqlDbType.Numeric, credit.Total)
            .AddTyped("reason", NpgsqlDbType.Text, reason)
            .AddTyped("today", NpgsqlDbType.Date, order.Today)
            .AddTyped("refund_id", NpgsqlDbType.Uuid, refundId)
            .AddTyped("lowers_gst", NpgsqlDbType.Boolean, lowersGst)
            .AddTyped("rounded", NpgsqlDbType.Numeric, credit.RoundedOff)
            .AddTyped("code", NpgsqlDbType.Text, code)
            .AddTyped("line_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, credit.Lines.Select(l => l.Of.Id).ToArray())
            .AddTyped("kinds", NpgsqlDbType.Array | NpgsqlDbType.Text, credit.Lines.Select(l => l.Kind).ToArray())
            .AddTyped("quantities", NpgsqlDbType.Array | NpgsqlDbType.Integer, credit.Lines.Select(l => l.Quantity).ToArray())
            .AddTyped("amounts", Numbers, credit.Lines.Select(l => l.Amount).ToArray())
            .AddTyped("gst_rates", Numbers, credit.Gst.Select(g => g.TaxRatePercent).ToArray())
            .AddTyped("taxables", Numbers, credit.Gst.Select(g => g.Taxable).ToArray())
            .AddTyped("cgsts", Numbers, credit.Gst.Select(g => g.Cgst).ToArray())
            .AddTyped("sgsts", Numbers, credit.Gst.Select(g => g.Sgst).ToArray())
            .AddTyped("igsts", Numbers, credit.Gst.Select(g => g.Igst).ToArray());
        await save.ExecuteNonQueryAsync(cancellationToken);
        return new CreditNoteMade(number.ToUpperInvariant(), code, credit.Total);
    }
}
