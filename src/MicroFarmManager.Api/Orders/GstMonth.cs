using System.Globalization;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;

namespace MicroFarmManager.Api.Orders;

/// <summary>A line of a bill, or of a credit note.</summary>
/// <param name="Hsn">The code it has on the bill, or else the one its product has today. Null when neither has one.</param>
/// <param name="Amount">With GST.</param>
internal sealed record MonthLine(string Kind, string Name, string? Hsn, decimal Quantity, decimal TaxRatePercent, decimal Amount)
{
    /// <summary>The product it's a size of, where its HSN code is set.</summary>
    public Guid? ProductGroupId { get; init; }

    /// <summary>g or ml when it was weighed at the counter. Its <see cref="Quantity"/> is then in that.</summary>
    public string? Unit { get; init; }

    /// <summary>The return counts pieces, kilograms or litres.</summary>
    public decimal Counted => Unit is null ? Quantity : Quantity / 1000m;

    public bool IsProduct => Kind == SalesOrderLineKinds.Product;

    /// <summary>It's an item, or a lower price for one.</summary>
    public bool IsForGoods => Kind is SalesOrderLineKinds.Product or CreditMath.PriceLowered;
}

/// <summary>A bill or a credit note, with what the monthly GST return needs from it.</summary>
/// <param name="GstType">registered, composition or unregistered. Null on bills from before this was kept.</param>
/// <param name="HomeCode">The brand's state, and <paramref name="PlaceCode"/> the one the parcel goes to. A counter bill only has the brand's.</param>
/// <param name="BusinessName">Null for an ordinary customer, so the file never says who they are.</param>
/// <param name="Gst">As it was written down when it was made. Empty when it has none.</param>
internal sealed record MonthPaper(
    string Number,
    DateOnly Date,
    bool IsCancelled,
    string? OrderNumber,
    string? Counter,
    string? GstType,
    string? SellerGstin,
    string? HomeCode,
    string? PlaceCode,
    string? BusinessName,
    string? BusinessGstin,
    decimal Total,
    decimal RoundedOff,
    IReadOnlyList<GstPart> Gst,
    IReadOnlyList<MonthLine> Lines)
{
    /// <summary>The bill a credit note takes off from. Null on a bill.</summary>
    public MonthBillOf? Bill { get; init; }

    /// <summary>False on a credit note that came after the last date for taking GST off.</summary>
    public bool LowersGst { get; init; } = true;

    public bool IsNote => Bill is not null;

    /// <summary>It's from a time when the brand charged GST.</summary>
    public bool HasGst => GstType == GstTypes.Registered || (GstType is null && Gst.Count > 0);

    /// <summary>It's in the return. A credit note that came too late isn't, and neither is a bill without GST.</summary>
    public bool IsInReturn => HasGst && LowersGst;

    public bool IsToBusiness => BusinessGstin is not null;

    public bool IsToOtherState => (PlaceCode ?? HomeCode) != HomeCode;

    public string? Place => PlaceCode ?? HomeCode;

    /// <summary>An ordinary customer's parcel to another state that's worth so much that GST wants it one by one.</summary>
    public bool IsBigParcel => !IsToBusiness && IsToOtherState && (Bill?.Total ?? Total) > GstMonth.BigParcelAbove;

    public bool IsOneByOne => IsToBusiness || IsBigParcel;
}

/// <param name="Lines">All of the bill's lines, so a note for its delivery charge gets the HSN codes of its goods.</param>
internal sealed record MonthBillOf(string Number, DateOnly Date, decimal Total, IReadOnlyList<MonthLine> Lines);

/// <summary>One rate of one bill or credit note.</summary>
internal sealed record MonthRow(MonthPaper Paper, GstPart Part);

/// <param name="Part">What the bills come to, less what the credit notes took off.</param>
internal sealed record MonthPlaceRow(string? Place, bool IsOtherState, GstPart Part);

/// <param name="Amount">Less what the credit notes took off.</param>
internal sealed record MonthNoGstRow(bool IsOtherState, bool IsToBusiness, decimal Amount);

/// <param name="ProductGroupId">Null when it isn't one of the brand's products any more, and for delivery on its own.</param>
public sealed record MonthItem(Guid? ProductGroupId, string Name);

/// <param name="Hsn">Null for items nobody gave a code.</param>
/// <param name="Items">What was sold under it, the biggest first.</param>
/// <param name="Unit">g or ml for what was weighed, which has a row of its own. Null for packs.</param>
/// <param name="Quantity">In packs, kilograms or litres. Delivery isn't counted, and a lower price takes nothing off it.</param>
internal sealed record MonthHsnRow(string? Hsn, string? Unit, IReadOnlyList<MonthItem> Items, decimal Quantity, GstPart Part)
{
    public decimal Value => Part.Taxable + Part.Tax;
}

