using System.Globalization;
using MicroFarmManager.Api.Endpoints;

namespace MicroFarmManager.Api.Orders;

/// <summary>
/// A month's bills as one Excel file for the brand's accountant. First a summary, then every bill and credit note, then a
/// sheet for each table of the monthly GST return. A sheet's number is its table in the return, GSTR-1.
/// </summary>
internal static class BillMonthFile
{
    private const string Business = "4 Business bills";
    private const string BigParcels = "5 Big parcels";
    private const string EveryoneElse = "7 Everyone else";
    private const string NoGst = "8 No GST";
    private const string NotesOneByOne = "9B Credit notes";
    private const string BusinessHsn = "12 HSN business";
    private const string OrdinaryHsn = "12 HSN ordinary";
    private const string NumbersUsed = "13 Numbers used";

    private const double Amount = 14;
    private static readonly CultureInfo Plain = CultureInfo.InvariantCulture;

    /// <summary>Such as <c>Deccan Foods bills 2027-01.xlsx</c>, without letters a computer may refuse.</summary>
    public static string NameOf(BillMonth month)
    {
        var brand = string.Join(' ', string.Concat(month.Brand.Select(c => char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c)
            is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark ? c : ' ')).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return $"{(brand.Length == 0 ? "Bills" : $"{brand} bills")} {month.First.ToString("yyyy-MM", Plain)}.xlsx";
    }

    public static byte[] Write(BillMonth month)
    {
        var sums = month.Sums;
        List<ExcelSheet> sheets = [Summary(month), AllBills(month), AllNotes(month)];
        if (sums.HasGst)
        {
            sheets.AddRange(
            [
                OneByOne(month, Business, "Bills for businesses", "GSTR-1 table 4A. Bills with the buyer's GST number, one row for each GST rate. None is under reverse charge.", sums.Business),
                OneByOne(month, BigParcels, "Big parcels to other states",
                    "GSTR-1 table 5. Ordinary customers in other states, when the bill is over ₹1 lakh.", sums.BigParcels),
                Everyone(month),
                WithoutGst(month),
                OneByOne(month, NotesOneByOne, "Credit notes", "GSTR-1 table 9B. Credit notes for the bills in tables 4A and 5. The amounts come off, and are written without a minus.", sums.NotesOneByOne),
                Hsn(month, BusinessHsn, "Items by HSN code, businesses", sums.BusinessHsn),
                Hsn(month, OrdinaryHsn, "Items by HSN code, ordinary customers", sums.OrdinaryHsn),
            ]);
        }

        sheets.Add(Numbers(month));
        return ExcelFile.Write(sheets);
    }

    /// <summary>What the accountant has to know before using it. The panel says the same before the download.</summary>
    private static List<string> Notes(BillMonth month)
    {
        var notes = new List<string>();
        if (!month.IsOver)
        {
            notes.Add($"The month isn't over. This has the bills up to {Day(month.Today)}.");
        }

        if (month.Waiting > 0)
        {
            notes.Add($"{Many(month.Waiting, "order has", "orders have")} no bill yet, or a credit note is missing. They aren't in this file.");
        }

        if (month.Sums.WithoutHsn is { Count: > 0 } items)
        {
            notes.Add($"No HSN code of 4 digits or more: {string.Join(", ", items.Select(i => i.Name).Distinct())}.");
        }

        if (month.ShopOrders > 0)
        {
            notes.Add($"{Many(month.ShopOrders, "order", "orders")} from Shopify or WooCommerce {(month.ShopOrders == 1 ? "isn't" : "aren't")} in this file, because that shop makes the bills.");
        }

        if (month.Subscriptions > 0)
        {
            notes.Add($"{Many(month.Subscriptions, "subscription or prepaid card was", "subscriptions or prepaid cards were")} sold. They have no bill, so they aren't in this file.");
        }

        if (month.Gstins.Count > 1)
        {
            notes.Add($"The bills have {month.Gstins.Count} GST numbers: {string.Join(", ", month.Gstins)}. Each needs its own return, and this file has all of them together.");
        }

        return notes;
    }

