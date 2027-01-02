using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Infrastructure.Persistence;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>A month for the accountant. Every sheet has to come to exactly what the bills do, less the credit notes.</summary>
public sealed class GstMonthTests
{
    private const string Home = "36";
    private const string Buyer = "29AAGCB7383J1Z4";
    private static readonly DateOnly January = new(2027, 1, 1);

    private static MonthLine Goods(decimal amount, decimal rate, string? hsn = "0409", decimal quantity = 1m, string name = "Honey") =>
        new(SalesOrderLineKinds.Product, name, hsn, quantity, rate, amount);

    private static MonthLine Delivery(decimal amount, decimal rate) => new(SalesOrderLineKinds.DeliveryFee, "Delivery fee", null, 1m, rate, amount);

    private static IReadOnlyList<GstPart> GstOf(IReadOnlyList<MonthLine> lines, bool toOtherState) => GstSums.Of(
        [.. lines.Select(l => new OrderItem(null, l.Kind, l.Name, string.Empty, 1, OrderAmounts.Line(1, l.Amount, l.TaxRatePercent, 0m, true), null))], toOtherState);

    private static MonthPaper Bill(int number, string place, string? gstNumber, params MonthLine[] lines) => new(
        $"VFA-2627-{number:00000}", January.AddDays(number % 31), IsCancelled: false, $"VFA-{number}", null, GstTypes.Registered, "36ABCDE1234F1Z1", Home, place,
        gstNumber is null ? null : "Green Bowl LLP", gstNumber, lines.Sum(l => l.Amount), 0m, GstOf(lines, place != Home), lines);

    private static MonthPaper Note(int number, MonthPaper bill, params MonthLine[] lines) => bill with
    {
        Number = $"VFAC-2627-{number:00000}",
        Total = lines.Sum(l => l.Amount),
        Gst = GstOf(lines, bill.IsToOtherState),
        Lines = lines,
        Bill = new MonthBillOf(bill.Number, bill.Date, bill.Total, bill.Lines),
    };

    private static BillMonth Month(IReadOnlyList<MonthPaper> papers, string? gstType = GstTypes.Registered) => new(
        January, new DateOnly(2027, 2, 2), new DateTimeOffset(2027, 2, 2, 10, 12, 0, TimeSpan.FromHours(5.5)), "Deccan: Foods / Co", "INR", gstType,
        [.. papers.Select(p => p.SellerGstin).OfType<string>().Distinct()], "SGST", papers, GstMonth.Of(papers), 0, 0, 0);