/// <summary>Numbers that follow each other without a gap.</summary>
internal sealed record MonthNumbers(bool IsNotes, string First, string Last, int Count, int Cancelled);

/// <summary>What bills or credit notes come to, without the cancelled ones.</summary>
/// <param name="Rates">For each GST rate. What has no GST is at 0.</param>
/// <param name="WithoutGst">From when the brand didn't charge GST, and credit notes that came too late to lower it.</param>
internal sealed record MonthSum(int Count, int Cancelled, decimal Total, decimal RoundedOff, decimal WithoutGst, IReadOnlyList<GstPart> Rates)
{
    public GstPart Gst => GstMonth.Add(0m, Rates);
}

/// <summary>
/// A month of bills, added up the way the monthly GST return (GSTR-1) asks for it. Every amount comes from what was
/// written down with the bill, so the sheets, the bills and what the customers got can't disagree by a paisa.
/// </summary>
internal sealed record GstMonth(
    MonthSum Bills,
    MonthSum Notes,
    IReadOnlyList<MonthRow> Business,
    IReadOnlyList<MonthRow> BigParcels,
    IReadOnlyList<MonthPlaceRow> EveryoneElse,
    IReadOnlyList<MonthNoGstRow> NoGst,
    IReadOnlyList<MonthRow> NotesOneByOne,
    IReadOnlyList<MonthHsnRow> BusinessHsn,
    IReadOnlyList<MonthHsnRow> OrdinaryHsn,
    IReadOnlyList<MonthNumbers> Numbers)
{
    /// <summary>GST wants bills above this one by one when an ordinary customer's parcel goes to another state.</summary>
    public const decimal BigParcelAbove = 100_000m;

    private const int ShortestHsn = 4;

    /// <summary>The brand charged GST on something this month.</summary>
    public bool HasGst { get; init; }

    /// <summary>What's sold without an HSN code of at least four digits, which the return needs.</summary>
    public IReadOnlyList<MonthItem> WithoutHsn =>
        [.. BusinessHsn.Concat(OrdinaryHsn).Where(h => h.Hsn is not { Length: >= ShortestHsn }).SelectMany(h => h.Items).Distinct().OrderBy(i => i.Name, StringComparer.Ordinal)];

    /// <summary>The return's sheets for bills and notes, put together again. It has to be what the bills come to, less the notes.</summary>
    public GstPart InSheets
    {
        get
        {
            var bills = Add(0m, [.. Business.Concat(BigParcels).Select(r => r.Part), .. EveryoneElse.Select(r => r.Part)]);
            var notes = Add(0m, NotesOneByOne.Select(r => r.Part));
            return Less(bills, notes) with { Taxable = bills.Taxable - notes.Taxable + NoGst.Sum(n => n.Amount) };
        }
    }

    public static GstMonth Of(IReadOnlyList<MonthPaper> papers)
    {
        var live = papers.Where(p => !p.IsCancelled).ToList();
        var (bills, notes) = (live.Where(p => !p.IsNote).ToList(), live.Where(p => p.IsNote).ToList());
        var counted = live.Where(p => p.IsInReturn).ToList();
        var taxed = counted.SelectMany(p => p.Gst.Where(g => g.TaxRatePercent > 0m).Select(g => new MonthRow(p, g))).ToList();
        var oneByOne = taxed.Where(r => r.Paper.IsOneByOne).ToList();
        return new GstMonth(
            SumOf(bills, papers.Count(p => p is { IsNote: false, IsCancelled: true })),
            SumOf(notes, papers.Count(p => p is { IsNote: true, IsCancelled: true })),
            [.. oneByOne.Where(r => !r.Paper.IsNote && r.Paper.IsToBusiness)],
            [.. oneByOne.Where(r => !r.Paper.IsNote && !r.Paper.IsToBusiness)],
            [
                .. taxed.Where(r => !r.Paper.IsOneByOne)
                    .GroupBy(r => (r.Paper.Place, r.Paper.IsToOtherState, r.Part.TaxRatePercent))
                    .OrderBy(g => g.Key.IsToOtherState).ThenBy(g => g.Key.Place, StringComparer.Ordinal).ThenBy(g => g.Key.TaxRatePercent)
                    .Select(g => new MonthPlaceRow(g.Key.Place, g.Key.IsToOtherState, Net(g.Key.TaxRatePercent, g))),
            ],
            WithoutGst(counted),
            [.. oneByOne.Where(r => r.Paper.IsNote)],
            Hsn([.. counted.Where(p => p.IsToBusiness)]),
            Hsn([.. counted.Where(p => !p.IsToBusiness)]),
            [.. Runs(papers, isNotes: false), .. Runs(papers, isNotes: true)])
        {
            HasGst = counted.Count > 0,
        };
    }

    public static GstPart Add(decimal rate, IEnumerable<GstPart> parts) =>
        parts.Aggregate(new GstPart(rate, 0m, 0m, 0m), (sum, p) => new GstPart(rate, sum.Taxable + p.Taxable, sum.Cgst + p.Cgst, sum.Sgst + p.Sgst, sum.Igst + p.Igst));

    public static GstPart Less(GstPart part, GstPart off) =>
        new(part.TaxRatePercent, part.Taxable - off.Taxable, part.Cgst - off.Cgst, part.Sgst - off.Sgst, part.Igst - off.Igst);

    private static MonthSum SumOf(IReadOnlyList<MonthPaper> papers, int cancelled)
    {
        var counted = papers.Where(p => p.IsInReturn).ToList();
        return new MonthSum(
            papers.Count,
            cancelled,
            papers.Sum(p => p.Total),
            papers.Sum(p => p.RoundedOff),
            papers.Where(p => !p.IsInReturn).Sum(p => p.Total + p.RoundedOff),
            [.. counted.SelectMany(p => p.Gst).GroupBy(g => g.TaxRatePercent).OrderBy(g => g.Key).Select(g => Add(g.Key, g))]);
    }

    private static GstPart Net(decimal rate, IEnumerable<MonthRow> rows)
    {
        var all = rows.ToLookup(r => r.Paper.IsNote, r => r.Part);
        return Less(Add(rate, all[false]), Add(rate, all[true]));
    }

    /// <summary>The return has one line for each of these four, even when it's empty.</summary>
    private static MonthNoGstRow[] WithoutGst(IReadOnlyList<MonthPaper> papers)
    {
        decimal Amount(bool isOther, bool isBusiness) => papers
            .Where(p => p.IsToOtherState == isOther && p.IsToBusiness == isBusiness)
            .Sum(p => p.Gst.Where(g => g.TaxRatePercent == 0m).Sum(g => g.Taxable) * (p.IsNote ? -1 : 1));
        return
        [
            new(true, true, Amount(true, true)), new(false, true, Amount(false, true)),
            new(true, false, Amount(true, false)), new(false, false, Amount(false, false)),
        ];
    }

    private static List<MonthHsnRow> Hsn(IReadOnlyList<MonthPaper> papers) =>
    [
        .. papers.SelectMany(ByHsn).GroupBy(s => (s.Hsn, s.Unit, s.Part.TaxRatePercent))
            .OrderBy(g => g.Key.Hsn is null).ThenBy(g => g.Key.Hsn, StringComparer.Ordinal).ThenBy(g => g.Key.TaxRatePercent)
            .ThenBy(g => g.Key.Unit, StringComparer.Ordinal)
            .Select(g => new MonthHsnRow(
                g.Key.Hsn,
                g.Key.Unit,
                [.. g.SelectMany(s => s.Items).GroupBy(i => i.Item).OrderByDescending(i => i.Sum(x => x.Amount)).ThenBy(i => i.Key.Name, StringComparer.Ordinal).Select(i => i.Key)],
                g.Sum(s => s.IsNote ? -s.Quantity : s.Quantity),
                Less(Add(g.Key.TaxRatePercent, g.Where(s => !s.IsNote).Select(s => s.Part)), Add(g.Key.TaxRatePercent, g.Where(s => s.IsNote).Select(s => s.Part))))),
    ];

    private sealed record HsnShare(string? Hsn, string? Unit, bool IsNote, decimal Quantity, GstPart Part, IReadOnlyList<(MonthItem Item, decimal Amount)> Items);

    /// <summary>
    /// A bill's GST shared between the HSN codes on it, packs apart from what was weighed. Delivery goes with the goods, so it's shared by what those cost.
    /// For each rate the shares are exactly what the bill says.
    /// </summary>
    private static IEnumerable<HsnShare> ByHsn(MonthPaper paper)
    {
        foreach (var part in paper.Gst)
        {
            var lines = paper.Lines.Where(l => l.TaxRatePercent == part.TaxRatePercent).ToList();
            var goods = lines.Where(l => l.IsForGoods).ToList();
            var extra = lines.Where(l => !l.IsForGoods).Sum(l => l.Amount);
            // The same order every time, so a note that takes off all of a bill takes off exactly what it had.
            var billed = (paper.Bill?.Lines ?? paper.Lines).Where(l => l.IsProduct && l.TaxRatePercent == part.TaxRatePercent).ToList();
            var sold = billed
                .GroupBy(l => (l.Hsn, l.Unit)).OrderBy(g => g.Key.Hsn, StringComparer.Ordinal).ThenBy(g => g.Key.Unit, StringComparer.Ordinal)
                .Select(g => (Of: g.Key, Amount: g.Sum(l => l.Amount), Quantity: g.Sum(l => l.Counted)))
                .ToList();
            var worth = sold.Any(s => s.Amount > 0m) ? sold.Select(s => s.Amount).ToList() : [.. sold.Select(s => s.Quantity)];
            var extras = sold.Count == 0 ? [(Of: (Hsn: (string?)null, Unit: (string?)null), Amount: extra)] : sold.Zip(Share(extra, worth), (s, share) => (s.Of, Amount: share));
            var amounts = goods.Select(l => (Of: (l.Hsn, l.Unit), l.Amount)).Concat(extras)
                .GroupBy(a => a.Of).OrderBy(g => g.Key.Hsn, StringComparer.Ordinal).ThenBy(g => g.Key.Unit, StringComparer.Ordinal)
                .Select(g => (Of: g.Key, Amount: g.Sum(a => a.Amount)))
                .Where(a => a.Amount != 0m || goods.Any(l => (l.Hsn, l.Unit) == a.Of))
                .ToList();

            var values = amounts.Select(a => a.Amount).ToList();
            var (cgst, sgst, igst) = (Share(part.Cgst, values), Share(part.Sgst, values), Share(part.Igst, values));
            for (var i = 0; i < amounts.Count; i++)
            {
                var own = goods.Where(l => (l.Hsn, l.Unit) == amounts[i].Of).ToList();
                var named = own.Concat(billed.Where(l => (l.Hsn, l.Unit) == amounts[i].Of)).ToList();
                yield return new HsnShare(
                    amounts[i].Of.Hsn,
                    amounts[i].Of.Unit,
                    paper.IsNote,
                    own.Where(l => l.IsProduct).Sum(l => l.Counted),
                    new GstPart(part.TaxRatePercent, values[i] - cgst[i] - sgst[i] - igst[i], cgst[i], sgst[i], igst[i]),
                    [.. (named.Count > 0 ? named : lines).Select(l => (new MonthItem(l.ProductGroupId, l.Name.Trim()), l.Amount))]);
            }
        }
    }

    /// <summary>Shares an amount by what each part is. Together they're exactly the amount.</summary>
    private static decimal[] Share(decimal amount, IReadOnlyList<decimal> parts)
    {
        var all = parts.Sum();
        decimal soFar = 0m, given = 0m;
        return [.. parts.Select(part =>
        {
            soFar += part;
            var share = all <= 0m ? 0m : OrderAmounts.Money(amount * soFar / all) - given;
            given += share;
            return share;
        })];
    }

    private static IEnumerable<MonthNumbers> Runs(IReadOnlyList<MonthPaper> papers, bool isNotes)
    {
        var numbers = papers.Where(p => p.IsNote == isNotes)
            .Select(p => (Paper: p, At: Split(p.Number)))
            .OrderBy(p => p.At.Start, StringComparer.Ordinal).ThenBy(p => p.At.Number).ToList();
        for (var from = 0; from < numbers.Count;)
        {
            var to = from + 1;
            while (to < numbers.Count && numbers[to].At.Start == numbers[from].At.Start && numbers[to].At.Number == numbers[to - 1].At.Number + 1)
            {
                to++;
            }

            yield return new MonthNumbers(
                isNotes, numbers[from].Paper.Number, numbers[to - 1].Paper.Number, to - from, numbers[from..to].Count(n => n.Paper.IsCancelled));
            from = to;
        }
    }

    /// <summary>What every number of a run starts with, and the count at its end.</summary>
    private static (string Start, long Number) Split(string number)
    {
        var digits = number.Length - number.AsSpan().TrimEnd("0123456789").Length;
        return digits is > 0 and <= 18
            ? (number[..^digits], long.Parse(number.AsSpan(number.Length - digits), NumberStyles.None, CultureInfo.InvariantCulture))
            : (number, 0);
    }
}
