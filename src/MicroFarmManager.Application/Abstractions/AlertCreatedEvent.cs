namespace MicroFarmManager.Application.Abstractions;

/// <summary>
/// Payload of the <c>alert.created</c> realtime event: the notification list item shape plus <c>alertId</c>.
/// </summary>
public sealed record AlertCreatedEvent(
    Guid AlertId,
    Guid Id,
    Guid? FacilityId,
    string AlertType,
    string Severity,
    string Title,
    string Message,
    string? EntityType,
    Guid? EntityId,
    bool IsRead,
    DateTimeOffset CreatedAt)
{
    public const string EventType = "alert.created";

    public static AlertCreatedEvent Create(
        Guid id,
        Guid? facilityId,
        string alertType,
        string severity,
        string title,
        string message,
        string? entityType,
        Guid? entityId,
        DateTimeOffset createdAt) =>
        new(id, id, facilityId, alertType, severity, title, message, entityType, entityId, false, createdAt);
}
