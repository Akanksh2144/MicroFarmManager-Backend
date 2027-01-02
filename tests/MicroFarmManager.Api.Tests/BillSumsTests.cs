using MicroFarmManager.Api.Orders;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>What our bill to a brand is made of, and the GST on top.</summary>
public sealed class BillSumsTests
{
    private static WaitingExtra Extra(string kind, decimal left) => new(Guid.NewGuid(), kind, $"A {kind} line", left, new(2027, 4, 12));

    private static decimal[] Amounts(decimal fee, params WaitingExtra[] waiting) => [.. BillSums.Lines("Online selling, April 2027", fee, waiting).Select(l => l.Amount)];

    [Fact]
    public void ABillIsTheMonthThenWhatWasAddedThenWhatComesOff()
    {
        var (off, setup) = (Extra("off", 500m), Extra("setup", 25_000m));
        var lines = BillSums.Lines("Online selling, April 2027", 6_000m, [off, setup]);
        Assert.Equal(["fee", "setup", "off"], lines.Select(l => l.Kind));
        Assert.Equal([6_000m, 25_000m, -500m], lines.Select(l => l.Amount));
        Assert.Equal([null, setup.Id, off.Id], lines.Select(l => l.ExtraId));
        Assert.Equal("Online selling, April 2027", lines[0].Label);
    }

    [Fact]
    public void SomethingOffNeverTakesABillBelowZero()
    {
        Assert.Equal([4_000m, -4_000m], Amounts(4_000m, Extra("off", 6_000m)));
        Assert.Equal([4_000m, -3_000m, -1_000m], Amounts(4_000m, Extra("off", 3_000m), Extra("off", 2_000m)));
        Assert.Equal([4_000m, -4_000m], Amounts(4_000m, Extra("off", 4_000m), Extra("off", 2_000m)));
    }

    [Fact]
    public void WithNothingToPayForThereIsNoBill()
    {
        Assert.Empty(Amounts(0m));
        Assert.Empty(Amounts(0m, Extra("off", 500m)));
        Assert.Equal([25_000m, -500m], Amounts(0m, Extra("off", 500m), Extra("setup", 25_000m)));
        Assert.Equal([4_000m], Amounts(4_000m, Extra("extra", 0m)));
    }

    [Theory]
    [InlineData(31_000, 2_790, 5_580)]
    [InlineData(4_000, 360, 720)]
    [InlineData(4_000.03, 360, 720.01)]
    [InlineData(5_910.55, 531.95, 1_063.9)]
    [InlineData(0, 0, 0)]
    public void GstIsHalfAndHalfAtHomeAndAllOfItElsewhere(decimal subtotal, decimal half, decimal whole)
    {
        Assert.Equal(new BillGst(18m, half, half, 0m), BillSums.Gst(subtotal, 18m, toOtherState: false));
        Assert.Equal(new BillGst(18m, 0m, 0m, whole), BillSums.Gst(subtotal, 18m, toOtherState: true));
        Assert.Equal(new BillGst(null, 0m, 0m, 0m), BillSums.Gst(subtotal, null, toOtherState: true));
    }

    [Theory]
    [InlineData("2027-03-31", "MFM-2627-0001")]
    [InlineData("2027-04-01", "MFM-2728-0001")]
    [InlineData("2028-01-01", "MFM-2728-0001")]
    public void ANumberHasItsTaxYearAndFitsWhatGstAllows(string day, string number)
    {
        Assert.Equal(number, PlatformBills.NumberText("MFM", DateOnly.ParseExact(day, "yyyy-MM-dd"), 1));
        Assert.Equal(16 - 1, PlatformBills.NumberText("ABCDE", DateOnly.ParseExact(day, "yyyy-MM-dd"), 9_999).Length);
    }