    private static ExcelSheet Summary(BillMonth month)
    {
        var (sums, tax) = (month.Sums, Taxes(month));
        var rows = new List<IReadOnlyList<ExcelCell>>
        {
            Row(new ExcelCell($"{month.Brand}: bills for {month.First.ToString("MMMM yyyy", Plain)}", ExcelLook.Title)),
            Row(Said(month.Gstins.Count switch
            {
                0 => month.GstType == GstTypes.Composition ? "On the composition scheme, so there is no GST on these bills." : "Not registered for GST, so there is no GST on these bills.",
                1 => $"GST number {month.Gstins[0]}{(sums.HasGst ? string.Empty : ", on the composition scheme, so there is no GST on these bills")}",
                _ => $"GST numbers {string.Join(", ", month.Gstins)}",
            })),
            Row(Said($"{Day(month.First)} to {Day(month.Last)}. Made on {Day(DateOnly.FromDateTime(month.MadeAt.DateTime))} at {month.MadeAt.ToString("HH:mm", Plain)}. Amounts are in {month.Currency}.")),
            Row(Said("Check it with your accountant first. We don't file returns.")),
            Row(),
            Headings("What", "How many", "Amount"),
            Row(new("Bills"), ExcelCell.Count(sums.Bills.Count), ExcelCell.Money(sums.Bills.Total)),
            Row(new("Credit notes"), ExcelCell.Count(sums.Notes.Count), ExcelCell.Money(-sums.Notes.Total)),
            Row(Total("What's left"), Total(null), ExcelCell.Money(sums.Bills.Total - sums.Notes.Total, isTotal: true)),
            Row(new("Cancelled bills, not counted"), ExcelCell.Count(sums.Bills.Cancelled)),
            Row(new("Cancelled credit notes, not counted"), ExcelCell.Count(sums.Notes.Cancelled)),
        };

        if (Notes(month) is { Count: > 0 } notes)
        {
            rows.AddRange([Row(), Headings("Look at this first"), .. notes.Select(n => Row(new ExcelCell(n)))]);
        }

        if (sums.HasGst)
        {
            var net = GstMonth.Less(sums.Bills.Gst, sums.Notes.Gst);
            rows.AddRange(
            [
                Row(),
                Headings(["GST by rate", "GST rate (%)", "Without GST", .. tax, "GST", "With GST"]),
                .. sums.Bills.Rates.Select(r => ByRate("Bills", r)),
                .. sums.Notes.Rates.Select(r => ByRate("Credit notes", Minus(r))),
                Row([Total("What's left"), Total(null), .. Parts(net, isTotal: true), ExcelCell.Money(net.Tax, true), ExcelCell.Money(net.Taxable + net.Tax, true)]),
            ]);

            // Only what isn't nothing, so most months don't have these lines.
            var (withoutGst, rounded) = (sums.Bills.WithoutGst - sums.Notes.WithoutGst, sums.Bills.RoundedOff - sums.Notes.RoundedOff);
            void Also(string what, decimal amount)
            {
                if (amount != 0m)
                {
                    rows.Add(Row([new(what), .. Enumerable.Repeat(new ExcelCell(null), 6), ExcelCell.Money(amount)]));
                }
            }

            Also("Bills from when there was no GST, and credit notes too late to lower it", withoutGst);
            Also("Paise left off at the counter", -rounded);

            ExcelCell[] Where(string sheet, string table, string holds, GstPart part) =>
                [new(sheet), new(table), ExcelCell.Money(part.Taxable), .. Parts(part).Skip(1), ExcelCell.Money(part.Tax), ExcelCell.Money(part.Taxable + part.Tax), new(holds)];
            GstPart Of(IEnumerable<GstPart> parts) => GstMonth.Add(0m, parts);
            var (businessHsn, ordinaryHsn) = (Of(sums.BusinessHsn.Select(h => h.Part)), Of(sums.OrdinaryHsn.Select(h => h.Part)));
            rows.AddRange(
            [
                Row(),
                Headings(["Sheet", "GSTR-1 table", "Without GST", .. tax, "GST", "With GST", "What it holds"]),
                Where(Business, "4A", "Bills with the buyer's GST number", Of(sums.Business.Select(r => r.Part))),
                Where(BigParcels, "5", "Ordinary customers in other states, when the bill is over ₹1 lakh", Of(sums.BigParcels.Select(r => r.Part))),
                Where(EveryoneElse, "7", "Everyone else, by state and rate, less their credit notes", Of(sums.EveryoneElse.Select(r => r.Part))),
                Where(NoGst, "8", "Items with no GST, less their credit notes", new GstPart(0m, sums.NoGst.Sum(n => n.Amount), 0m, 0m)),
                Where(NotesOneByOne, "9B", "Credit notes for the bills in tables 4A and 5", Minus(Of(sums.NotesOneByOne.Select(r => r.Part)))),
                Row([Total("These five together"), Total(null), .. Parts(sums.InSheets, isTotal: true), ExcelCell.Money(sums.InSheets.Tax, true), ExcelCell.Money(sums.InSheets.Taxable + sums.InSheets.Tax, true)]),
                Where(BusinessHsn, "12", "The same again by HSN code, for businesses", businessHsn),
                Where(OrdinaryHsn, "12", "The same again by HSN code, for ordinary customers", ordinaryHsn),
                Row(new(NumbersUsed), new("13"), new(null), new(null), new(null), new(null), new(null), new(null), new("The first and last number of each run")),
            ]);
        }

        return new ExcelSheet("Summary", [34, 14, Amount, Amount, Amount, Amount, Amount, Amount, 62], rows);

        IReadOnlyList<ExcelCell> ByRate(string what, GstPart part) =>
            Row([new(what), new(part.TaxRatePercent, ExcelLook.Rate), .. Parts(part), ExcelCell.Money(part.Tax), ExcelCell.Money(part.Taxable + part.Tax)]);
    }

