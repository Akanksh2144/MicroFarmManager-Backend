using System.Globalization;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>The sums and the words on a counter bill, and the secrets behind a device and a PIN.</summary>
public sealed class PosTests
{
    private const string Registered = "registered";

    private static PosLine Item(decimal price, int quantity = 1, decimal rate = 0m, PosDiscount? off = null) =>
        new(null, "Honey", "", null, quantity, price, rate, off);

    /// <summary>Something weighed, in grams, at its price for a kg.</summary>
    private static PosLine Weighed(decimal perKg, int grams, decimal rate = 0m, PosDiscount? off = null) =>
        new(null, "Toor dal, loose", "", null, grams, OrderAmounts.PerUnit(perKg, "g"), rate, off, "g");

    private static PosDiscount Rupees(decimal amount) => new(amount, null);

    private static PosDiscount Percent(decimal percent) => new(null, percent);

    [Fact]
    public void ADeviceTokenIsWellFormedAndKeptOnlyAsAHash()
    {
        var (first, second) = (PosDevices.Generate(), PosDevices.Generate());
        Assert.True(PosDevices.IsWellFormed(first));
        Assert.NotEqual(first, second);
        Assert.Matches("^[0-9a-f]{64}$", PosDevices.Hash(first));
        Assert.False(PosDevices.IsWellFormed(first[..^1]));
        Assert.False(PosDevices.IsWellFormed(first[..^1] + "-"));
        Assert.False(PosDevices.IsWellFormed(McpTokens.Generate()));

        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {first}";
        Assert.Equal(first, PosDevices.FromHeader(context.Request));
        Assert.Null(McpTokens.FromHeader(context.Request));
        context.Request.Headers.Authorization = "Bearer eyJhbGciOi.payload.sig";
        Assert.Null(PosDevices.FromHeader(context.Request));
    }

    [Fact]
    public void ACodeHasNothingInItThatIsReadWrong() =>
        Assert.All(Enumerable.Range(0, 200), _ => Assert.Matches("^[2-9A-HJKMNP-TV-Z]{6}$", PosPairing.NewCode()));

    [Fact]
    public void APinIsHashedWithTheServersKeyAndItsOwnSalt()
    {
        static SecretBox Box(byte first) => new(Convert.ToBase64String(Enumerable.Range(first, 32).Select(i => (byte)i).ToArray()));
        var pins = new PosPins(Box(1));
        var stored = pins.Hash("4826");
        Assert.True(pins.Matches("4826", stored));
        Assert.False(pins.Matches("4827", stored));
        Assert.NotEqual(stored, pins.Hash("4826"));
        Assert.DoesNotContain("4826", stored, StringComparison.Ordinal);
        Assert.False(new PosPins(Box(2)).Matches("4826", stored));
        Assert.False(pins.Matches("4826", "v0.a.b"));
        Assert.False(new PosPins(new SecretBox((string?)null)).IsConfigured);
    }

    [Theory]
    [InlineData("1111", true)]
    [InlineData("1234", true)]
    [InlineData("9876", true)]
    [InlineData("1357", false)]
    [InlineData("4826", false)]
    [InlineData("1212", false)]
    public void PinsSomeoneWouldTryFirstAreKnown(string pin, bool easy) => Assert.Equal(easy, PosPins.IsEasyToGuess(pin));

    [Theory]
    [InlineData("4826", true)]
    [InlineData("482", false)]
    [InlineData("48261", false)]
    [InlineData("48a6", false)]
    [InlineData("४८२६", false)]
    [InlineData(null, false)]
    public void APinIsFourDigits(string? pin, bool good) => Assert.Equal(good, PosPins.IsPin(pin));

    [Theory]
    [InlineData("2026-04-01", "2627")]
    [InlineData("2027-03-31", "2627")]
    [InlineData("2027-04-01", "2728")]
    [InlineData("2099-12-31", "9900")]
    public void ATaxYearStartsInApril(string day, string year) =>
        Assert.Equal(year, PosBillNumber.YearOf(DateOnly.Parse(day, CultureInfo.InvariantCulture)));