    [Fact]
    public void AnEmailSaysHowMuchAndByWhenAndNeverWhereToSendIt()
    {
        var letter = PlatformBills.Letter("Salt & Seed <Tools>", new(2027, 4, 1), 36_580m, new(2027, 5, 10), "https://panel.example.com/settings?tab=plan&bill=1");
        Assert.Equal("Your bill for April 2027 is ₹36,580", letter.Subject);
        Assert.Contains("Your bill for April 2027 is ₹36,580. Please pay it by 10 May 2027.", letter.Text, StringComparison.Ordinal);
        Assert.Contains("https://panel.example.com/settings?tab=plan&bill=1", letter.Text, StringComparison.Ordinal);
        Assert.Contains("Salt &amp; Seed &lt;Tools&gt;", letter.Html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://panel.example.com/settings?tab=plan&amp;bill=1\"", letter.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void AReminderSaysWhatIsOwedAndTheDayBeforeAnythingStops()
    {
        static OwnerLetter Of(string kind, decimal left = 4_720m) => BillNotices.Letter(
            kind, "Test Maker", "Salt & Seed", new(2027, 4, 1), left, 4_720m, new(2027, 5, 10), new(2027, 5, 25), "https://panel.example.com", Guid.Empty);

        Assert.Equal(
            ("Your bill for April 2027 is due on 10 May 2027", "Your bill for April 2027 is ₹4,720. Please pay it by 10 May 2027."),
            (Of(BillNoticeKinds.DueSoon).Subject, Assert.Single(Of(BillNoticeKinds.DueSoon).Lines)));
        Assert.Equal("₹720 is still to pay on your bill for April 2027. It was due on 10 May 2027.", Assert.Single(Of(BillNoticeKinds.Late, 720m).Lines));
        var warning = Of(BillNoticeKinds.MayPause);
        Assert.Equal("Please pay by 24 May 2027 to keep your online orders on", warning.Subject);
        Assert.Contains("we may pause your online orders from 25 May 2027. Your panel, your shop counter and the orders you already have keep working.", warning.Text, StringComparison.Ordinal);
        Assert.Contains("https://panel.example.com/settings?tab=plan&bill=", warning.Text, StringComparison.Ordinal);
        Assert.Contains("Customers can't place new online orders until it's paid.", Of(BillNoticeKinds.Paused).Text, StringComparison.Ordinal);
        var on = Of(BillNoticeKinds.Started);
        Assert.Equal("Customers can place online orders with Salt & Seed again.", Assert.Single(on.Lines));
        Assert.Contains("https://panel.example.com/orders", on.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2027-05-24", 100, 0, false, false)]
    [InlineData("2027-05-25", 100, 0, false, true)]
    [InlineData("2027-05-25", 100, 99, false, true)]
    [InlineData("2027-05-25", 100, 100, false, false)]
    [InlineData("2027-05-25", 100, 0, true, false)]
    public void ABrandIsPausedOnlyForABillItWasWarnedAbout(string today, decimal total, decimal covered, bool isChecking, bool may)
    {
        var bill = new PlatformBill(Guid.Empty, Guid.Empty, "MFM-2728-0001", new(2027, 4, 1), new(2027, 5, 1), new(2027, 5, 10), total, covered, isChecking, false, new(2027, 5, 25));
        Assert.Equal(may, bill.MayPauseOn(DateOnly.ParseExact(today, "yyyy-MM-dd")));
        Assert.False((bill with { PauseFrom = null }).MayPauseOn(DateOnly.MaxValue));
    }

    [Theory]
    [InlineData(100, 0, false, "2027-05-10", "to_pay")]
    [InlineData(100, 0, false, "2027-05-11", "late")]
    [InlineData(100, 99.99, false, "2027-05-11", "late")]
    [InlineData(100, 40, true, "2027-05-11", "checking")]
    [InlineData(100, 100, false, "2027-05-11", "paid")]
    [InlineData(0, 0, false, "2027-05-11", "paid")]
    public void ABillIsOneThingAtATime(decimal total, decimal covered, bool isChecking, string today, string step)
    {
        var bill = new PlatformBill(Guid.Empty, Guid.Empty, "MFM-2728-0001", new(2027, 4, 1), new(2027, 5, 1), new(2027, 5, 10), total, covered, isChecking, false, null);
        Assert.Equal(step, bill.StepOn(DateOnly.ParseExact(today, "yyyy-MM-dd")));
    }

    [Theory]
    [InlineData(1, 0, 4_000)]
    [InlineData(1, 15, 2_000)]
    [InlineData(10, 11, 1_333)]
    [InlineData(1, 30, 0)]
    [InlineData(20, 15, 0)]
    public void TheMinimumIsOnlyForTheDaysThatCount(int from, int daysOff, decimal minimum)
    {
        DateOnly april = new(2027, 4, 1);
        Assert.Equal(minimum, FeeMath.MinimumDue(FeePrice.Usual, april, new(2027, 4, from), daysOff));
        Assert.Equal(minimum, FeeMath.Of(FeePrice.Usual, april, new(2027, 4, from), 0m, 0m, 0m, daysOff).Amount);
    }
}
