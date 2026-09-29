using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

public static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/notifications").RequireAuthorization();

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
            var now = DateTimeOffset.UtcNow;
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var newAlerts = new List<SystemAlertRecord>();

            // 1. Check for batches overdue for harvest
            var overdueBatches = await db.Batches
                .Where(b => (b.Status == BatchStatus.Growing || b.Status == BatchStatus.Harvesting)
                         && b.PlannedHarvestAt < now.AddHours(-4))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var b in overdueBatches)
            {
                var existing = await db.SystemAlerts
                    .AnyAsync(a => a.EntityId == b.Id && a.AlertType == "harvest_overdue" && !a.IsDismissed, cancellationToken)
                    .ConfigureAwait(false);

                if (!existing)
                {
                    var alert = new SystemAlertRecord
                    {
                        Id = Guid.NewGuid(),
                        OrganizationId = tenant.FarmId.Value,
                        FacilityId = b.FacilityId,
                        AlertType = "harvest_overdue",
                        Severity = "critical",
                        Title = $"Harvest Overdue: {b.BatchNumber}",
                        Message = $"Batch {b.BatchNumber} ({b.RecipeName}) was scheduled for harvest at {b.PlannedHarvestAt:g} and requires immediate cutting.",
                        EntityType = "batch",
                        EntityId = b.Id,
                        IsRead = false,
                        IsDismissed = false,
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    };
                    db.SystemAlerts.Add(alert);
                    newAlerts.Add(alert);
                }
            }

            // 2. Check for upcoming sales orders nearing delivery cutoff
            var imminentOrders = await db.SalesOrders
                .Where(o => o.TargetDeliveryDate <= today.AddDays(1)
                         && o.Status != SalesOrderStatus.Delivered
                         && o.Status != SalesOrderStatus.Cancelled
                         && o.FulfillmentStatus != OrderFulfillmentStatus.Fulfilled)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var o in imminentOrders)
            {
                var existing = await db.SystemAlerts
                    .AnyAsync(a => a.EntityId == o.Id && a.AlertType == "order_cutoff" && !a.IsDismissed, cancellationToken)
                    .ConfigureAwait(false);

                if (!existing)
                {
                    var alert = new SystemAlertRecord
                    {
                        Id = Guid.NewGuid(),
                        OrganizationId = tenant.FarmId.Value,
                        AlertType = "order_cutoff",
                        Severity = "warning",
                        Title = $"Delivery Pending: {o.OrderNumber}",
                        Message = $"Order {o.OrderNumber} delivery cutoff is on {o.TargetDeliveryDate:yyyy-MM-dd}. Complete packing and allocation.",
                        EntityType = "order",
                        EntityId = o.Id,
                        IsRead = false,
                        IsDismissed = false,
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    };
                    db.SystemAlerts.Add(alert);
                    newAlerts.Add(alert);
                }
            }

            // 3. Check for expiring packaged stock
            var expiringStock = await db.PackagedStock
                .Where(s => s.BestByDate <= today.AddDays(2) && s.UnitsOnHand > 0 && s.Status == PackagedStockStatus.Available)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var s in expiringStock)
            {
                var existing = await db.SystemAlerts
                    .AnyAsync(a => a.EntityId == s.Id && a.AlertType == "stock_expiry" && !a.IsDismissed, cancellationToken)
                    .ConfigureAwait(false);

                if (!existing)
                {
                    var alert = new SystemAlertRecord
                    {
                        Id = Guid.NewGuid(),
                        OrganizationId = tenant.FarmId.Value,
                        FacilityId = s.FacilityId,
                        AlertType = "stock_expiry",
                        Severity = s.BestByDate < today ? "critical" : "warning",
                        Title = $"Stock {(s.BestByDate < today ? "Expired" : "Expiring Soon")}: Lot {s.PackageLotNumber}",
                        Message = $"Packaged stock lot {s.PackageLotNumber} has {s.UnitsOnHand} packs expiring on {s.BestByDate:yyyy-MM-dd}.",
                        EntityType = "packaged_stock",
                        EntityId = s.Id,
                        IsRead = false,
                        IsDismissed = false,
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    };
                    db.SystemAlerts.Add(alert);
                    newAlerts.Add(alert);
                }
            }

            if (newAlerts.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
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
        .RequirePermission("production:batch_view");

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
