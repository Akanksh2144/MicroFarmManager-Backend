using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class FarmCountryTests
{
    [Fact]
    public void TakesTheFirstWellFormedCode()
    {
        Assert.Equal("IN", FarmCountry.Pick([" in ", "US"]));
        Assert.Equal("GB", FarmCountry.Pick(["", null, "India", "gb"]));
    }

    [Fact]
    public void FallsBackWhenNoFacilityHasACountry()
    {
        Assert.Equal(FarmCountry.Fallback, FarmCountry.Pick([]));
        Assert.Equal(FarmCountry.Fallback, FarmCountry.Pick(["", "1N"]));
    }
}