    [Fact]
    public void ABillNumberFitsWhatGstAllowsAndReadsTheSameBothWays()
    {
        var number = new PosBillNumber("vfara", "2627", 12);
        Assert.Equal(("VFARA-2627-00012", 16), (number.Shown, number.Shown.Length));
        Assert.Equal(number, PosBillNumber.Parse(" VFARA-2627-00012 "));
        Assert.Equal(number, PosBillNumber.Parse(number.ToString()));
        Assert.All(new[] { null, "", "VFARA-2627-12", "VFARAA-2627-00012", "VFARA/2627/00012", "1FARA-2627-00012" }, bad => Assert.Null(PosBillNumber.Parse(bad)));
    }

    [Theory]
    [InlineData("36ABCDE1234F1Z5", true, "36", false)]
    [InlineData(" 04ABCDE1234F1Z5 ", true, "04", true)]
    [InlineData("36abcde1234f1z5", false, null, false)]
    [InlineData("AAAPL1234C", false, null, false)]
    [InlineData(null, false, null, false)]
    public void AGstNumberSaysWhichStateItIsFrom(string? value, bool valid, string? state, bool unionTerritory)
    {
        Assert.Equal(valid, Gstin.IsValid(value));
        Assert.Equal(state, Gstin.StateCode(value));
        Assert.Equal(unionTerritory, Gstin.IsUnionTerritory(Gstin.StateCode(value)));
    }

    [Fact]
    public void WhatABillIsCalledFollowsTheBrandAndWhatIsOnIt()
    {
        Assert.Equal("tax_invoice", BillTypes.For(Registered, [5m, 12m]));
        Assert.Equal("bill_of_supply", BillTypes.For(Registered, [0m]));
        Assert.Equal("invoice_cum_bill_of_supply", BillTypes.For(Registered, [0m, 5m]));
        Assert.Equal("bill_of_supply", BillTypes.For("composition", [0m]));
        Assert.Equal("receipt", BillTypes.For("unregistered", [0m]));
    }

    [Fact]
    public void ThePriceAtTheCounterHasItsGstInItOnlyWhenTheBrandChargesIt()
    {
        Assert.Equal(105m, PosBill.CounterPrice(100m, 5m, false, Registered));
        Assert.Equal(100m, PosBill.CounterPrice(100m, 5m, true, Registered));
        Assert.Equal(100m, PosBill.CounterPrice(100m, 5m, false, "composition"));
        Assert.Equal(100m, PosBill.CounterPrice(100m, 5m, false, "unregistered"));
        Assert.Equal((5m, 0m, 0m), (PosBill.RateFor(Registered, 5m), PosBill.RateFor("composition", 5m), PosBill.RateFor("unregistered", 5m)));
    }

    [Fact]
    public void FiftyRupeesOffIsFiftyRupeesOffWhatTheyPay()
    {
        var totals = PosBill.Total([Item(450m, rate: 5m), Item(699m, 2, 12m)], Rupees(50m));
        Assert.Equal((1848m, 50m, 1798m, 0m), (totals.Gross, totals.Discount, totals.Total, totals.RoundedOff));

        // Each item has its share of it, and together they are the total.
        Assert.Equal(1798m, totals.Lines.Sum(l => l.Amounts.Total));
        Assert.Equal(1798m, totals.Gst.Sum(g => g.Taxable + g.Tax));
        Assert.All(totals.Gst, g => Assert.Equal(g.Cgst, g.Sgst));
    }

    [Fact]
    public void PaiseAreLeftOffAndNeverAddedOn()
    {
        var totals = PosBill.Total([Item(99.50m), Item(33.49m)], null);
        Assert.Equal((132.99m, 0.99m, 132m), (totals.Gross, totals.RoundedOff, totals.Total));
        Assert.Equal((0m, 100m), (PosBill.Total([Item(100m)], null).RoundedOff, PosBill.Total([Item(100m)], null).Total));
    }

    [Fact]
    public void ADiscountIsNeverMoreThanWhatItComesOff()
    {
        var totals = PosBill.Total([Item(100m, off: Rupees(500m)), Item(80m)], Rupees(1000m));
        Assert.Equal((180m, 180m, 0m), (totals.Gross, totals.Discount, totals.Total));
        Assert.Equal(0m, PosBill.Total([Item(80m)], Percent(100m)).Total);
    }