    private static ExcelSheet AllBills(BillMonth month) => Papers(
        month, "All bills", "All bills", "Every bill this month, by date. Cancelled ones have no amounts, so they aren't in the totals.", isNotes: false);

    private static ExcelSheet AllNotes(BillMonth month) => Papers(
        month, "All credit notes", "All credit notes", "Every credit note this month, by date. The amounts come off, and are written without a minus.", isNotes: true);

    private static ExcelSheet Papers(BillMonth month, string name, string title, string note, bool isNotes)
    {
        var hasGst = month.Sums.HasGst;
        var papers = month.Papers.Where(p => p.IsNote == isNotes).ToList();
        string[] headings =
        [
            isNotes ? "Credit note" : "Bill", "Date", .. (isNotes ? ["Takes off from", "Bill date"] : Array.Empty<string>()), "Order", "Sold at", "Business", "GST number", "Going to",
            .. (hasGst ? ["No GST", "Without GST", .. Taxes(month)] : Array.Empty<string>()), "Paise left off", "Total", "Remark",
        ];
        IReadOnlyList<ExcelCell> One(MonthPaper paper)
        {
            var counts = !paper.IsCancelled;
            var inReturn = counts && paper.IsInReturn;
            var taxed = GstMonth.Add(0m, paper.Gst.Where(g => g.TaxRatePercent > 0m));
            ExcelCell InReturn(decimal amount) => ExcelCell.Money(inReturn ? amount : null);
            return Row(
            [
                new(paper.Number),
                new(paper.Date, ExcelLook.Date),
                .. (paper.Bill is { } bill ? [new(bill.Number), new(bill.Date, ExcelLook.Date)] : Array.Empty<ExcelCell>()),
                new(paper.OrderNumber),
                new(paper.Counter ?? "Online"),
                new(paper.BusinessName),
                new(paper.BusinessGstin),
                new(Place(paper.Place)),
                .. (hasGst
                    ? [InReturn(paper.Gst.Where(g => g.TaxRatePercent == 0m).Sum(g => g.Taxable)), InReturn(taxed.Taxable), InReturn(taxed.Igst), InReturn(taxed.Cgst), InReturn(taxed.Sgst)]
                    : Array.Empty<ExcelCell>()),
                ExcelCell.Money(counts && paper.RoundedOff != 0m ? paper.RoundedOff : null),
                ExcelCell.Money(counts ? paper.Total : null),
                new(!counts ? "Cancelled" : !paper.LowersGst ? "Too late to lower GST" : hasGst && !paper.HasGst ? "No GST then" : null),
            ]);
        }

        var live = papers.Where(p => !p.IsCancelled).ToList();
        var counted = live.Where(p => p.IsInReturn).SelectMany(p => p.Gst).ToList();
        var gst = GstMonth.Add(0m, counted.Where(g => g.TaxRatePercent > 0m));
        var before = headings.ToList().IndexOf("Going to");
        return Table(
            name, title, note, headings,
            [
                24, 13, .. (isNotes ? [24d, 13d] : Array.Empty<double>()), 16, 16, 28, 19, 22, .. (hasGst ? [Amount, Amount, Amount, Amount, Amount] : Array.Empty<double>()), 13, Amount, 24,
            ],
            [.. papers.Select(One)],
            [
                Total("Total"), .. Enumerable.Repeat(Total(null), before),
                .. (hasGst
                    ? [ExcelCell.Money(counted.Where(g => g.TaxRatePercent == 0m).Sum(g => g.Taxable), true), .. Parts(gst, isTotal: true)]
                    : Array.Empty<ExcelCell>()),
                ExcelCell.Money(live.Sum(p => p.RoundedOff), true), ExcelCell.Money(live.Sum(p => p.Total), true), Total(null),
            ]);
    }

