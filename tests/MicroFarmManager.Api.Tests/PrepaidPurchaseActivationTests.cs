using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class PrepaidPurchaseActivationTests
{
    private static PrepaidPurchaseActivation.Settings Settings(
        bool approvalRequired,
        string daysMode = "farm_assigns",
        short[]? weekdays = null,
        string leadMode = "grow_plus_buffer",
        int? fixedDays = null) =>
        new(approvalRequired, daysMode, weekdays ?? [1], leadMode, fixedDays);

    [Fact]
    public void ApprovalRequired_ReturnsNull()
    {
        var result = PrepaidPurchaseActivation.TryResolveAutoFirstDelivery(
            Settings(approvalRequired: true),
            purchaseWeekday: null,
            new DateOnly(2026, 11, 21));

        Assert.Null(result);
    }

    [Fact]
    public void ApprovalOff_NoWeekdays_ReturnsNull()
    {
        var result = PrepaidPurchaseActivation.TryResolveAutoFirstDelivery(
            Settings(approvalRequired: false, weekdays: []),
            purchaseWeekday: null,
            new DateOnly(2026, 11, 21));

        Assert.Null(result);
    }

    [Fact]
    public void ApprovalOff_MondayFarm_ActivatesNextMonday()
    {
        // Saturday 21 Nov 2026, grow+buffer lead 0 → Monday 23 Nov
        var result = PrepaidPurchaseActivation.TryResolveAutoFirstDelivery(
            Settings(approvalRequired: false, weekdays: [1]),
            purchaseWeekday: null,
            new DateOnly(2026, 11, 21));

        Assert.Equal(new DateOnly(2026, 11, 23), result);
    }

    [Fact]
    public void ApprovalOff_FixedLead_UsesLeadDays()
    {
        // Monday 23 Nov 2026 + 1 fixed → following Monday 30 Nov
        var result = PrepaidPurchaseActivation.TryResolveAutoFirstDelivery(
            Settings(
                approvalRequired: false,
                weekdays: [1],
                leadMode: "fixed_days",
                fixedDays: 1),
            purchaseWeekday: null,
            new DateOnly(2026, 11, 23));

        Assert.Equal(new DateOnly(2026, 11, 30), result);
    }

    [Fact]
    public void ApprovalOff_CustomerPicks_UsesPurchaseWeekday()
    {
        // Farm allows Mon/Wed/Fri; customer picked Wednesday (3)
        var result = PrepaidPurchaseActivation.TryResolveAutoFirstDelivery(
            Settings(
                approvalRequired: false,
                daysMode: "customer_picks",
                weekdays: [1, 3, 5]),
            purchaseWeekday: 3,
            new DateOnly(2026, 11, 21));

        Assert.Equal(new DateOnly(2026, 11, 25), result);
    }
}
