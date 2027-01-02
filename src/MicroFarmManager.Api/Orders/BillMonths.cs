using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Orders;

/// <summary>A month of a brand's bills, and what its accountant should know about it.</summary>
/// <param name="First">The month's first day.</param>
/// <param name="GstType">What the brand is today.</param>
/// <param name="Gstins">Every GST number on the month's bills. Each needs a return of its own.</param>
/// <param name="Waiting">Orders packed by the end of the month that should have a bill and don't.</param>
/// <param name="ShopOrders">Orders from Shopify or WooCommerce whose bills that shop makes.</param>
/// <param name="Subscriptions">Subscriptions and prepaid cards that were sold. They have no bill.</param>
internal sealed record BillMonth(
    DateOnly First,
    DateOnly Today,
    DateTimeOffset MadeAt,
    string Brand,
    string Currency,
    string? GstType,
    IReadOnlyList<string> Gstins,
    string StateTaxName,
    IReadOnlyList<MonthPaper> Papers,
    GstMonth Sums,
    int Waiting,
    int ShopOrders,
    int Subscriptions)
{
    public DateOnly Last => First.AddMonths(1).AddDays(-1);

    public bool IsOver => Today > Last;

    public bool IsEmpty => Papers.Count == 0;
}

/// <summary>Reads a month of bills and credit notes, as they were when they were made.</summary>
internal static class BillMonths
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// An order that should have another bill than it has, or a credit note, for an order aliased <c>so</c> of a brand aliased
    /// <c>o</c>. It says the same as <see cref="OrderBills.FollowAsync(NpgsqlConnection, NpgsqlTransaction, OrderForBill, string, bool, CancellationToken)"/>,
    /// which puts it right.
    /// </summary>
    public const string NeedsBillSql = $"""
        (case when exists (select 1 from public.invoices bill
                           where bill.sales_order_id = so.id and bill.organization_id = so.organization_id and bill.bill_type is not null
                             and bill.status not in ('draft', 'void') and not bill.is_credited)
              then exists (select 1 from public.invoices bill
                           where bill.sales_order_id = so.id and bill.organization_id = so.organization_id and bill.bill_type is not null
                             and bill.status not in ('draft', 'void') and not bill.is_credited
                             and bill.total_amount - bill.amount_credited
                                 > case when so.status = 'cancelled' then 0 else greatest(so.total_amount - so.reduced_amount, 0) end)
              else so.status in ('packed', 'out_for_delivery', 'delivered') and so.channel <> '{OrderSources.Pos}'
                   and (so.channel not in ('shopify', 'woocommerce') or o.bill_shop_orders)
                   and (so.total_amount - so.reduced_amount > 0
                        or (so.channel <> '{OrderSources.Spreadsheet}'
                            and not exists (select 1 from public.sales_order_lines back
                                            where back.sales_order_id = so.id and back.organization_id = so.organization_id and back.refunded_quantity > 0)
                            and not exists (select 1 from public.invoices bill
                                            where bill.sales_order_id = so.id and bill.organization_id = so.organization_id and bill.is_credited)))
                   and not {OrderEndpoints.IsPartOfPlanSql} end)
        """;

    /// <summary>A farm has invoices of its own instead. For an organization aliased <c>o</c>.</summary>
    public const string IsBrandSql = $"('{Modules.Farm}' not in (select private.organization_module_codes(o.id)))";

    /// <param name="connection">In a transaction where nothing changes between two questions, so every sheet has the same bills.</param>
    public static async Task<BillMonth?> LoadAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, DateOnly first, CancellationToken cancellationToken)
    {
        const string InMonth = "i.organization_id = @org_id and i.bill_type is not null and i.seller is not null and i.status <> 'draft'";
        const string NoteInMonth = """
            n.organization_id = @org_id and n.public_code is not null and n.status <> 'draft'
              and n.credit_note_date >= @first and n.credit_note_date < @next
            """;
        const string TheBills = $"""
            (select i.id from public.invoices i where {InMonth} and i.invoice_date >= @first and i.invoice_date < @next
             union
             select n.invoice_id from public.credit_notes n where {NoteInMonth})
            """;
        await using var load = new NpgsqlCommand($"""
            select o.name, btrim(o.currency), o.gst_type, private.brand_today(o.id), now() at time zone o.timezone, now(),
                   case when {IsBrandSql} then (
                       select count(*) from public.sales_orders so
                       where so.organization_id = o.id and {NeedsBillSql}
                         and coalesce(so.packed_at, so.created_at) < (@next::timestamp at time zone o.timezone)) else 0 end,
                   (select count(*) from public.sales_orders so
                    where so.organization_id = o.id and so.channel in ('shopify', 'woocommerce') and not o.bill_shop_orders
                      and so.status not in ('draft', 'cancelled') and so.order_date >= @first and so.order_date < @next
                      and not exists (select 1 from public.invoices i where i.sales_order_id = so.id and {InMonth})),
                   (select count(*) from public.sales_orders so
                    where so.organization_id = o.id and {OrderEndpoints.IsPlanSaleSql} and so.status not in ('draft', 'cancelled')
                      and so.order_date >= @first and so.order_date < @next)
            from public.organizations o
            where o.id = @org_id;

            select i.id, i.invoice_number, i.invoice_date, i.status = 'void',
                   case when so.channel is distinct from '{OrderSources.Pos}' then coalesce(imp.external_order_name, upper(so.order_number)) end,
                   i.seller::text, i.place_of_supply, i.billing_name, i.billing_tax_identifier, i.total_amount, i.rounded_off,
                   i.invoice_date >= @first and i.invoice_date < @next
            from public.invoices i
            left join public.sales_orders so on so.id = i.sales_order_id and so.organization_id = i.organization_id
            {OrderChannels.ImportJoin}
            where i.organization_id = @org_id and i.id in {TheBills}
            order by i.invoice_date, i.created_at, i.invoice_number;

            select l.invoice_id, l.line_kind, l.description, coalesce(nullif(btrim(l.hsn_sac_code), ''), nullif(btrim(p.hsn_sac_code), '')),
                   l.quantity, l.tax_rate_percent, l.line_total, p.group_id, l.unit
            from public.invoice_lines l
            left join public.products p on p.id = l.product_id and p.organization_id = l.organization_id
            where l.organization_id = @org_id and l.invoice_id in {TheBills}
            order by l.invoice_id, l.line_number;

            select t.invoice_id, t.tax_rate_percent, t.taxable_amount, t.cgst_amount, t.sgst_amount, t.igst_amount
            from public.invoice_taxes t
            where t.organization_id = @org_id and t.invoice_id in {TheBills}
            order by t.invoice_id, t.tax_rate_percent;

            select n.id, n.invoice_id, n.credit_note_number, n.credit_note_date, n.status = 'void', n.lowers_gst, n.total_amount, n.rounded_off
            from public.credit_notes n
            where {NoteInMonth}
            order by n.credit_note_date, n.created_at, n.credit_note_number;

            -- A lower price for the delivery is still for the delivery.
            select l.credit_note_id, case when l.line_kind = '{CreditMath.PriceLowered}' and b.line_kind <> 'product' then b.line_kind else l.line_kind end,
                   l.description, coalesce(nullif(btrim(b.hsn_sac_code), ''), nullif(btrim(p.hsn_sac_code), '')), l.quantity, l.tax_rate_percent, l.amount,
                   p.group_id, b.unit
            from public.credit_note_lines l
            join public.credit_notes n on n.id = l.credit_note_id and n.organization_id = l.organization_id
            left join public.invoice_lines b on b.id = l.invoice_line_id and b.organization_id = l.organization_id
            left join public.products p on p.id = l.product_id and p.organization_id = l.organization_id
            where {NoteInMonth}
            order by l.credit_note_id, l.line_number;

            select t.credit_note_id, t.tax_rate_percent, t.taxable_amount, t.cgst_amount, t.sgst_amount, t.igst_amount
            from public.credit_note_taxes t
            join public.credit_notes n on n.id = t.credit_note_id and n.organization_id = t.organization_id
            where {NoteInMonth}
            order by t.credit_note_id, t.tax_rate_percent;
            """, connection, transaction);
        load.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("first", NpgsqlDbType.Date, first)
            .AddTyped("next", NpgsqlDbType.Date, first.AddMonths(1));
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        string? Text(int i) => reader.IsDBNull(i) ? null : EndpointHelpers.TrimOrNull(reader.GetString(i));
        var (brand, currency, gstType, today) = (reader.GetString(0).Trim(), reader.GetString(1), Text(2), reader.GetFieldValue<DateOnly>(3));
        var (local, now) = (reader.GetDateTime(4), reader.GetFieldValue<DateTimeOffset>(5));
        var (waiting, shopOrders, subscriptions) = ((int)reader.GetInt64(6), (int)reader.GetInt64(7), (int)reader.GetInt64(8));
        var madeAt = now.ToOffset(TimeSpan.FromMinutes(Math.Round((local - now.UtcDateTime).TotalMinutes)));

        var bills = new List<(Guid Id, bool IsThisMonth, BillSeller Seller, MonthPaper Paper)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var seller = JsonSerializer.Deserialize<BillSeller>(reader.GetString(5), Json)!;
            var gstNumber = Text(8);
            bills.Add((reader.GetGuid(0), reader.GetBoolean(11), seller, new MonthPaper(
                reader.GetString(1).ToUpperInvariant(),
                reader.GetFieldValue<DateOnly>(2),
                reader.GetBoolean(3),
                Text(4),
                EndpointHelpers.TrimOrNull(seller.Counter),
                seller.GstType,
                seller.Gstin,
                seller.StateCode,
                Text(6),
                gstNumber is null ? null : Text(7),
                gstNumber,
                reader.GetDecimal(9),
                reader.GetDecimal(10),
                [],
                [])));
        }

        async Task<ILookup<Guid, MonthLine>> LinesAsync()
        {
            var lines = new List<(Guid Of, MonthLine Line)>();
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lines.Add((reader.GetGuid(0), new MonthLine(
                    reader.GetString(1), reader.GetString(2), Text(3), reader.GetDecimal(4), reader.GetDecimal(5), reader.GetDecimal(6))
                {
                    ProductGroupId = reader.IsDBNull(7) ? null : reader.GetGuid(7),
                    Unit = Text(8),
                }));
            }

            return lines.ToLookup(l => l.Of, l => l.Line);
        }

        async Task<ILookup<Guid, GstPart>> TaxesAsync()
        {
            var taxes = new List<(Guid Of, GstPart Part)>();
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                taxes.Add((reader.GetGuid(0), new GstPart(
                    reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5))));
            }

            return taxes.ToLookup(t => t.Of, t => t.Part);
        }

        var (billLines, billTaxes) = (await LinesAsync(), await TaxesAsync());
        var notes = new List<(Guid Id, Guid Bill, string Number, DateOnly Date, bool IsCancelled, bool LowersGst, decimal Total, decimal RoundedOff)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            notes.Add((
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2).ToUpperInvariant(), reader.GetFieldValue<DateOnly>(3), reader.GetBoolean(4),
                reader.GetBoolean(5), reader.GetDecimal(6), reader.GetDecimal(7)));
        }

        var (noteLines, noteTaxes) = (await LinesAsync(), await TaxesAsync());
        var byId = bills.ToDictionary(b => b.Id, b => b.Paper with { Gst = [.. billTaxes[b.Id]], Lines = [.. billLines[b.Id]] });
        List<MonthPaper> papers =
        [
            .. bills.Where(b => b.IsThisMonth).Select(b => byId[b.Id]),
            .. notes.Select(n =>
            {
                var bill = byId[n.Bill];
                return bill with
                {
                    Number = n.Number,
                    Date = n.Date,
                    IsCancelled = n.IsCancelled,
                    Total = n.Total,
                    RoundedOff = n.RoundedOff,
                    Gst = [.. noteTaxes[n.Id]],
                    Lines = [.. noteLines[n.Id]],
                    Bill = new MonthBillOf(bill.Number, bill.Date, bill.Total, bill.Lines),
                    LowersGst = n.LowersGst,
                };
            }),
        ];
        return new BillMonth(
            first,
            today,
            madeAt,
            brand,
            currency,
            gstType,
            [.. papers.Select(p => p.SellerGstin).OfType<string>().Distinct().Order(StringComparer.Ordinal)],
            Gstin.IsUnionTerritory(papers.LastOrDefault(p => p.HasGst)?.HomeCode) ? "UTGST" : "SGST",
            papers,
            GstMonth.Of(papers),
            waiting,
            shopOrders,
            subscriptions);
    }
}
