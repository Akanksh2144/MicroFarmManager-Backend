using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class DeliveryAreaTests
{
    [Theory]
    [InlineData(" 500 034 ", "500034")]
    [InlineData("sw1a 1aa", "SW1A1AA")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void PincodesAreComparedWithoutSpaces(string? raw, string? expected) =>
        Assert.Equal(expected, DeliveryAreas.NormalizePostalCode(raw));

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
