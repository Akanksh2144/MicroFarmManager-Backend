namespace MicroFarmManager.Api.Orders;

/// <summary>What we charge a brand: a part of its online sales, with the least and the most a month comes to. Before GST.</summary>
public sealed record FeePrice(decimal RatePercent, decimal MinimumAmount, decimal MaximumAmount)
{
    /// <summary>What every brand is offered until our team sets another price for it.</summary>
    public static readonly FeePrice Usual = new(3m, 4_000m, 25_000m);
}

/// <param name="Sales">The online sales the month is worked out on: sold, less refunds and what the month before left over.</param>
/// <param name="CarriedIn">Refunds the month before couldn't take off, as zero or less.</param>
/// <param name="CarriedOut">Refunds this month couldn't take off, as zero or less.</param>
/// <param name="MinimumDue">The minimum for the days that count.</param>
/// <param name="PercentAmount">Our part of the sales, before the minimum and maximum.</param>
/// <param name="Amount">What the month comes to.</param>
internal sealed record FeeSum(
    decimal Sold, decimal Returned, decimal CarriedIn, decimal Sales, decimal CarriedOut, decimal MinimumDue, decimal PercentAmount, decimal Amount);

/// <summary>The sums behind what a brand pays us for a month.</summary>
internal static class FeeMath
{
    public static DateOnly FirstOf(DateOnly day) => new(day.Year, day.Month, 1);

    public static int DaysThatCount(DateOnly month, DateOnly from, int daysOff = 0) =>
        Math.Max(DateTime.DaysInMonth(month.Year, month.Month) - Math.Max(from.DayNumber - month.DayNumber, 0) - daysOff, 0);

    /// <summary>A month that started part way through has the minimum for its days, in whole rupees and never rounded up.</summary>
    /// <param name="month">The month's first day.</param>
    /// <param name="from">The first day that counts in it.</param>
    /// <param name="daysOff">How many days after that don't count, because the brand had left.</param>
    public static decimal MinimumDue(FeePrice price, DateOnly month, DateOnly from, int daysOff = 0)
    {
        var days = DateTime.DaysInMonth(month.Year, month.Month);
        var counted = DaysThatCount(month, from, daysOff);
        return counted >= days ? price.MinimumAmount : Math.Floor(price.MinimumAmount * counted / days);
    }

    public static FeeSum Of(FeePrice price, DateOnly month, DateOnly from, decimal sold, decimal returned, decimal carriedIn, int daysOff = 0)
    {
        var left = sold - returned + carriedIn;
        var sales = Math.Max(left, 0m);
        var percent = Math.Round(sales * price.RatePercent / 100m, 2, MidpointRounding.AwayFromZero);
        var minimum = MinimumDue(price, month, from, daysOff);
        return new(sold, returned, carriedIn, sales, Math.Min(left, 0m), minimum, percent, Math.Min(Math.Max(percent, minimum), price.MaximumAmount));
    }
}