    [Fact]
    public void EachBillGoesToTheTableGstWantsItIn()
    {
        var shop = Bill(3, Home, null, Goods(250m, 5m)) with { Number = "VFAA-2627-00001", Counter = "Market", PlaceCode = null, OrderNumber = null, Total = 249m, RoundedOff = 1m };
        MonthPaper[] papers =
        [
            Bill(1, Home, null, Goods(210m, 5m), Goods(118m, 18m, "2106", 2m, "Ginger pickle"), Goods(60m, 0m, "0713", 1m, "Toor dal"), Delivery(40m, 5m)),
            Bill(2, "29", Buyer, Goods(1_050m, 5m), Goods(100m, 0m, "0713", 1m, "Toor dal")),
            shop,
            Bill(4, "27", null, Goods(105_000m, 5m, quantity: 200m)),
            Bill(5, "27", null, Goods(100_000m, 5m, quantity: 190m)),
            Bill(6, "27", null, Goods(500m, 5m)) with { IsCancelled = true },
        ];
        var big = Note(2, papers[3], Goods(525m, 5m));
        papers = [.. papers, Note(1, papers[1], Goods(105m, 5m)), big, Note(3, papers[0], Goods(60m, 0m, "0713", 1m, "Toor dal"))];
        var month = GstMonth.Of(papers);

        Assert.Equal((5, 1, 206_827m, 1m), (month.Bills.Count, month.Bills.Cancelled, month.Bills.Total, month.Bills.RoundedOff));
        Assert.Equal((3, 0, 690m), (month.Notes.Count, month.Notes.Cancelled, month.Notes.Total));

        // A big parcel is over a lakh, and not exactly one. What has no GST isn't in these.
        var business = Assert.Single(month.Business);
        Assert.Equal(("VFA-2627-00002", new GstPart(5m, 1_000m, 0m, 0m, 50m)), (business.Paper.Number, business.Part));
        Assert.Equal("VFA-2627-00004", Assert.Single(month.BigParcels).Paper.Number);
        Assert.Equal(["VFAC-2627-00001", "VFAC-2627-00002"], month.NotesOneByOne.Select(n => n.Paper.Number));
        Assert.Equal(
            [
                new MonthPlaceRow("36", false, new GstPart(5m, 476.20m, 11.90m, 11.90m)),
                new MonthPlaceRow("36", false, new GstPart(18m, 100m, 9m, 9m)),
                new MonthPlaceRow("27", true, new GstPart(5m, 95_238.10m, 0m, 0m, 4_761.90m)),
            ],
            month.EveryoneElse);
        // The dal went back, so only the business's is left.
        Assert.Equal([100m, 0m, 0m, 0m], month.NoGst.Select(n => n.Amount));

        // The ₹40 for delivery is part of the honey, and isn't an item.
        Assert.Equal(["0409 5 0 945.00", "0713 0 1 100.00"], month.BusinessHsn.Select(h => $"{h.Hsn} {h.Part.TaxRatePercent} {h.Quantity} {h.Value:0.00}"));
        Assert.Equal(["0409 5 391 204975.00", "0713 0 0 0.00", "2106 18 2 118.00"], month.OrdinaryHsn.Select(h => $"{h.Hsn} {h.Part.TaxRatePercent} {h.Quantity} {h.Value:0.00}"));
        Assert.Empty(month.WithoutHsn);

        // VFA-2627-00003 isn't one of this month's, so the run is in two.
        Assert.Equal(
            ["False VFA-2627-00001 VFA-2627-00002 2 0", "False VFA-2627-00004 VFA-2627-00006 3 1", "False VFAA-2627-00001 VFAA-2627-00001 1 0", "True VFAC-2627-00001 VFAC-2627-00003 3 0"],
            month.Numbers.Select(n => $"{n.IsNotes} {n.First} {n.Last} {n.Count} {n.Cancelled}"));
        AssertAddsUp(papers);
    }

    [Fact]
    public void WhatWasWeighedHasARowOfItsOwn()
    {
        static MonthLine Weighed(decimal amount, int grams, string unit = "g") => Goods(amount, 5m, "0713", grams, "Toor dal, loose") with { Unit = unit };
        var packed = Goods(210m, 5m, "0713", 2m, "Toor dal");
        var mixed = Bill(1, Home, null, packed, Weighed(177.45m, 1_385), Delivery(40m, 5m));
        var loose = Bill(2, Home, null, Weighed(53.13m, 415), Weighed(21m, 250, "ml"));
        // Part of it came back, and they kept the rest for less.
        var back = Note(1, mixed, Weighed(52.50m, 400), Weighed(10.50m, 1) with { Kind = CreditMath.PriceLowered });
        MonthPaper[] papers = [mixed, loose, back];
        var rows = GstMonth.Of(papers).OrdinaryHsn;
        // 1.385 + 0.415 - 0.4 kg. The ₹40 for delivery is shared by what each cost, and a lower price takes no weight off.
        Assert.Equal(["0713  2 231.68", "0713 g 1.400 185.90", "0713 ml 0.25 21.00"], rows.Select(h => $"{h.Hsn} {h.Unit} {h.Quantity} {h.Value:0.00}"));
        Assert.Equal(papers.Sum(p => p.IsNote ? -p.Total : p.Total), rows.Sum(r => r.Value));
        AssertAddsUp(papers);

        var sheet = ExcelReader.Read(BillMonthFile.Write(Month(papers)))["12 HSN ordinary"];
        Assert.Equal(["NOS 2", "KGS 1.4", "LTR 0.25", " "], sheet.Skip(4).Select(r => $"{r[2]} {r[3]:0.###}"));
        Assert.EndsWith("NOS means pieces, KGS kilograms, LTR litres.", (string)sheet[1][0]!, StringComparison.Ordinal);

        // Nothing weighed: as it always was, with the pieces added up.
        sheet = ExcelReader.Read(BillMonthFile.Write(Month([Bill(1, Home, null, packed)])))["12 HSN ordinary"];
        Assert.Equal(["NOS 2", " 2"], sheet.Skip(4).Select(r => $"{r[2]} {r[3]:0.###}"));
        Assert.EndsWith("it was for. NOS means pieces.", (string)sheet[1][0]!, StringComparison.Ordinal);
    }