    [Fact]
    public void ASellersLimitCountsEverythingThatCameOff()
    {
        Assert.True(PosBill.Total([Item(1000m, off: Percent(10m))], null).IsWithin(10m));
        Assert.False(PosBill.Total([Item(1000m, off: Percent(10m))], Percent(1m)).IsWithin(10m));
        Assert.False(PosBill.Total([Item(1000m)], Rupees(101m)).IsWithin(10m));
        Assert.True(PosBill.Total([Item(1000m)], null).IsWithin(0m));

        // Ten percent off each of many odd prices is still ten percent.
        Assert.True(PosBill.Total(Enumerable.Range(1, 50).Select(i => Item(10.05m + i, off: Percent(10m))).ToList(), null).IsWithin(10m));
    }

    [Fact]
    public void WhatIsWeighedCostsItsShareOfAKg()
    {
        // 49.28, 160 and a jar at 450.
        var totals = PosBill.Total([Weighed(128m, 385), Weighed(128m, 1_250), Item(450m)], null);
        Assert.Equal((659.28m, 0.28m, 659m), (totals.Gross, totals.RoundedOff, totals.Total));
        var first = totals.Lines[0].Amounts;
        Assert.Equal((0.128m, "g", 49.28m), (first.UnitPrice, first.Unit, first.Total));
        Assert.Null(totals.Lines[2].Amounts.Unit);

        // Parts of a paisa are rounded once, for the whole weight: 391 g at 127.85 is 49.98935.
        Assert.Equal(49.99m, PosBill.Total([Weighed(127.85m, 391)], null).Gross);
        // Two grams of something at ₹2 a kg cost nothing, and that's still a bill.
        Assert.Equal((0m, 0m), (PosBill.Total([Weighed(2m, 2)], null).Gross, PosBill.Total([Weighed(2m, 2)], Percent(10m)).Total));
        // ₹10 off a bag is ₹10 off, and 10% off 999.999 kg is right to the paisa.
        Assert.Equal(39.28m, PosBill.Total([Weighed(128m, 385, off: Rupees(10m))], null).Lines[0].Amounts.Total);
        Assert.Equal(115_199.88m, PosBill.Total([Weighed(128m, 999_999, off: Percent(10m))], null).Lines[0].Amounts.Total);
    }

    /// <summary>Whatever is sold and however much comes off, a bill adds up to the paisa.</summary>
    [Fact]
    public void EveryBillAddsUp()
    {
        var random = new Random(20270407);
        decimal[] rates = [0m, 0.25m, 3m, 5m, 12m, 18m, 40m];
        for (var i = 0; i < 5000; i++)
        {
            PosDiscount? Off(decimal most) => random.Next(4) switch
            {
                0 => Rupees(OrderAmounts.Money((decimal)random.NextDouble() * most)),
                1 => Percent(OrderAmounts.Money((decimal)random.NextDouble() * 60m)),
                _ => null,
            };
            var lines = Enumerable.Range(0, random.Next(1, 25)).Select(_ =>
            {
                var price = random.Next(100, 500_000) / 100m;
                var rate = rates[random.Next(rates.Length)];
                return random.Next(3) == 0 ? Weighed(price, random.Next(1, 20_000), rate, Off(price)) : Item(price, random.Next(1, 20), rate, Off(price));
            }).ToList();
            var billOff = Off(200m);

            var totals = PosBill.Total(lines, billOff);
            var charged = totals.Lines.Sum(l => l.Amounts.Total);
            var left = lines.Sum(l => OrderAmounts.Money(l.Quantity * l.Price) - Math.Min(l.Discount?.Off(OrderAmounts.Money(l.Quantity * l.Price)) ?? 0m, OrderAmounts.Money(l.Quantity * l.Price)));
            Assert.Equal(left - Math.Min(billOff?.Off(left) ?? 0m, left), charged);
            Assert.Equal(charged, totals.Gross - totals.Discount);
            Assert.Equal(charged, totals.Total + totals.RoundedOff);
            Assert.InRange(totals.RoundedOff, 0m, 0.99m);
            Assert.Equal(charged, totals.Gst.Sum(g => g.Taxable + g.Cgst + g.Sgst));
            Assert.All(totals.Lines, l => Assert.True(l.Amounts.Total >= 0m));
            Assert.All(totals.Gst, g => Assert.True(g.Cgst >= 0m && g.Cgst == g.Sgst && (g.TaxRatePercent > 0m || g.Tax == 0m)));
        }
    }
}
