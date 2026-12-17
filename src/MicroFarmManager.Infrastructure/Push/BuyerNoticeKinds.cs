namespace MicroFarmManager.Infrastructure.Push;

/// <summary>The kinds of notice a buyer-app user can turn off, as the buyer app names them.</summary>
public static class BuyerNoticeKinds
{
    public static readonly string[] All = ["order", "money", "approval", "surplus", "price", "farm"];

    /// <summary>The buyer roles each outbox audience reaches.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> AudienceRoles = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["orders"] = ["admin", "outlet_manager", "staff"],
        ["owners"] = ["admin", "outlet_manager"],
        ["money"] = ["admin", "accounts", "outlet_manager"],
    };

    /// <summary>
    /// The notice kind a push outbox kind belongs to. Back-in-stock alerts are asked for one
    /// product at a time, so no setting turns them off.
    /// </summary>
    public static string? For(string outboxKind) => outboxKind switch
    {
        "order" => "order",
        "approval" => "approval",
        "credit" or "invoice" => "money",
        "outlet" or "referral" => "farm",
        "surplus" => "surplus",
        _ => null,
    };
}
