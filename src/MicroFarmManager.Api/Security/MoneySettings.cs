namespace MicroFarmManager.Api.Security;

/// <summary>
/// The settings that decide where a brand's money goes and who else can reach its data.
/// In a brand only owners start with them, and an owner can give them to someone else.
/// private.guard_money_settings checks the UPI ID and GST details again in the database.
/// </summary>
public static class MoneySettings
{
    /// <summary>Payment accounts and the UPI ID.</summary>
    public const string Payments = "payments:manage";

    /// <summary>Connected apps, AI assistants and the brand's own app.</summary>
    public const string Apps = "apps:manage";

    /// <summary>The GST number, the kind of GST and how bills are made.</summary>
    public const string Gst = "gst:manage";

    public const string Denied = "Only an owner, or someone an owner allows, can change this.";

    public static readonly string[] Permissions = [Payments, Apps, Gst];
}
