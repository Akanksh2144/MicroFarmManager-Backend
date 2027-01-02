using System.Text.Json;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;
using RefundStates = MicroFarmManager.Api.Integrations.RefundStates;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// A credit note the customer opens from their bill, or from a WhatsApp message. Like a bill, it says who they are only
/// when GST asks for that.
/// </summary>
public static partial class BillEndpoints
{
    private static async Task<IResult> GetCreditNoteAsync(
        string code, HttpResponse response, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        KeepPrivate(response);
        if (!CodePattern().IsMatch(code))
        {
            return NoCreditNote();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var found = await LoadCreditNotesAsync(
            conn, "n.public_code = @code", p => p.AddTyped("code", NpgsqlDbType.Text, code), isForStaff: false, cancellationToken);
        return found.Count == 0 ? NoCreditNote() : Results.Ok(found[0].Note);
    }

    /// <summary>The notes that <c>n</c>, on the bill <c>i</c>, has to match. Oldest first.</summary>
    /// <param name="isForStaff">Says who the customer is on every note, because this one goes to them on paper.</param>
    internal static async Task<List<(Guid? OrderId, string Code, CreditNoteResponse Note)>> LoadCreditNotesAsync(
        NpgsqlConnection conn, string filter, Action<NpgsqlParameterCollection> bind, bool isForStaff, CancellationToken cancellationToken)
    {
        var notes = $"""
            public.credit_notes n
            join public.invoices i on i.id = n.invoice_id and i.organization_id = n.organization_id and i.bill_type is not null and i.seller is not null
            """;
        filter = $"({filter}) and n.status in ('issued', 'void') and n.public_code is not null";
        await using var command = new NpgsqlCommand($"""
            select n.id, i.sales_order_id, n.public_code, n.credit_note_number, n.credit_note_date, n.total_amount, n.rounded_off, n.lowers_gst,
                   n.cancelled_at, btrim(n.currency), n.refund_id is not null, n.reason, i.seller::text, i.invoice_number, i.invoice_date,
                   i.total_amount, i.public_code, i.bill_type, i.place_of_supply, so.channel is distinct from '{OrderSources.Pos}',
                   coalesce(imp.external_order_name, so.order_number), i.billing_name, i.billing_tax_identifier, i.billing_address_line1,
                   i.billing_address_line2, i.billing_city, i.billing_state_province, i.billing_postal_code,
                   exists (select 1 from public.invoice_taxes t where t.invoice_id = i.id and t.taxable_amount > 0 and t.tax_rate_percent > 0)
            from {notes}
            left join public.sales_orders so on so.id = i.sales_order_id and so.organization_id = i.organization_id
            {OrderChannels.ImportJoin}
            where {filter}
            order by n.created_at, n.credit_note_number;

            select n.id, l.description, b.hsn_sac_code, l.line_kind, b.line_kind, l.quantity, l.tax_rate_percent, l.line_total, l.unit
            from {notes}
            join public.credit_note_lines l on l.credit_note_id = n.id and l.organization_id = n.organization_id
            left join public.invoice_lines b on b.id = l.invoice_line_id and b.organization_id = l.organization_id
            where {filter}
            order by l.line_number;

            select n.id, t.tax_rate_percent, t.taxable_amount, t.cgst_amount, t.sgst_amount, t.igst_amount
            from {notes}
            join public.credit_note_taxes t on t.credit_note_id = n.id and t.organization_id = n.organization_id
            where {filter}
            order by t.tax_rate_percent;

            -- A cancelled order's money isn't tied to its note, so it's every refund from the cancelling on.
            select n.id, m.method, m.hand_method, p.payment_method::text, m.amount, m.status, m.created_at, m.settled_at
            from {notes}
            join public.order_refunds r on r.sales_order_id = i.sales_order_id and r.organization_id = i.organization_id and r.undone_at is null
              and (r.id = n.refund_id or (n.refund_id is null and n.reason = '{CreditNotes.OrderCancelled}' and r.created_at >= (
                   select max(e.created_at) from public.sales_order_events e
                   where e.sales_order_id = i.sales_order_id and e.organization_id = i.organization_id and e.kind = 'cancelled')))
            join public.order_refund_payments m on m.refund_id = r.id and m.organization_id = r.organization_id
              and m.replaced_by is null and m.status <> '{RefundStates.TakenBack}'
            left join public.payments p on p.id = m.payment_id and p.organization_id = m.organization_id
            where {filter}
            order by m.created_at, m.id;
            """, conn);
        bind(command.Parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        string? Text(int i) => reader.IsDBNull(i) ? null : EndpointHelpers.TrimOrNull(reader.GetString(i));
        DateTimeOffset? Time(int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<DateTimeOffset>(i);

        var found = new List<(Guid Id, Guid? OrderId, string Code, CreditNoteResponse Note)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var seller = JsonSerializer.Deserialize<BillSeller>(reader.GetString(12), Json)!;
            var (billTotal, gstNumber) = (reader.GetDecimal(15), Text(22));
            found.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetString(2), new CreditNoteResponse(
                reader.GetString(3).ToUpperInvariant(),
                reader.GetFieldValue<DateOnly>(4),
                reader.GetBoolean(10) || reader.GetString(11) is CreditNotes.ItemsRefunded or CreditNotes.PriceLowered ? CreditNoteWhy.Refund
                    : reader.GetString(11) == CreditNotes.OrderCancelled ? CreditNoteWhy.Cancelled
                    : CreditNoteWhy.NewBill,
                seller,
                // The same rule as on its bill.
                reader.GetBoolean(19) && (isForStaff || gstNumber is not null || billTotal >= NamedFrom)
                    ? new BillBuyer(
                        Text(21) ?? string.Empty, gstNumber, Text(23), Text(24), Text(25), Text(26), IndianStates.CodeOf(Text(26)), Text(27))
                    : null,
                new CreditedBill(reader.GetString(13).ToUpperInvariant(), reader.GetFieldValue<DateOnly>(14), reader.GetString(16), reader.GetString(17)),
                Text(20),
                Text(18) is { } place ? new BillPlace(IndianStates.OfCode(place) ?? place, place) : null,
                reader.GetString(9),
                [],
                [],
                Gstin.IsUnionTerritory(seller.StateCode) ? "UTGST" : "SGST",
                reader.GetDecimal(6),
                reader.GetDecimal(5),
                GstStays: !reader.GetBoolean(7) && reader.GetBoolean(28),
                [],
                Time(8))));
        }

        var lines = new List<(Guid Note, CreditNoteLine Line)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var isLowered = reader.GetString(3) == CreditMath.PriceLowered;
            lines.Add((reader.GetGuid(0), new CreditNoteLine(
                reader.GetString(1), Text(2), isLowered ? Text(4) ?? SalesOrderLineKinds.Product : reader.GetString(3), isLowered,
                reader.GetDecimal(5), reader.GetDecimal(6), reader.GetDecimal(7), Text(8))));
        }

