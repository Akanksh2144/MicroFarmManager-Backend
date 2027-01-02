using MicroFarmManager.Api.Orders;
using Xunit;

namespace MicroFarmManager.Api.Tests;

/// <summary>What a month comes to: our part of the sales, never under the minimum or over the maximum.</summary>
public sealed class FeeMathTests
{
    private static readonly DateOnly April = new(2027, 4, 1);

    private static FeeSum Full(decimal sold, decimal returned = 0m, decimal carriedIn = 0m) =>
        FeeMath.Of(FeePrice.Usual, April, April, sold, returned, carriedIn);

    [Theory]
    [InlineData(0, 0, 4_000)]
    [InlineData(50_000, 1_500, 4_000)]
    [InlineData(133_333.33, 4_000, 4_000)]
    [InlineData(133_334, 4_000.02, 4_000.02)]
    [InlineData(200_000, 6_000, 6_000)]
    [InlineData(833_333.33, 25_000, 25_000)]
    [InlineData(1_000_000, 30_000, 25_000)]
    public void AMonthIsItsPartOfTheSalesBetweenTheMinimumAndTheMaximum(decimal sales, decimal percent, decimal amount)
    {
        var sum = Full(sales);
        Assert.Equal((sales, percent, amount), (sum.Sales, sum.PercentAmount, sum.Amount));
    }

    [Theory]
    [InlineData(1, 4_000)]
    [InlineData(2, 3_866)]
    [InlineData(10, 2_800)]
    [InlineData(16, 2_000)]
    [InlineData(30, 133)]
    public void TheFirstMonthHasTheMinimumForItsDaysInWholeRupees(int day, decimal minimum)
    {
        var from = new DateOnly(2027, 4, day);
        Assert.Equal(minimum, FeeMath.MinimumDue(FeePrice.Usual, April, from));
        Assert.Equal(minimum, FeeMath.Of(FeePrice.Usual, April, from, 0m, 0m, 0m).Amount);
        // The maximum stays what it is.
        Assert.Equal(25_000m, FeeMath.Of(FeePrice.Usual, April, from, 5_000_000m, 0m, 0m).Amount);
    }

    [Fact]
    public void AShortMonthIsAFullOne()
    {
        var february = new DateOnly(2028, 2, 1);
        Assert.Equal(4_000m, FeeMath.MinimumDue(FeePrice.Usual, february, february));
        Assert.Equal(Math.Floor(4_000m * 15 / 29), FeeMath.MinimumDue(FeePrice.Usual, february, february.AddDays(14)));
    }

    [Fact]
    public void RefundsComeOffAndWhatTheyCantTakeOffGoesToTheNextMonth()
    {
        var some = Full(208_400m, 8_400m);
        Assert.Equal((200_000m, 6_000m, 6_000m, 0m), (some.Sales, some.PercentAmount, some.Amount, some.CarriedOut));

        var tooMany = Full(1_000m, 4_000m);
        Assert.Equal((0m, 0m, 4_000m, -3_000m), (tooMany.Sales, tooMany.PercentAmount, tooMany.Amount, tooMany.CarriedOut));
        var after = Full(200_000m, 0m, tooMany.CarriedOut);
        Assert.Equal((197_000m, 5_910m, 0m), (after.Sales, after.Amount, after.CarriedOut));

        // It goes on as long as there isn't enough to take it off.
        Assert.Equal(-2_500m, Full(500m, 0m, -3_000m).CarriedOut);
    }

    [Fact]
    public void TheNumbersAlwaysHoldWhateverTheMonthIs()
    {
        var random = new Random(20270102);
        for (var i = 0; i < 20_000; i++)
        {
            var month = new DateOnly(2027 + random.Next(3), 1 + random.Next(12), 1);
            var from = month.AddDays(random.Next(DateTime.DaysInMonth(month.Year, month.Month)));
            var minimum = random.Next(0, 1_000_000) / 100m;
            var price = new FeePrice(random.Next(0, 1_000) / 100m, minimum, minimum + (random.Next(0, 5_000_000) / 100m));
            var (sold, returned, carried) = (random.Next(-10_000, 90_000_000) / 100m, random.Next(-10_000, 9_000_000) / 100m, -random.Next(0, 5_000_000) / 100m);
            var sum = FeeMath.Of(price, month, from, sold, returned, carried);

            Assert.Equal(sold - returned + carried, sum.Sales + sum.CarriedOut);
            Assert.True(sum.Sales == 0m || sum.CarriedOut == 0m);
            Assert.InRange(sum.Amount, sum.MinimumDue, price.MaximumAmount);
            Assert.InRange(sum.MinimumDue, 0m, price.MinimumAmount);
            Assert.InRange(sum.PercentAmount - (sum.Sales * price.RatePercent / 100m), -0.005m, 0.005m);
        }
    }
}
