namespace MicroFarmManager.Application.Abstractions;

/// <summary>Who may give delivery stops to drivers, and the realtime event a driver's hand-back raises.</summary>
public static class DeliveryDispatch
{
    public static readonly string[] PermissionCodes = ["orders:edit", "orders:fulfill", "staff:manage_roles", "deliveries:assign"];

    public const string HandbackEvent = "delivery.handback";
}
