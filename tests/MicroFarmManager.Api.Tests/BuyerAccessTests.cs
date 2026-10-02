using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class BuyerAccessTests
{
    private static readonly Guid Koramangala = Guid.NewGuid();
    private static readonly Guid Hsr = Guid.NewGuid();

    [Theory]
    [InlineData("admin", "hq", true)]
    [InlineData("admin", "outlets", true)]
    [InlineData("outlet_manager", "hq", false)]
    [InlineData("outlet_manager", "outlets", true)]
    [InlineData("staff", "outlets", false)]
    [InlineData("accounts", "outlets", false)]
    public void OnlyAdminsChooseFarmsUnlessOutletsRunThemselves(string role, string choice, bool expected) =>
        Assert.Equal(expected, BuyerAccess.CanChooseFarms(role, choice));

    [Fact]
    public void OutletManagersRequestOnlyForTheirOwnOutlets()
    {
        Guid[] mine = [Koramangala];
        Assert.True(BuyerAccess.CanRequestFor("outlet_manager", "outlets", mine, [Koramangala]));
        Assert.False(BuyerAccess.CanRequestFor("outlet_manager", "outlets", mine, [Koramangala, Hsr]));
        Assert.True(BuyerAccess.CanRequestFor("admin", "hq", [], [Koramangala, Hsr]));
    }

    [Fact]
    public void AnEmptyOutletListCoversEveryOutlet()
    {
        Assert.True(BuyerAccess.Covers([], Hsr));
        Assert.False(BuyerAccess.Covers([Koramangala], Hsr));
    }

    [Theory]
    [InlineData(" 500 034 ", "500034")]
    [InlineData("sw1a 1aa", "SW1A1AA")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void PincodesAreComparedWithoutSpaces(string? raw, string? expected) =>
        Assert.Equal(expected, BuyerAccess.NormalizePostalCode(raw));

    [Fact]
    public void NamesListUpToThreeThenCounts()
    {
        Assert.Equal("A and B", BuyerRequestEndpoints.Names(["A", "B"]));
        Assert.Equal("A, B and 3 more", BuyerRequestEndpoints.Names(["A", "B", "C", "D", "E"]));
    }

    [Fact]
    public void OrderWarningsCoverDayMinimumAndCredit()
    {
        var outlet = new OrderOutlet(
            Guid.NewGuid(), "Jubilee Hills", "active", false, "Road 36", null, "Hyderabad", null, "500033", "IN",
            null, null, null, null, "Central", [1, 4], 500m, 0m, "per_location", 1000m);
        var tuesday = new DateOnly(2026, 10, 6);

        var warnings = OrderOutlets.Warnings(outlet, tuesday, 300m, 800m, "INR");

        Assert.Equal(3, warnings.Count);
        Assert.Contains("Mon, Thu", warnings[0]);
        Assert.Contains("minimum", warnings[1]);
        Assert.Contains("Jubilee Hills would owe INR 1,100.00", warnings[2]);
        Assert.Empty(OrderOutlets.Warnings(outlet, tuesday.AddDays(2), 600m, 0m, "INR"));
    }
}