    [Fact]
    public void AnItemWithoutACodeIsNamed()
    {
        var month = GstMonth.Of([
            Bill(1, Home, null, Goods(100m, 5m, null, 1m, "Ghee"), Goods(100m, 5m, "21", 1m, "Jaggery"), Goods(100m, 5m)),
            Bill(2, Home, null, Delivery(40m, 5m)),
        ]);
        Assert.Equal(["Delivery fee", "Ghee", "Jaggery"], month.WithoutHsn.Select(i => i.Name));
        Assert.Null(month.OrdinaryHsn[^1].Hsn);
    }

    [Fact]
    public void ALateCreditNoteIsListedAndLowersNoGst()
    {
        var bill = Bill(1, Home, null, Goods(1_050m, 5m));
        var late = Note(1, bill, Goods(105m, 0m)) with { LowersGst = false, Gst = [] };
        MonthPaper[] papers = [bill, late];
        var month = GstMonth.Of(papers);
        Assert.Equal((105m, 105m, 0m), (month.Notes.Total, month.Notes.WithoutGst, month.Notes.Gst.Tax));
        Assert.Equal(new GstPart(5m, 1_000m, 25m, 25m), Assert.Single(month.EveryoneElse).Part);
        AssertAddsUp(papers);

        var file = ExcelReader.Read(BillMonthFile.Write(Month(papers)));
        Assert.Equal("Too late to lower GST", file["All credit notes"][4][^1]);
        Assert.Equal(-105m, file["Summary"].Amount("Bills from when there was no GST, and credit notes too late to lower it", "With GST"));
    }

    [Fact]
    public void ABrandWithoutGstGetsOnlyTheListsAndNumbers()
    {
        var bill = Bill(1, Home, null, Goods(100m, 0m)) with { GstType = GstTypes.Composition, Gst = [] };
        var month = Month([bill], GstTypes.Composition);
        Assert.Equal((false, 100m), (month.Sums.HasGst, month.Sums.Bills.Total));
        var file = ExcelReader.Read(BillMonthFile.Write(month));
        Assert.Equal(["Summary", "All bills", "All credit notes", "13 Numbers used"], file.Keys);
        Assert.Contains("on the composition scheme", (string)file["Summary"][1][0]!, StringComparison.Ordinal);
        Assert.DoesNotContain("CGST", file["All bills"][3]);
        Assert.Equal("None this month.", file["All credit notes"][4][0]);
        Assert.Equal(100m, file["All bills"].Amount("Total", "Total"));
    }