    private static ExcelSheet OneByOne(BillMonth month, string name, string title, string note, IReadOnlyList<MonthRow> rows)
    {
        var isNotes = name == NotesOneByOne;
        string[] headings =
        [
            "GST number", "Buyer", .. (isNotes ? ["Credit note", "Date", "Takes off from", "Bill date"] : new[] { "Bill", "Date" }), isNotes ? "Credit note total" : "Bill total",
            "Going to", "GST rate (%)", "Without GST", .. Taxes(month),
        ];
        var sum = GstMonth.Add(0m, rows.Select(r => r.Part));
        return Table(
            name, title, note, headings,
            [19, 30, 24, 13, .. (isNotes ? [24d, 13d] : Array.Empty<double>()), Amount, 22, 12, Amount, Amount, Amount, Amount],
            [
                .. rows.Select(r => Row(
                [
                    new(r.Paper.BusinessGstin),
                    new(r.Paper.BusinessName ?? "Ordinary customer"),
                    new(r.Paper.Number),
                    new(r.Paper.Date, ExcelLook.Date),
                    .. (r.Paper.Bill is { } bill ? [new(bill.Number), new(bill.Date, ExcelLook.Date)] : Array.Empty<ExcelCell>()),
                    ExcelCell.Money(r.Paper.Total),
                    new(Place(r.Paper.Place)),
                    new(r.Part.TaxRatePercent, ExcelLook.Rate),
                    .. Parts(r.Part),
                ])),
            ],
            // A bill with two rates has two rows, so adding up the bill totals would count it twice.
            [Total("Total"), .. Enumerable.Repeat(Total(null), headings.Length - 5), .. Parts(sum, isTotal: true)]);
    }

    private static ExcelSheet Everyone(BillMonth month)
    {
        var rows = month.Sums.EveryoneElse;
        return Table(
            EveryoneElse, "Everyone else", "GSTR-1 table 7. Ordinary customers, added up by state and GST rate, less their credit notes.",
            ["Kind", "Going to", "GST rate (%)", "Without GST", .. Taxes(month)],
            [18, 24, 12, Amount, Amount, Amount, Amount],
            [.. rows.Select(r => Row([new(r.IsOtherState ? "Other state" : "Same state"), new(Place(r.Place)), new(r.Part.TaxRatePercent, ExcelLook.Rate), .. Parts(r.Part)]))],
            [Total("Total"), Total(null), Total(null), .. Parts(GstMonth.Add(0m, rows.Select(r => r.Part)), isTotal: true)]);
    }

    private static ExcelSheet WithoutGst(BillMonth month) => Table(
        NoGst, "Items with no GST", "GSTR-1 table 8, less credit notes. We know they have no GST, but not whether they're nil rated or exempt: the accountant puts them in the right column.",
        ["Who bought them", "Going to", "Amount"],
        [26, 18, Amount],
        [.. month.Sums.NoGst.Select(n => Row(new(n.IsToBusiness ? "Businesses" : "Ordinary customers"), new(n.IsOtherState ? "Other states" : "Same state"), ExcelCell.Money(n.Amount)))],
        [Total("Total"), Total(null), ExcelCell.Money(month.Sums.NoGst.Sum(n => n.Amount), true)]);

