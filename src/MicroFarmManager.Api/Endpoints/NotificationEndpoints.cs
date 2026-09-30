using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Operations;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

public static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/notifications").RequireAuthorization().RequireActiveMember();

        // 1. List active alerts for current organization
        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            bool? unreadOnly,
            string? severity,
            int? limit,
            CancellationToken cancellationToken) =>
        {
            var query = db.SystemAlerts.AsNoTracking().Where(a => !a.IsDismissed);

            if (unreadOnly == true)
            {
                query = query.Where(a => !a.IsRead);
            }

            if (!string.IsNullOrWhiteSpace(severity))
            {
                var sev = severity.Trim().ToLowerInvariant();
                query = query.Where(a => a.Severity == sev);
            }

            var take = limit.HasValue && limit.Value > 0 ? Math.Min(limit.Value, 100) : 50;

            var alerts = await query
                .OrderByDescending(a => a.CreatedAt)
                .Take(take)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var unreadCount = await db.SystemAlerts
                .AsNoTracking()
                .Where(a => !a.IsDismissed && !a.IsRead)
                .CountAsync(cancellationToken)
                .ConfigureAwait(false);

            var criticalCount = await db.SystemAlerts
                .AsNoTracking()
                .Where(a => !a.IsDismissed && !a.IsRead && a.Severity == "critical")
                .CountAsync(cancellationToken)
                .ConfigureAwait(false);

            var response = alerts.Select(a => new SystemAlertResponse(
                a.Id,
                a.FacilityId,
                a.AlertType,
                a.Severity,
                a.Title,
                a.Message,
                a.EntityType,
                a.EntityId,
                a.IsRead,
                a.CreatedAt));

            return Results.Ok(new
            {
                unreadCount,
                criticalCount,
                alerts = response,
            });
        })
        .WithName("ListNotifications");

        // 2. Mark single notification as read
        group.MapPatch("/{id:guid}/read", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var alert = await db.SystemAlerts
                .FirstOrDefaultAsync(a => a.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (alert is null)
            {
                return Results.NotFound(new { error = "Notification not found." });
            }

            alert.IsRead = true;
            alert.UpdatedAt = DateTimeOffset.UtcNow;

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(new { message = "Marked as read." }),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("MarkNotificationRead");

        // 3. Mark all notifications as read
        group.MapPost("/mark-all-read", async (
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var count = await db.SystemAlerts
                .Where(a => !a.IsRead)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(a => a.IsRead, true)
                        .SetProperty(a => a.UpdatedAt, DateTimeOffset.UtcNow),
                    cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(new { message = "All notifications marked as read.", updatedCount = count });
        })
        .WithName("MarkAllNotificationsRead");

        // 4. Dismiss notification
        group.MapDelete("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var alert = await db.SystemAlerts
                .FirstOrDefaultAsync(a => a.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (alert is null)
            {
                return Results.NotFound(new { error = "Notification not found." });
            }

            alert.IsDismissed = true;
            alert.UpdatedAt = DateTimeOffset.UtcNow;

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.NoContent(),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("DismissNotification");

        // 5. Trigger on-demand operational audit scan
        group.MapPost("/scan", async (
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await OperationalAlertScanner.LockAsync(db, cancellationToken).ConfigureAwait(false);

            var newAlerts = await OperationalAlertScanner.ScanAsync(db, tenant.FarmId.Value, DateTimeOffset.UtcNow, cancellationToken)
                .ConfigureAwait(false);

            if (newAlerts.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            foreach (var a in newAlerts)
            {
                realtime.Publish(tenant.FarmId.Value, "alert.created", new
                {
                    alertId = a.Id,
                    alertType = a.AlertType,
                    severity = a.Severity,
                    title = a.Title,
                    message = a.Message,
                });
            }

            return Results.Ok(new
            {
                scannedAt = DateTimeOffset.UtcNow,
                newAlertsGenerated = newAlerts.Count,
                alerts = newAlerts.Select(a => new SystemAlertResponse(
                    a.Id,
                    a.FacilityId,
                    a.AlertType,
                    a.Severity,
                    a.Title,
                    a.Message,
                    a.EntityType,
                    a.EntityId,
                    a.IsRead,
                    a.CreatedAt)),
            });
        })
        .WithName("TriggerOperationalAuditScan")
        .RequirePermission("production:batch_view", "orders:view", "inventory:view");

        return app;
    }
}

public sealed record SystemAlertResponse(
    Guid Id,
    Guid? FacilityId,
    string AlertType,
    string Severity,
    string Title,
    string Message,
    string? EntityType,
    Guid? EntityId,
    bool IsRead,
    DateTimeOffset CreatedAt);