    [Fact]
    public void TheFileSaysWhatIsMissing()
    {
        var month = Month([Bill(1, Home, null, Goods(100m, 5m, null, 1m, "=Ghee & <curd>\u0001"))]) with
        {
            Today = new DateOnly(2027, 1, 20), Waiting = 2, ShopOrders = 1, Subscriptions = 3, Gstins = ["29AAGCB7383J1Z4", "36ABCDE1234F1Z1"],
        };
        Assert.Equal("Deccan Foods Co bills 2027-01.xlsx", BillMonthFile.NameOf(month));
        Assert.Equal("తెలుగు పచ్చళ్ళు bills 2027-01.xlsx", BillMonthFile.NameOf(month with { Brand = "తెలుగు పచ్చళ్ళు" }));

        var file = ExcelReader.Read(BillMonthFile.Write(month));
        var said = file["Summary"].Where(r => r.Length == 1).Select(r => (string)r[0]!).ToList();
        Assert.Contains("The month isn't over. This has the bills up to 20 January 2027.", said);
        Assert.Contains("2 orders have no bill yet, or a credit note is missing. They aren't in this file.", said);
        Assert.Contains("No HSN code of 4 digits or more: =Ghee & <curd>.", said);
        Assert.Contains("1 order from Shopify or WooCommerce isn't in this file, because that shop makes the bills.", said);
        Assert.Contains("3 subscriptions or prepaid cards were sold. They have no bill, so they aren't in this file.", said);
        Assert.Contains("The bills have 2 GST numbers: 29AAGCB7383J1Z4, 36ABCDE1234F1Z1. Each needs its own return, and this file has all of them together.", said);
        Assert.Contains("1 January 2027 to 31 January 2027. Made on 2 February 2027 at 10:12. Amounts are in INR.", said);
        // Text is text, whatever it starts with.
        Assert.Equal("=Ghee & <curd>", file["12 HSN ordinary"][4][1]);
        Assert.Equal(January.AddDays(1).ToExcel(), file["All bills"][4][1]);
    }