    private static ExcelSheet Hsn(BillMonth month, string name, string title, IReadOnlyList<MonthHsnRow> rows)
    {
        var units = rows.Select(r => r.Unit).Distinct().ToList();
        var said = string.Join(", ", new[] { "NOS means pieces", units.Contains("g") ? "KGS kilograms" : null, units.Contains("ml") ? "LTR litres" : null }.OfType<string>());
        return Table(
            name, title, $"GSTR-1 table 12, less credit notes. Delivery is counted with the goods it was for. {said}.",
            ["HSN code", "Items", "Unit", "How many", "GST rate (%)", "With GST", "Without GST", .. Taxes(month)],
            [14, 48, 8, 12, 12, Amount, Amount, Amount, Amount, Amount],
            [
                .. rows.Select(r => Row(
                [
                    new(r.Hsn ?? "No code yet"),
                    new(Names([.. r.Items.Select(i => i.Name).Distinct()])),
                    new(r.Unit switch { null => "NOS", "g" => "KGS", _ => "LTR" }),
                    ExcelCell.Count(r.Quantity),
                    new(r.Part.TaxRatePercent, ExcelLook.Rate),
                    ExcelCell.Money(r.Value),
                    .. Parts(r.Part),
                ])),
            ],
            [
                // Pieces and kilograms don't add up to anything.
                Total("Total"), Total(null), Total(null), ExcelCell.Count(units.Count > 1 ? null : rows.Sum(r => r.Quantity), true), Total(null),
                ExcelCell.Money(rows.Sum(r => r.Value), true),
                .. Parts(GstMonth.Add(0m, rows.Select(r => r.Part)), isTotal: true),
            ]);
    }

    private static string Names(IReadOnlyList<string> names)
    {
        const int Most = 5;
        return string.Join(", ", names.Take(Most)) + (names.Count > Most ? $" and {names.Count - Most} more" : string.Empty);
    }

    private static ExcelSheet Numbers(BillMonth month)
    {
        var rows = month.Sums.Numbers;
        return Table(
            NumbersUsed, "Numbers used", "GSTR-1 table 13. Each row is a run of numbers without a gap. Every counter has its own.",
            ["What", "First", "Last", "How many", "Cancelled", "Left"],
            [30, 24, 24, 12, 12, 12],
            [
                .. rows.Select(r => Row(
                    new(r.IsNotes ? "Credit notes" : "Invoices for outward supply"), new(r.First), new(r.Last), ExcelCell.Count(r.Count), ExcelCell.Count(r.Cancelled),
                    ExcelCell.Count(r.Count - r.Cancelled))),
            ],
            [
                Total("Total"), Total(null), Total(null), ExcelCell.Count(rows.Sum(r => r.Count), true), ExcelCell.Count(rows.Sum(r => r.Cancelled), true),
                ExcelCell.Count(rows.Sum(r => r.Count - r.Cancelled), true),
            ]);
    }

    /// <summary>The same top on every sheet: what it is, one line about it, then the headings, which stay in place.</summary>
    private static ExcelSheet Table(
        string name, string title, string note, IReadOnlyList<string> headings, IReadOnlyList<double> widths, IReadOnlyList<IReadOnlyList<ExcelCell>> rows,
        IReadOnlyList<ExcelCell> total) => new(
        name,
        widths,
        [
            Row(new ExcelCell(title, ExcelLook.Title)),
            Row(Said(note)),
            Row(),
            Headings([.. headings]),
            .. rows.Count == 0 ? [Row(Said("None this month."))] : rows.Append(total),
        ],
        HeadingRow: 4);

    private static ExcelCell[] Parts(GstPart part, bool isTotal = false) =>
        [ExcelCell.Money(part.Taxable, isTotal), ExcelCell.Money(part.Igst, isTotal), ExcelCell.Money(part.Cgst, isTotal), ExcelCell.Money(part.Sgst, isTotal)];

    private static string[] Taxes(BillMonth month) => ["IGST", "CGST", month.StateTaxName];

    private static GstPart Minus(GstPart part) => GstMonth.Less(new GstPart(part.TaxRatePercent, 0m, 0m, 0m), part);

    private static IReadOnlyList<ExcelCell> Row(params ExcelCell[] cells) => cells;

    private static IReadOnlyList<ExcelCell> Headings(params string[] names) => [.. names.Select(n => new ExcelCell(n, ExcelLook.Heading))];

    private static ExcelCell Said(string text) => new(text, ExcelLook.Note);

    private static ExcelCell Total(string? text) => new(text, ExcelLook.TotalText);

    /// <summary>The way the GST site writes a state, such as 36-Telangana.</summary>
    private static string? Place(string? code) => code is null ? null : IndianStates.OfCode(code) is { } state ? $"{code}-{state}" : code;

    private static string Many(int count, string one, string many) => $"{count.ToString("N0", Plain)} {(count == 1 ? one : many)}";

    private static string Day(DateOnly day) => day.ToString("d MMMM yyyy", Plain);
}