        var taxes = new List<(Guid Note, BillTax Tax)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            taxes.Add((reader.GetGuid(0), new BillTax(
                reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5))));
        }

        var money = new List<(Guid Note, CreditNoteMoney Part)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            money.Add((reader.GetGuid(0), new CreditNoteMoney(
                reader.GetString(1),
                Text(2) ?? (Text(3) is { } paidWith ? OrderPayments.MethodCode(paidWith) : null),
                reader.GetDecimal(4),
                reader.GetString(5),
                reader.GetFieldValue<DateTimeOffset>(6),
                Time(7))));
        }

        return found.Select(n => (n.OrderId, n.Code, n.Note with
        {
            Lines = [.. lines.Where(l => l.Note == n.Id).Select(l => l.Line)],
            Taxes = [.. taxes.Where(t => t.Note == n.Id).Select(t => t.Tax)],
            Money = [.. money.Where(m => m.Note == n.Id).Select(m => m.Part)],
        })).ToList();
    }

    private static IResult NoCreditNote() =>
        EndpointHelpers.NotFound("There's no credit note at this address. Check the link, or ask the shop.");
}

/// <summary>Why a bill got a credit note, in the few ways a customer can know it.</summary>
internal static class CreditNoteWhy
{
    /// <summary>They got money back, or have less to pay.</summary>
    public const string Refund = "refund";
    public const string Cancelled = "cancelled";

    /// <summary>The bill was wrong, and another one took its place.</summary>
    public const string NewBill = "new_bill";
}

/// <param name="Why">refund, cancelled or new_bill.</param>
/// <param name="Buyer">Null when it's for an ordinary customer and GST doesn't ask who.</param>
/// <param name="Taxes">The GST that came off. Empty when none did.</param>
/// <param name="RoundedOff">The paise the bill had left off. The total is already without them.</param>
/// <param name="GstStays">The bill has GST, and the last date for taking it off was over.</param>
/// <param name="Money">Where the money is. Less than the total when some of it was never paid.</param>
/// <param name="CancelledAt">Set when the note doesn't count any more.</param>
public sealed record CreditNoteResponse(
    string Number,
    DateOnly Date,
    string Why,
    BillSeller Seller,
    BillBuyer? Buyer,
    CreditedBill Bill,
    string? OrderNumber,
    BillPlace? GoingTo,
    string Currency,
    IReadOnlyList<CreditNoteLine> Lines,
    IReadOnlyList<BillTax> Taxes,
    string StateTaxName,
    decimal RoundedOff,
    decimal Total,
    bool GstStays,
    IReadOnlyList<CreditNoteMoney> Money,
    DateTimeOffset? CancelledAt);

/// <param name="Code">The part of its web address that can't be guessed.</param>
public sealed record CreditedBill(string Number, DateOnly Date, string Code, string BillType);

/// <param name="Kind">product, delivery_fee or kept, as on the bill.</param>
/// <param name="IsLowered">The customer kept it and paid less for it.</param>
/// <param name="Total">What comes off, with GST.</param>
/// <param name="Unit">g or ml when it was weighed. The quantity is then in that. Null for packs, and for a lower price.</param>
public sealed record CreditNoteLine(
    string Name, string? Hsn, string Kind, bool IsLowered, decimal Quantity, decimal TaxRatePercent, decimal Total, string? Unit = null);

/// <param name="Method">razorpay, shopify or by_hand.</param>
/// <param name="Way">How they got it, or how they had paid: cash, upi, card, bank_transfer, cheque or other. Null when nobody knows.</param>
/// <param name="Status">waiting, on_its_way, refunded or failed.</param>
/// <param name="SettledAt">When it was refunded.</param>
public sealed record CreditNoteMoney(
    string Method, string? Way, decimal Amount, string Status, DateTimeOffset StartedAt, DateTimeOffset? SettledAt);
