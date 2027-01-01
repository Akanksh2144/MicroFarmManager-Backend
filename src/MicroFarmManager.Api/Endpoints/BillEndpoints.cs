using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Orders;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// A bill the customer opens on their phone, from a QR or a WhatsApp message. Nobody signs in: the address can't be
/// guessed. It could still be passed on, so it never says who the customer is.
/// </summary>
public static partial class BillEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapBillEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/bills/{code}", GetAsync).AllowAnonymous().WithName("GetBill")
            .Produces<BillResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        return app;
    }

    private static async Task<IResult> GetAsync(
        string code, HttpResponse response, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "private, no-store";
        response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        if (!CodePattern().IsMatch(code))
        {
            return NoBill();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            select i.invoice_number, i.bill_type, i.invoice_date, coalesce(o.created_at, i.created_at), i.seller::text, btrim(i.currency),
                   i.discount_amount, i.rounded_off, i.total_amount
            from public.invoices i
            left join public.sales_orders o on o.id = i.sales_order_id and o.organization_id = i.organization_id
            where i.public_code = @code and i.status <> 'draft' and i.bill_type is not null and i.seller is not null;

            select l.description, l.hsn_sac_code, l.quantity, l.unit_price, l.gross_amount, l.discount_amount, l.tax_rate_percent, l.line_total
            from public.invoice_lines l
            join public.invoices i on i.id = l.invoice_id and i.organization_id = l.organization_id
            where i.public_code = @code
            order by l.line_number;

            select t.tax_rate_percent, t.taxable_amount, t.cgst_amount, t.sgst_amount, t.igst_amount
            from public.invoice_taxes t
            join public.invoices i on i.id = t.invoice_id and i.organization_id = t.organization_id
            where i.public_code = @code
            order by t.tax_rate_percent;

            select p.payment_method::text, p.amount, p.cash_given
            from public.payments p
            join public.invoices i on i.sales_order_id = p.sales_order_id and i.organization_id = p.organization_id
            where i.public_code = @code and p.status = 'succeeded'
            order by p.created_at, p.id;
            """, conn);
        command.Parameters.AddTyped("code", NpgsqlDbType.Text, code);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return NoBill();
        }

        var seller = JsonSerializer.Deserialize<BillSeller>(reader.GetString(4), Json)!;
        var bill = new BillResponse(
            reader.GetString(0).ToUpperInvariant(),
            reader.GetString(1),
            reader.GetFieldValue<DateOnly>(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            seller,
            reader.GetString(5),
            [],
            [],
            Gstin.IsUnionTerritory(seller.StateCode) ? "UTGST" : "SGST",
            reader.GetDecimal(6),
            reader.GetDecimal(7),
            reader.GetDecimal(8),
            []);

        var lines = new List<BillLine>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new BillLine(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetDecimal(2),
                reader.GetDecimal(3),
                reader.GetDecimal(4),
                reader.GetDecimal(5),
                reader.GetDecimal(6),
                reader.GetDecimal(7)));
        }

        var taxes = new List<BillTax>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            taxes.Add(new BillTax(reader.GetDecimal(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4)));
        }

        await reader.NextResultAsync(cancellationToken);
        return Results.Ok(bill with { Lines = lines, Taxes = taxes, Payments = await PosSales.ReadPaymentsAsync(reader, cancellationToken) });
    }

    private static IResult NoBill() => EndpointHelpers.NotFound("There's no bill at this address. Check the link, or ask the shop.");

    [GeneratedRegex("^[A-Za-z0-9]{22,40}$")]
    private static partial Regex CodePattern();
}

/// <summary>The shop, as it was when the bill was given. Kept as <c>invoices.seller</c>.</summary>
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
    IReadOnlyList<PosPaid> Payments);

/// <param name="Price">For one, with GST in it.</param>
/// <param name="Amount">Before the discount.</param>
/// <param name="Total">After it.</param>
public sealed record BillLine(
    string Name, string? Hsn, decimal Quantity, decimal Price, decimal Amount, decimal Discount, decimal TaxRatePercent, decimal Total);

/// <param name="Taxable">What the tax is worked out on.</param>
public sealed record BillTax(decimal TaxRatePercent, decimal Taxable, decimal Cgst, decimal Sgst, decimal Igst);
