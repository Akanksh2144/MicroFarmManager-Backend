using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class CustomerSubscriptionLeadTimeTests
{
    /// <summary>Monday-only farm (DayOfWeek.Monday = 1).</summary>
    private static readonly short[] MondayOnly = [1];

    [Theory]
    [InlineData(2025, 11, 21, 1, 2025, 11, 24)] // Fri + 1 → Mon 24
    [InlineData(2025, 11, 23, 1, 2025, 11, 24)] // Sun + 1 → Mon 24
    [InlineData(2025, 11, 24, 1, 2025, 12, 1)] // Mon + 1 → following Mon
    [InlineData(2025, 11, 24, 0, 2025, 11, 24)] // Mon + 0 → same Mon
    public void ResolveFirstDeliveryDate_MondayOnly_MatchesSurplusCases(
        int orderY,
        int orderM,
        int orderD,
        int leadDays,
        int firstY,
        int firstM,
        int firstD)
    {
        var orderDate = new DateOnly(orderY, orderM, orderD);
        var expected = new DateOnly(firstY, firstM, firstD);

        var actual = CustomerSubscriptionLeadTime.ResolveFirstDeliveryDate(orderDate, leadDays, MondayOnly);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ResolveFirstDeliveryDate_EmptyWeekdays_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            CustomerSubscriptionLeadTime.ResolveFirstDeliveryDate(new DateOnly(2025, 11, 21), 1, []));
    }

    [Fact]
    public void ResolveFirstDeliveryDate_NegativeLead_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CustomerSubscriptionLeadTime.ResolveFirstDeliveryDate(new DateOnly(2025, 11, 21), -1, MondayOnly));
    }
}
