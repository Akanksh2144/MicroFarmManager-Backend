using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// A bill the customer opens on their phone, from a QR or a WhatsApp message. Nobody signs in: the address can't be
/// guessed. It could still be passed on, so it says who the customer is only when GST asks for that.
/// </summary>
public static partial class BillEndpoints
{
    /// <summary>From here on, GST wants an ordinary customer's name and address on the bill too.</summary>
    internal const decimal NamedFrom = 50_000m;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapBillEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/bills/{code}", GetAsync).AllowAnonymous().WithName("GetBill")
            .Produces<BillResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        app.MapGet("/api/v1/credit-notes/{code}", GetCreditNoteAsync).AllowAnonymous().WithName("GetCreditNote")
            .Produces<CreditNoteResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        MapListRoutes(app.MapGroup("/api/v1/bills").RequireAuthorization().RequireActiveMember());
        return app;
    }

    private static async Task<IResult> GetAsync(
        string code, HttpResponse response, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        KeepPrivate(response);
        if (!CodePattern().IsMatch(code))
        {
            return NoBill();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var found = await LoadAsync(conn, "i.public_code = @code", p => p.AddTyped("code", NpgsqlDbType.Text, code), isForStaff: false, cancellationToken);
        return found.Count == 0 ? NoBill() : Results.Ok(found[0].Bill);
    }

    private static void KeepPrivate(HttpResponse response)
    {
        response.Headers.CacheControl = "private, no-store";
        response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    }

    /// <summary>The bills an invoice aliased <c>i</c> has to match, as they were given.</summary>
    /// <param name="isForStaff">Says who the customer is on every bill, because this one goes in their parcel.</param>
    internal static async Task<List<(Guid? OrderId, string Code, BillResponse Bill)>> LoadAsync(
        NpgsqlConnection conn, string filter, Action<NpgsqlParameterCollection> bind, bool isForStaff, CancellationToken cancellationToken)
    {
        filter = $"({filter}) and i.status <> 'draft' and i.bill_type is not null and i.seller is not null";
        await using var command = new NpgsqlCommand($"""
            select i.id, i.invoice_number, i.bill_type, i.invoice_date, coalesce(so.created_at, i.created_at), i.seller::text, btrim(i.currency),
                   i.discount_amount, i.rounded_off, i.total_amount, i.public_code, i.sales_order_id, so.channel is distinct from '{OrderSources.Pos}',
                   coalesce(imp.external_order_name, so.order_number), i.place_of_supply, i.cancelled_at,
                   (select n.public_code from public.invoices n
                    where (i.status = 'void' or i.is_credited) and n.sales_order_id = i.sales_order_id and n.organization_id = i.organization_id
                      and n.bill_type is not null and n.status not in ('draft', 'void') and n.id <> i.id and n.created_at >= i.created_at
                    order by n.is_credited, n.created_at desc
                    limit 1),
                   case when so.status = 'cancelled' then 0
                        else so.total_amount - so.reduced_amount - ({OrderPayments.PaidSql("so")} - so.refunded_amount) end,
                   so.refunded_amount, i.billing_name, i.billing_tax_identifier, i.billing_address_line1, i.billing_address_line2, i.billing_city,
                   i.billing_state_province, i.billing_postal_code
            from public.invoices i
            left join public.sales_orders so on so.id = i.sales_order_id and so.organization_id = i.organization_id
            {OrderChannels.ImportJoin}
            where {filter};

            select l.invoice_id, l.description, l.hsn_sac_code, l.quantity, l.unit_price, l.gross_amount, l.discount_amount, l.tax_rate_percent,
                   l.line_total, l.line_kind, l.price_includes_tax, l.unit
            from public.invoice_lines l
            join public.invoices i on i.id = l.invoice_id and i.organization_id = l.organization_id
            where {filter}
            order by l.line_number;

            select t.invoice_id, t.tax_rate_percent, t.taxable_amount, t.cgst_amount, t.sgst_amount, t.igst_amount
            from public.invoice_taxes t
            join public.invoices i on i.id = t.invoice_id and i.organization_id = t.organization_id
            where {filter}
            order by t.tax_rate_percent;

            select i.id, p.payment_method::text, p.amount, p.cash_given, p.payment_date
            from public.payments p
            join public.invoices i on i.sales_order_id = p.sales_order_id and i.organization_id = p.organization_id
            join public.organizations o on o.id = p.organization_id
            where {filter} and p.status = 'succeeded' and (p.gateway_live is not false or o.payments_sandbox)
            order by p.created_at, p.id;

            select i.id, n.credit_note_number, n.credit_note_date, n.total_amount, n.public_code
            from public.credit_notes n
            join public.invoices i on i.id = n.invoice_id and i.organization_id = n.organization_id
            where {filter} and n.status = 'issued' and n.public_code is not null
            order by n.created_at, n.credit_note_number;
            """, conn);
        bind(command.Parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        string? Text(int i) => reader.IsDBNull(i) ? null : EndpointHelpers.TrimOrNull(reader.GetString(i));
        decimal Money(int i) => reader.IsDBNull(i) ? 0m : reader.GetDecimal(i);

        var bills = new Dictionary<Guid, (Guid? OrderId, string Code, BillResponse Bill)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var seller = JsonSerializer.Deserialize<BillSeller>(reader.GetString(5), Json)!;
            var (total, gstNumber) = (reader.GetDecimal(9), Text(20));
            bills[reader.GetGuid(0)] = (reader.IsDBNull(11) ? null : reader.GetGuid(11), reader.GetString(10), new BillResponse(
                reader.GetString(1).ToUpperInvariant(),
                reader.GetString(2),
                reader.GetFieldValue<DateOnly>(3),
                reader.GetFieldValue<DateTimeOffset>(4),
                seller,
                reader.GetString(6),
                [],
                [],
                Gstin.IsUnionTerritory(seller.StateCode) ? "UTGST" : "SGST",
                reader.GetDecimal(7),
                reader.GetDecimal(8),
                total,
                [])
            {
                IsOnline = reader.GetBoolean(12),
                OrderNumber = Text(13),
                GoingTo = Text(14) is { } place ? new BillPlace(IndianStates.OfCode(place) ?? place, place) : null,
                Cancelled = reader.IsDBNull(15) ? null : new BillCancelled(reader.GetFieldValue<DateTimeOffset>(15), Text(16)),
                Due = Math.Max(Money(17), 0m),
                GivenBack = Money(18),
                NewCode = Text(16),
                // GST asks for the customer's name and address on a big bill, and a business needs its own on any.
                Buyer = reader.GetBoolean(12) && (isForStaff || gstNumber is not null || total >= NamedFrom)
                    ? new BillBuyer(
                        Text(19) ?? string.Empty, gstNumber, Text(21), Text(22), Text(23), Text(24), IndianStates.CodeOf(Text(24)), Text(25))
                    : null,
            });
        }

        var lines = new List<(Guid Bill, BillLine Line)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add((reader.GetGuid(0), new BillLine(
                reader.GetString(1),
                Text(2),
                reader.GetDecimal(3),
                reader.GetDecimal(4),
                reader.GetDecimal(5),
                reader.GetDecimal(6),
                reader.GetDecimal(7),
                reader.GetDecimal(8),
                reader.GetString(9),
                reader.GetBoolean(10),
                Text(11))));
        }

        var taxes = new List<(Guid Bill, BillTax Tax)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            taxes.Add((reader.GetGuid(0), new BillTax(
                reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5))));
        }

        var payments = new List<(Guid Bill, PosPaid Paid)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var given = reader.IsDBNull(3) ? (decimal?)null : reader.GetDecimal(3);
            payments.Add((reader.GetGuid(0), new PosPaid(
                OrderPayments.MethodCode(reader.GetString(1)), reader.GetDecimal(2), given, given - reader.GetDecimal(2), reader.GetFieldValue<DateOnly>(4))));
        }

        var notes = new List<(Guid Bill, BillCreditNote Note)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            notes.Add((reader.GetGuid(0), new BillCreditNote(
                reader.GetString(1).ToUpperInvariant(), reader.GetFieldValue<DateOnly>(2), reader.GetDecimal(3), reader.GetString(4))));
        }

        return bills.Select(b => b.Value with
        {
            Bill = b.Value.Bill with
            {
                Lines = [.. lines.Where(l => l.Bill == b.Key).Select(l => l.Line)],
                Taxes = [.. taxes.Where(t => t.Bill == b.Key).Select(t => t.Tax)],
                Payments = [.. payments.Where(p => p.Bill == b.Key).Select(p => p.Paid)],
                CreditNotes = [.. notes.Where(n => n.Bill == b.Key).Select(n => n.Note)],
            },
        }).ToList();
    }

    private static IResult NoBill() => EndpointHelpers.NotFound("There's no bill at this address. Check the link, or ask the shop.");

    [GeneratedRegex("^[A-Za-z0-9]{22,40}$")]
    private static partial Regex CodePattern();
}