    /// <summary>Made-up months, always the same ones, with every kind of bill and refund. 20,000 bills in all.</summary>
    [Fact]
    public void EveryMadeUpMonthAddsUpToThePaisa()
    {
        var dice = new Random(20270101);
        decimal[] rates = [0m, 0.25m, 3m, 5m, 12m, 18m, 28m, 40m];
        string?[] codes = ["0409", "2106", "0713", "19", null];
        for (var i = 0; i < 400; i++)
        {
            var papers = new List<MonthPaper>();
            var (number, note) = (0, 0);
            for (var b = 0; b < 50; b++)
            {
                var isCounter = dice.Next(4) == 0;
                var place = isCounter ? Home : dice.Next(2) == 0 ? Home : dice.Next(2) == 0 ? "29" : "27";
                var gstNumber = !isCounter && dice.Next(4) == 0 ? Buyer : null;
                var isBig = dice.Next(6) == 0;
                var orders = Enumerable.Range(0, dice.Next(1, 6)).Select(_ => new BillableLine(
                    Guid.NewGuid(), Guid.NewGuid(), SalesOrderLineKinds.Product, $"Item {dice.Next(9)}", codes[dice.Next(codes.Length)], dice.Next(1, 9), 0,
                    dice.Next(0, isBig ? 4_000_000 : 90_000) / 100m, rates[dice.Next(rates.Length)], 0m, true, 0m, false)).ToList();
                if (!isCounter && dice.Next(3) > 0)
                {
                    orders.Add(new BillableLine(Guid.NewGuid(), null, SalesOrderLineKinds.DeliveryFee, "Delivery fee", null, 1, 0, dice.Next(1, 30_000) / 100m, 0m, 0m, false, 0m, false));
                }

                var rated = BillMath.Rate(GstTypes.Registered, orders, today: false);
                var sum = rated.Header.Total;
                // Money off, money kept, or what it costs.
                var worth = isCounter ? sum : dice.Next(5) switch { 0 => OrderAmounts.Money(sum * dice.Next(1, 100) / 100m), 1 => sum + dice.Next(0, 9_000) / 100m, _ => sum };
                var bill = BillMath.Work(GstTypes.Registered, rated, worth, place != Home);
                var rounded = isCounter ? bill.Total - Math.Floor(bill.Total) : 0m;
                var paper = new MonthPaper(
                    isCounter ? $"VFAA-2627-{++number:00000}" : $"VFA-2627-{++number:00000}", January.AddDays(dice.Next(31)), dice.Next(12) == 0, "VFA-1", isCounter ? "Market" : null,
                    GstTypes.Registered, "36ABCDE1234F1Z1", Home, isCounter ? null : place, gstNumber is null ? null : "Green Bowl LLP", gstNumber, bill.Total - rounded, rounded, bill.Gst,
                    [.. bill.Items.Select(x => new MonthLine(x.Item.Kind, x.Item.Name, x.Hsn, x.Item.Quantity, x.Amounts.TaxRatePercent, x.Amounts.Total))]);
                // A bill from before the month isn't in it, but its credit notes are.
                if (dice.Next(8) > 0)
                {
                    papers.Add(paper);
                }

                if (paper.IsCancelled || paper.Total <= 0m || dice.Next(3) > 0)
                {
                    continue;
                }

                IReadOnlyList<BilledLine> left = [.. paper.Lines.Select(l => new BilledLine(Guid.NewGuid(), null, null, l.Kind, l.Name, l.TaxRatePercent, (int)l.Quantity, l.Amount))];
                var hsn = left.Zip(paper.Lines).ToDictionary(x => x.First.Id, x => x.Second.Hsn);
                var (gstLeft, owed) = (paper.Gst, paper.Total);
                var makesAllOff = dice.Next(3) == 0;
                for (var step = 0; owed > 0m && step < 3; step++)
                {
                    var off = makesAllOff && step == 2 ? owed : Math.Max(OrderAmounts.Money(owed * dice.Next(1, 90) / 100m), 0.01m);
                    var credit = CreditMath.Work(
                        left, gstLeft, rounded, off, [.. left.Where(l => l.QuantityLeft > 0 && dice.Next(3) == 0).Select(l => new CreditedItem(null, l.ProductId, l.Kind, 1, OrderAmounts.Money(l.Left / l.QuantityLeft)))],
                        lowersGst: true);
                    papers.Add(paper with
                    {
                        Number = $"VFAC-2627-{++note:00000}",
                        IsCancelled = false,
                        Total = credit.Total,
                        RoundedOff = credit.RoundedOff,
                        Gst = credit.Gst,
                        Lines = [.. credit.Lines.Select(l => new MonthLine(
                            l.Kind == CreditMath.PriceLowered && l.Of.Kind != SalesOrderLineKinds.Product ? l.Of.Kind : l.Kind, l.Of.Name, hsn[l.Of.Id], l.Quantity, l.Of.TaxRatePercent, l.Amount))],
                        Bill = new MonthBillOf(paper.Number, paper.Date, paper.Total, paper.Lines),
                    });
                    left = [.. left.Select(l => l with
                    {
                        Left = l.Left - credit.Lines.Where(c => c.Of.Id == l.Id).Sum(c => c.Amount),
                        QuantityLeft = l.QuantityLeft - credit.Lines.Where(c => c.Of.Id == l.Id && c.Kind != CreditMath.PriceLowered).Sum(c => c.Quantity),
                    })];
                    gstLeft = [.. gstLeft.Select(g => credit.Gst.FirstOrDefault(c => c.TaxRatePercent == g.TaxRatePercent) is { } c ? GstMonth.Less(g, c) : g)];
                    owed -= credit.Total;
                }
            }

            AssertAddsUp(papers);
            if (i % 40 == 0)
            {
                AssertFileAddsUp(Month(papers));
            }
        }
    }

    /// <summary>A bill and the notes that take all of it off leave nothing anywhere, not even under an HSN code.</summary>
    [Fact]
    public void ABillThatIsAllTakenOffLeavesNothing()
    {
        var bill = Bill(1, Home, null, Goods(333.33m, 5m, "2106"), Goods(111.11m, 5m), Goods(55.55m, 18m, null), Delivery(40.01m, 5m));
        var month = GstMonth.Of([bill, Note(1, bill, [.. bill.Lines])]);
        Assert.All(month.EveryoneElse, r => Assert.Equal((0m, 0m), (r.Part.Taxable, r.Part.Tax)));
        Assert.All(month.OrdinaryHsn, r => Assert.Equal((0m, 0m, 0m, 0m), (r.Quantity, r.Part.Taxable, r.Part.Cgst, r.Part.Sgst)));
    }

