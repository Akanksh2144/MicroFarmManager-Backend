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
}
