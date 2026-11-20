using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class HouseholdDeliveryTests
{
    [Fact]
    public void BlankSettingsAreValid()
    {
        var errors = HouseholdDeliveryEndpoints.Validate(new HouseholdDeliveryEndpoints.HouseholdDeliveryRequest(
            null, null, null));

        Assert.Empty(errors);
    }

    [Fact]
    public void ACompleteRateFormIsValid()
    {
        var errors = HouseholdDeliveryEndpoints.Validate(new HouseholdDeliveryEndpoints.HouseholdDeliveryRequest(
            40, 500, 200));

        Assert.Empty(errors);
    }

    [Fact]
    public void InvalidAmountsAreReportedTogether()
    {
        var errors = HouseholdDeliveryEndpoints.Validate(new HouseholdDeliveryEndpoints.HouseholdDeliveryRequest(
            -1, 1.234m, -10));

        Assert.Contains("deliveryCharge", errors.Keys);
        Assert.Contains("freeDeliveryLimit", errors.Keys);
        Assert.Contains("minimumOrderAmount", errors.Keys);
    }

    [Fact]
    public void ZeroChargeIsAllowed()
    {
        var errors = HouseholdDeliveryEndpoints.Validate(new HouseholdDeliveryEndpoints.HouseholdDeliveryRequest(
            0, null, 0));

        Assert.Empty(errors);
    }
}