/// <summary>The shop, as it was when the bill was given. Kept as <c>invoices.seller</c>.</summary>
/// <param name="Shop">The shop's name, and <c>Counter</c> the counter's. Both are empty on a bill for an online order.</param>
/// <param name="StateCode">The first two digits of the GST number. Null when the bill has none.</param>
/// <param name="Gstin">Null for a brand that isn't registered.</param>
/// <param name="GstType">
/// registered, composition or unregistered. A bill from a brand on composition has to say so at the top. Null on bills from
/// before this was kept.
/// </param>
/// <param name="LegalName">The name on the brand's GST certificate. Null when it has typed none, and on bills from before this was kept.</param>
public sealed record BillSeller(
    string Name,
    string Shop,
    string Counter,
    string Line1,
    string? Line2,
    string City,
    string? State,
    string? StateCode,
    string PostalCode,
    string Country,
    string? Phone,
    string? Gstin,
    string? Fssai,
    string? LogoUrl,
    string? GstType = null,
    string? LegalName = null);

/// <param name="BillType">tax_invoice, bill_of_supply, invoice_cum_bill_of_supply or receipt.</param>
/// <param name="Taxes">Empty when the bill has no GST.</param>
/// <param name="StateTaxName">SGST, or UTGST in a union territory without its own assembly.</param>
/// <param name="RoundedOff">Paise left off. The total is already without them.</param>
public sealed record BillResponse(
    string BillNumber,
    string BillType,
    DateOnly Date,
    DateTimeOffset SoldAt,
    BillSeller Seller,
    string Currency,
    IReadOnlyList<BillLine> Lines,
    IReadOnlyList<BillTax> Taxes,
    string StateTaxName,
    decimal Discount,
    decimal RoundedOff,
    decimal Total,
    IReadOnlyList<PosPaid> Payments)
{
    /// <summary>It's for an order that was sent, and not for a sale at a counter.</summary>
    public bool IsOnline { get; init; }

    /// <summary>A shop's own order name when it came from one.</summary>
    public string? OrderNumber { get; init; }

    /// <summary>The state the parcel goes to, which decides between CGST with SGST, and IGST. Null on a counter bill.</summary>
    public BillPlace? GoingTo { get; init; }

    /// <summary>Null when the bill is for an ordinary customer and GST doesn't ask who.</summary>
    public BillBuyer? Buyer { get; init; }

    /// <summary>Set when the bill doesn't count any more.</summary>
    public BillCancelled? Cancelled { get; init; }

    /// <summary>What's still to pay on the order today.</summary>
    public decimal Due { get; init; }

    /// <summary>Money that went back to the customer since, or is on its way.</summary>
    public decimal GivenBack { get; init; }

    /// <summary>What came off it since it was given, oldest first.</summary>
    public IReadOnlyList<BillCreditNote> CreditNotes { get; init; } = [];

    /// <summary>The address of the bill that took its place, once this one was cancelled or credit notes took all of it off.</summary>
    public string? NewCode { get; init; }
}

