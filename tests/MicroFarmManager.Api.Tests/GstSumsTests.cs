using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Infrastructure.Persistence;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>GST inside a price and a delivery charge, and which state it's for. Wrong here is wrong on every bill.</summary>
public sealed class GstSumsTests
{
    private static OrderItem Item(decimal price, decimal rate, int quantity = 1, bool inside = true, decimal off = 0m) => new(
        null, SalesOrderLineKinds.Product, "Honey", "", quantity, OrderAmounts.Line(quantity, price, rate, off, inside), null);

    [Fact]
    public void GstIsHalvedInTheSameStateAndWholeInAnother()
    {
        var items = new[] { Item(450m, 5m), Item(100m, 12m, inside: false), Item(80m, 0m) };
        Assert.Equal(
            [new GstPart(0m, 80m, 0m, 0m), new GstPart(5m, 428.58m, 10.71m, 10.71m), new GstPart(12m, 100m, 6m, 6m)], GstSums.Of(items));
        Assert.Equal(
            [new GstPart(0m, 80m, 0m, 0m), new GstPart(5m, 428.57m, 0m, 0m, 21.43m), new GstPart(12m, 100m, 0m, 0m, 12m)],
            GstSums.Of(items, toOtherState: true));
    }

    [Fact]
    public void DeliveryIsSharedBetweenTheRatesByWhatTheGoodsCost()
    {
        Assert.Equal([(40m, 5m, 1.90m)], Charges([Item(450m, 5m), Item(120m, 5m)], 40m));
        // 300 of the 400 is at 5%, so 30 of the 40 is too.
        Assert.Equal([(30m, 5m, 1.43m), (10m, 18m, 1.53m)], Charges([Item(300m, 5m), Item(100m, 18m)], 40m));
        Assert.Equal([(20m, 0m, 0m), (20m, 12m, 2.14m)], Charges([Item(50m, 0m), Item(50m, 12m)], 40m));
        // Samples cost nothing, so it's by what they would have cost.
        Assert.Equal([(10m, 0m, 0m), (30m, 5m, 1.43m)], Charges([Item(100m, 0m, off: 100m), Item(300m, 5m, off: 100m)], 40m));
        Assert.Equal([(10m, 0m, 0m), (30m, 5m, 1.43m)], Charges([Item(0m, 0m), Item(0m, 5m, 3)], 40m));
        // A paisa can't be shared.
        Assert.Equal([(0.01m, 18m, 0m)], Charges([Item(1m, 5m), Item(100m, 18m)], 0.01m));

        static List<(decimal, decimal, decimal)> Charges(OrderItem[] items, decimal fee) =>
            [.. GstSums.Delivery(items, fee).Select(c => (c.Total, c.TaxRatePercent, c.Tax))];
    }

    /// <summary>Made-up baskets, always the same ones: nobody ever pays more, and every part adds up to the paisa.</summary>
    [Fact]
    public void EveryBasketAddsUpWhateverIsInIt()
    {
        var dice = new Random(20270101);
        decimal[] rates = [0m, 0.25m, 3m, 5m, 12m, 18m, 28m, 40m];
        for (var i = 0; i < 20_000; i++)
        {
            var items = Enumerable.Range(0, dice.Next(1, 7)).Select(_ => Item(
                dice.Next(0, 200_000) / 100m, rates[dice.Next(rates.Length)], dice.Next(1, 9), dice.Next(2) == 0,
                dice.Next(4) == 0 ? dice.Next(0, 10_001) / 100m : 0m)).ToList();
            var fee = dice.Next(5) == 0 ? 0m : dice.Next(1, 30_000) / 100m;

            var before = OrderPlacement.Total(items, fee);
            foreach (var type in new[] { null, GstTypes.Composition, GstTypes.Unregistered })
            {
                Assert.Equal((before.Total, before.Tax), (OrderPlacement.Total(items, fee, gstType: type).Total, OrderPlacement.Total(items, fee, gstType: type).Tax));
            }

            var order = OrderPlacement.Total(items, fee, gstType: GstTypes.Registered);
            Assert.Equal((before.Total, fee), (order.Total, order.DeliveryFee));
            Assert.Equal(order.Total, order.Lines.Sum(l => l.Amounts.Total));
            Assert.Equal((order.Header.Tax, before.Tax), (order.Lines.Sum(l => l.Amounts.Tax), order.Tax));
            var charges = order.Lines.Skip(items.Count).ToList();
            Assert.All(charges, c => Assert.True(c.Amounts.Total > 0m && items.Any(item => item.Amounts.TaxRatePercent == c.Amounts.TaxRatePercent)));
            Assert.Equal(charges.Count, charges.Select(c => c.Amounts.TaxRatePercent).Distinct().Count());

            foreach (var other in new[] { false, true })
            {
                var parts = GstSums.Of(order.Lines, other);
                Assert.Equal(order.Total, parts.Sum(p => p.Taxable + p.Tax));
                Assert.All(parts, p => Assert.True(p.Cgst == p.Sgst && (other ? p.Cgst == 0m : p.Igst == 0m) && (p.TaxRatePercent > 0m || p.Tax == 0m)));
                // Rounding each line, or each rate, never puts them more than a paisa a line apart.
                Assert.True(Math.Abs(order.Header.Tax - parts.Sum(p => p.Tax)) <= 0.01m * order.Lines.Count);
            }
        }
    }

