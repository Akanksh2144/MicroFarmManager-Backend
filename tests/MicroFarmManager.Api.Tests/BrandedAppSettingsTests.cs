using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class BrandedAppSettingsTests
{
    [Fact]
    public void BlankSettingsAreValid()
    {
        var errors = BrandedAppSettingsEndpoints.Validate(new BrandedAppSettingsEndpoints.BrandedAppSettingsRequest(
            null, null, null,
            null, null,
            null, null,
            "  ", null, null, "  ",
            null, null));

        Assert.Empty(errors);
    }

    [Fact]
    public void ACompleteSettingsRecordIsValid()
    {
        var errors = BrandedAppSettingsEndpoints.Validate(Sample());

        Assert.Empty(errors);
    }

    [Fact]
    public void InvalidFieldsAreReportedTogether()
    {
        var request = Sample() with
        {
            DeliveryCharge = -1,
            FreeDeliveryLimit = 1.234m,
            MinimumOrderAmount = -5,
            ReferrerRewardKind = "points",
            RefereeRewardKind = "percent",
            RefereeRewardValue = 150,
            SupportPhone = "call me",
            SupportEmail = "not-an-email",
            SupportWhatsapp = "12",
            SupportHours = new string('a', 81),
        };

        var errors = BrandedAppSettingsEndpoints.Validate(request);

        Assert.Contains("deliveryCharge", errors.Keys);
        Assert.Contains("freeDeliveryLimit", errors.Keys);
        Assert.Contains("minimumOrderAmount", errors.Keys);
        Assert.Contains("referrerRewardKind", errors.Keys);
        Assert.Contains("refereeRewardValue", errors.Keys);
        Assert.Contains("supportPhone", errors.Keys);
        Assert.Contains("supportEmail", errors.Keys);
        Assert.Contains("supportWhatsapp", errors.Keys);
        Assert.Contains("supportHours", errors.Keys);
    }

    [Fact]
    public void PercentRewardsStayWithinOneHundred()
    {
        var errors = BrandedAppSettingsEndpoints.Validate(Sample() with
        {
            ReferrerRewardKind = "percent",
            ReferrerRewardValue = 100,
            RefereeRewardKind = "PERCENT",
            RefereeRewardValue = 0,
        });

        Assert.Empty(errors);
    }

    private static BrandedAppSettingsEndpoints.BrandedAppSettingsRequest Sample() => new(
        40,
        499,
        200,
        "fixed",
        50,
        "percent",
        10,
        "+91 98765 43210",
        "hello@farm.example",
        "+91 98765 43210",
        "9am to 6pm",
        true,
        false);
}
