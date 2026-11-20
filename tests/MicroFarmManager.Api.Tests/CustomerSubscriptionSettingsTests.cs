using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class CustomerSubscriptionSettingsTests
{
    private static CustomerSubscriptionSettingsEndpoints.SettingsRequest Valid() => new(
        ApprovalRequired: true,
        DeliveryDaysMode: "farm_assigns",
        DeliveryWeekdays: [1, 2, 3, 4, 5],
        ChangeCutoffValue: 1,
        ChangeCutoffUnit: "days",
        LeadTimeMode: "grow_plus_buffer",
        LeadTimeBufferPercent: 20,
        LeadTimeFixedDays: null,
        FailedDeliveryMode: "staff_decide",
        DeliveryFeeMode: "included",
        DeliveryFeeCustomAmount: null,
        BlackoutMode: "move_to_end",
        CapacityMaxPerDay: null,
        CapacityScope: "farm",
        CancelRefundMode: "decide_each_time",
        PolicyText: "Skip before the cutoff.",
        WhatsappNumber: "+91 98765 43210");

    [Fact]
    public void ValidRequestPasses() =>
        Assert.Empty(CustomerSubscriptionSettingsEndpoints.Validate(Valid()));

    [Fact]
    public void RejectsDuplicateWeekdays()
    {
        var errors = CustomerSubscriptionSettingsEndpoints.Validate(Valid() with
        {
            DeliveryWeekdays = [1, 1, 2],
        });
        Assert.True(errors.ContainsKey("deliveryWeekdays"));
    }

    [Fact]
    public void CustomFeeRequiresAmount()
    {
        var errors = CustomerSubscriptionSettingsEndpoints.Validate(Valid() with
        {
            DeliveryFeeMode = "custom",
            DeliveryFeeCustomAmount = null,
        });
        Assert.True(errors.ContainsKey("deliveryFeeCustomAmount"));
    }

    [Fact]
    public void LegacyZoneFeeModeIsAcceptedAsPerDelivery()
    {
        var errors = CustomerSubscriptionSettingsEndpoints.Validate(Valid() with
        {
            DeliveryFeeMode = "zone_times_deliveries",
        });
        Assert.Empty(errors);
    }

    [Fact]
    public void PerDeliveryFeeModeIsValid()
    {
        var errors = CustomerSubscriptionSettingsEndpoints.Validate(Valid() with
        {
            DeliveryFeeMode = "per_delivery",
        });
        Assert.Empty(errors);
    }

    [Fact]
    public void FixedLeadTimeRequiresDays()
    {
        var errors = CustomerSubscriptionSettingsEndpoints.Validate(Valid() with
        {
            LeadTimeMode = "fixed_days",
            LeadTimeFixedDays = null,
        });
        Assert.True(errors.ContainsKey("leadTimeFixedDays"));
    }

    [Fact]
    public void RejectsBadWhatsapp()
    {
        var errors = CustomerSubscriptionSettingsEndpoints.Validate(Valid() with
        {
            WhatsappNumber = "not-a-phone",
        });
        Assert.True(errors.ContainsKey("whatsappNumber"));
    }
}