    [Theory]
    [InlineData("27AAPFU0939F1ZV", true)]
    [InlineData("06AACCG0527D1Z8", true)]
    [InlineData("29AAGCB7383J1Z4", true)]
    [InlineData("33AAACH7409R1Z8", true)]
    [InlineData("27AAPFU0939F1ZW", false)]
    [InlineData("27AAPFU0993F1ZV", false)]
    [InlineData("72AAPFU0939F1ZV", false)]
    public void ASlipInAGstNumberShowsInItsLastLetter(string number, bool right)
    {
        Assert.True(Gstin.IsValid(number));
        Assert.Equal(right, Gstin.HasRightLastLetter(number));
    }

    [Theory]
    [InlineData("500089", "Telangana")]
    [InlineData("560001", "Karnataka")]
    [InlineData(" 400001 ", "Maharashtra")]
    [InlineData("403001", "Goa")]
    [InlineData("673310", "Puducherry")]
    [InlineData("682555", "Lakshadweep")]
    [InlineData("682001", "Kerala")]
    [InlineData("737101", "Sikkim")]
    [InlineData("605001", null)]
    [InlineData("160017", null)]
    [InlineData("050001", null)]
    [InlineData("12345", null)]
    [InlineData("SW1A 1AA", null)]
    [InlineData("٥٠٠٠٨٩", null)]
    [InlineData(null, null)]
    public void APinCodeSaysTheStateOnlyWhenItsSure(string? pin, string? state) => Assert.Equal(state, IndianStates.ForPin(pin));

    [Theory]
    [InlineData("TS", null, "Telangana")]
    [InlineData("  tamil   nadu ", null, "Tamil Nadu")]
    [InlineData("Jammu & Kashmir", null, "Jammu and Kashmir")]
    [InlineData("Orissa", null, "Odisha")]
    [InlineData("Karnataka", "500089", "Karnataka")]
    [InlineData("Somewhere", "500089", "Telangana")]
    [InlineData("Somewhere", "12", null)]
    public void AStateIsReadHoweverItsWritten(string state, string? pin, string? expected) => Assert.Equal(expected, IndianStates.Of(state, pin));

    [Fact]
    public void ABrandsStateIsItsGstNumbersOrWhereItSendsFrom()
    {
        Assert.Equal("Maharashtra", Gstin.HomeState("registered", "27AAPFU0939F1ZV", "Telangana", "500089"));
        Assert.Equal("Telangana", Gstin.HomeState("unregistered", "27AAPFU0939F1ZV", "Telangana", "500089"));
        Assert.Equal("Telangana", Gstin.HomeState("composition", "AAPFU0939F", null, "500089"));
        Assert.Null(Gstin.HomeState(null, null, null, null));

        Assert.Null(OrderOtherState.For("registered", "Telangana", "Karnataka"));
        Assert.Null(OrderOtherState.For(null, "Telangana", "Karnataka"));
        Assert.Null(OrderOtherState.For("composition", "Telangana", "Telangana"));
        Assert.Null(OrderOtherState.For("composition", "Telangana", null));
        Assert.Equal(new OrderOtherState("composition", "Telangana", "Karnataka"), OrderOtherState.For("composition", "Telangana", "Karnataka"));
    }

    [Fact]
    public void TheSampleBillShowsWhatEachKindOfBrandWouldGive()
    {
        GstSampleProduct[] goods = [new("Forest honey", "0409", 450m, true, 5m), new("Ghee", "0405", 100m, false, 12m)];

        var registered = GstSettingsEndpoints.Sample("registered", goods);
        Assert.Equal(("tax_invoice", 602m, 40m), (registered.BillType, registered.Total, registered.Delivery));
        Assert.Equal([450m, 112m], registered.Lines.Select(l => l.Amount));
        Assert.Equal(602m, registered.Taxes.Sum(t => t.Taxable + t.Cgst + t.Sgst));

        // Nobody without GST adds it on top, and none of it is on their bill.
        foreach (var (type, bill) in new[] { ("composition", "bill_of_supply"), ("unregistered", "receipt") })
        {
            var sample = GstSettingsEndpoints.Sample(type, goods);
            Assert.Equal((bill, 590m, 40m), (sample.BillType, sample.Total, sample.Delivery));
            Assert.Equal([450m, 100m], sample.Lines.Select(l => l.Amount));
            Assert.Empty(sample.Taxes);
        }
    }
}