    private static void AssertAddsUp(IReadOnlyList<MonthPaper> papers)
    {
        var month = GstMonth.Of(papers);
        foreach (var sum in new[] { month.Bills, month.Notes })
        {
            Assert.Equal(sum.Total, sum.Gst.Taxable + sum.Gst.Tax + sum.WithoutGst - sum.RoundedOff);
        }

        var net = GstMonth.Less(month.Bills.Gst, month.Notes.Gst);
        Assert.Equal(net, month.InSheets);
        Assert.Equal(net, GstMonth.Add(0m, month.BusinessHsn.Concat(month.OrdinaryHsn).Select(h => h.Part)));
        Assert.All(month.BusinessHsn.Concat(month.OrdinaryHsn), h => Assert.True(h.Part.Igst != 0m || h.Part.Cgst == h.Part.Sgst));
        Assert.Equal(papers.Count, month.Numbers.Sum(n => n.Count));
        Assert.Equal(papers.Count(p => p.IsCancelled), month.Numbers.Sum(n => n.Cancelled));

        // The goods of a business are never under ordinary customers, as GST checks.
        var toBusiness = papers.Where(p => p is { IsCancelled: false, IsToBusiness: true }).Sum(p => (p.IsNote ? -1 : 1) * p.Gst.Sum(g => g.Taxable + g.Tax));
        Assert.Equal(toBusiness, month.BusinessHsn.Sum(h => h.Value));
    }

    /// <summary>Only from what's written in the file, as an accountant would.</summary>
    private static void AssertFileAddsUp(BillMonth month)
    {
        var file = ExcelReader.Read(BillMonthFile.Write(month));
        var left = month.Sums.Bills.Total - month.Sums.Notes.Total;
        var summary = file["Summary"];
        Assert.Equal(left, summary.Amount("What's left", "Amount"));
        foreach (var column in new[] { "Without GST", "IGST", "CGST", "SGST", "GST", "With GST" })
        {
            var byRate = summary.Amount("What's left", column, which: 1);
            Assert.Equal(byRate, summary.Amount("These five together", column));
            Assert.Equal(byRate, summary.Amount("12 HSN business", column) + summary.Amount("12 HSN ordinary", column));
        }

        var paise = month.Sums.Bills.RoundedOff - month.Sums.Notes.RoundedOff;
        Assert.Equal(left + paise, summary.Amount("What's left", "With GST", which: 1));
        foreach (var column in new[] { "Without GST", "IGST", "CGST", "SGST" })
        {
            foreach (var sheet in new[] { "4 Business bills", "5 Big parcels", "7 Everyone else", "9B Credit notes", "12 HSN business", "12 HSN ordinary" })
            {
                var rows = file[sheet];
                var at = rows[3].ToList().IndexOf(column);
                var total = rows.Count > 5 ? (decimal)rows[^1][at]! : 0m;
                Assert.Equal(total, rows.Count > 5 ? rows[4..^1].Sum(r => (decimal)r[at]!) : 0m);
                Assert.Equal(sheet[0] == '9' ? -total : total, summary.Amount(sheet, column));
            }
        }

        foreach (var (sheet, count) in new[] { ("All bills", month.Sums.Bills), ("All credit notes", month.Sums.Notes) })
        {
            var rows = file[sheet];
            var at = rows[3].ToList().IndexOf("Total");
            Assert.Equal(count.Total, rows.Amount("Total", "Total"));
            Assert.Equal(count.Total, rows[4..^1].Sum(r => (decimal?)r[at] ?? 0m));
            Assert.Equal(count.Count + count.Cancelled, rows.Count - 5);
            Assert.Equal(count.Cancelled, rows.Count(r => r.Length > 0 && Equals(r[^1], "Cancelled")));
        }
    }
}