/// <param name="Code">The part of its web address that can't be guessed.</param>
public sealed record BillCreditNote(string Number, DateOnly Date, decimal Total, string Code);

/// <param name="Code">The two digits GST has for it, such as 36.</param>
public sealed record BillPlace(string State, string Code);

/// <param name="Name">The business, or the person the parcel goes to.</param>
/// <param name="Gstin">Null unless a business bought it.</param>
public sealed record BillBuyer(
    string Name, string? Gstin, string? Line1, string? Line2, string? City, string? State, string? StateCode, string? PostalCode);

/// <param name="NewCode">The address of the bill that took its place. Null when there is none.</param>
public sealed record BillCancelled(DateTimeOffset At, string? NewCode);

/// <param name="Price">For one, with GST in it unless <paramref name="PriceIncludesTax"/> says otherwise.</param>
/// <param name="Amount">Before the discount.</param>
/// <param name="Total">After it, with GST.</param>
/// <param name="Kind">product, delivery_fee, or kept: what the brand kept for items that came off the order.</param>
/// <param name="Unit">g or ml when it was weighed. The quantity is then in that, and the price is for one of it. Null for packs.</param>
public sealed record BillLine(
    string Name,
    string? Hsn,
    decimal Quantity,
    decimal Price,
    decimal Amount,
    decimal Discount,
    decimal TaxRatePercent,
    decimal Total,
    string Kind = SalesOrderLineKinds.Product,
    bool PriceIncludesTax = true,
    string? Unit = null);

/// <param name="Taxable">What the tax is worked out on.</param>
public sealed record BillTax(decimal TaxRatePercent, decimal Taxable, decimal Cgst, decimal Sgst, decimal Igst);
