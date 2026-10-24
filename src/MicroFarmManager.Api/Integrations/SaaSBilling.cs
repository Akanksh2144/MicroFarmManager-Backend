using System.Linq;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Maps marketing tier ids onto the billing catalog and provider status
/// strings onto <c>subscriptions.status</c>.
/// </summary>
public static class SaaSBilling
{
    public const string Razorpay = "razorpay";
    public const string Dodo = "dodo";
    public const string System = "system";

    public static string CanonicalPlanCode(string? code)
    {
        var trimmed = (code ?? "").Trim().ToLowerInvariant();
        return trimmed == "grower" ? "starter" : trimmed;
    }

    public static bool IsPaidPlan(string code) => code is "starter" or "commercial" or "scale";

    public static bool IsPaidInterval(string interval) => interval is "monthly" or "annual";

    public static string ProviderForCurrency(string currency) =>
        string.Equals(currency.Trim(), "INR", StringComparison.OrdinalIgnoreCase) ? Razorpay : Dodo;

    public static string MapDodoStatus(string? status) => status switch
    {
        "active" => "active",
        "on_hold" or "past_due" or "failed" => "past_due",
        "cancelled" or "canceled" or "expired" => "canceled",
        "paused" => "paused",
        "pending" => "trialing",
        _ => "active",
    };

    public static string MapRazorpayStatus(string? status) => status switch
    {
        "created" or "authenticated" => "trialing",
        "active" => "active",
        "pending" or "halted" => "past_due",
        "cancelled" or "canceled" or "completed" or "expired" => "canceled",
        "paused" => "paused",
        _ => "active",
    };

    public const string CouponMissing = "Sorry, that coupon does not exist.";
    public const string CouponWrongPlan = "That code isn't valid for this plan.";
    public const string CouponCanceling = "This farm is set to cancel.";
    public const string CouponAnnual = "This code is for monthly billing.";
    public const string CouponPastDue = "Retry payment and enter the code on checkout.";
    public const string CouponFree = "Pick a paid plan, then apply this code at checkout.";
    public const string CouponShape = "Enter a coupon code.";
    public const string CouponNeedsCard = "Add a card to start the 12-month pilot.";
    public const string CouponApplied = "The next invoices use this discount. This period stays as billed.";

    /// <summary>Uppercase, trimmed. Null when empty or longer than 40 characters.</summary>
    public static string? NormalizeCouponCode(string? code)
    {
        var trimmed = (code ?? "").Trim().ToUpperInvariant();
        return trimmed.Length is >= 3 and <= 40 ? trimmed : null;
    }

    public static bool IsCouponCodeShape(string code) =>
        code.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static bool CouponAllowsProduct(IReadOnlyList<string> restrictedTo, string? providerPriceId)
    {
        if (restrictedTo.Count == 0)
        {
            return true;
        }

        return providerPriceId is { Length: > 0 }
            && restrictedTo.Any(id => string.Equals(id, providerPriceId, StringComparison.OrdinalIgnoreCase));
    }

    public static DateTimeOffset? CouponEndsAt(int? subscriptionCycles, DateTimeOffset? periodEnd)
    {
        if (subscriptionCycles is null or < 1)
        {
            return null;
        }

        var start = periodEnd ?? DateTimeOffset.UtcNow;
        return start.AddMonths(subscriptionCycles.Value);
    }
}
