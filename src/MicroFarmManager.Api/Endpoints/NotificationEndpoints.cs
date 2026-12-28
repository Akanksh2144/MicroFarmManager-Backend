using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Operations;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

public static class NotificationEndpoints
{
    private const int ScanLimit = 200;

    // An overdue harvest is about a batch, which nobody can open while farming is switched off.
    private const string ScopedAlerts = """
        a.organization_id = @org_id
        and (@all_facilities or a.facility_id is null or a.facility_id = any(@facility_ids))
        and (a.alert_type <> 'harvest_overdue' or 'farm' in (select private.organization_module_codes(@org_id)))
        """;

    private const string RecentAlerts = "a.created_at >= now() - interval '30 days'";

    private const string PerUserRead =
        "exists (select 1 from public.system_alert_reads r where r.alert_id = a.id and r.user_id = @user_id)";

    private const string SharedRead = "a.is_read";

    private static volatile bool readReceiptsAvailable;

    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/notifications").RequireAuthorization().RequireActiveMember();

        // 1. List active alerts for current organization
        group.MapGet("/", async (
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            bool? unreadOnly,
            string? severity,
            int? limit,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            var take = limit.HasValue && limit.Value > 0 ? Math.Min(limit.Value, 100) : 50;
            var sev = string.IsNullOrWhiteSpace(severity) ? null : severity.Trim().ToLowerInvariant();

            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                var perUser = await UsePerUserReadsAsync(connection, caller, cancellationToken).ConfigureAwait(false);
                var isRead = perUser ? PerUserRead : SharedRead;

                var alerts = new List<SystemAlertResponse>();
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"""
                        select a.id, a.facility_id, a.alert_type, a.severity, a.title, a.message,
                               a.entity_type, a.entity_id, {isRead} as is_read, a.created_at
                        from public.system_alerts a
                        where {ScopedAlerts}
                          and not a.is_dismissed
                          and {RecentAlerts}
                          and (not @unread_only or not {isRead})
                          and (@severity is null or a.severity = @severity)
                        order by a.created_at desc
                        limit @take
                        """;
                    AddScope(command, tenant.FarmId.Value, scope, perUser ? caller.UserId : null);
                    command.Parameters.AddWithValue("unread_only", unreadOnly == true);
                    command.Parameters.Add(new NpgsqlParameter("severity", NpgsqlDbType.Text) { Value = (object?)sev ?? DBNull.Value });
                    command.Parameters.AddWithValue("take", take);

                    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        alerts.Add(new SystemAlertResponse(
                            reader.GetGuid(0),
                            reader.IsDBNull(1) ? null : reader.GetGuid(1),
                            reader.GetString(2),
                            reader.GetString(3),
                            reader.GetString(4),
                            reader.GetString(5),
                            reader.IsDBNull(6) ? null : reader.GetString(6),
                            reader.IsDBNull(7) ? null : reader.GetGuid(7),
                            reader.GetBoolean(8),
                            reader.GetFieldValue<DateTimeOffset>(9)));
                    }
                }

                long unreadCount;
                long criticalCount;
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"""
                        select count(*) filter (where not {isRead}),
                               count(*) filter (where not {isRead} and a.severity = 'critical')
                        from public.system_alerts a
                        where {ScopedAlerts}
                          and not a.is_dismissed
                          and {RecentAlerts}
                        """;
                    AddScope(command, tenant.FarmId.Value, scope, perUser ? caller.UserId : null);

                    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    unreadCount = reader.GetInt64(0);
                    criticalCount = reader.GetInt64(1);
                }

                return Results.Ok(new
                {
                    unreadCount,
                    criticalCount,
                    alerts,
                });
            }
            catch (PostgresException exception)
            {
                return EndpointHelpers.DatabaseProblem(exception);
            }
        })
        .WithName("ListNotifications");

        // 2. Mark single notification as read
        group.MapPatch("/{id:guid}/read", async (
            Guid id,
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);

            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                var perUser = await UsePerUserReadsAsync(connection, caller, cancellationToken).ConfigureAwait(false);

                await using var command = connection.CreateCommand();
                command.CommandText = perUser
                    ? $"""
                        with target as (
                            select a.id, a.organization_id
                            from public.system_alerts a
                            where a.id = @id and {ScopedAlerts}
                        ),
                        receipt as (
                            insert into public.system_alert_reads (alert_id, organization_id, user_id)
                            select id, organization_id, @user_id from target
                            on conflict (alert_id, user_id) do nothing
                        )
                        select count(*)::int from target
                        """
                    : $"""
                        with target as (
                            update public.system_alerts a
                            set is_read = true, updated_at = now()
                            where a.id = @id and {ScopedAlerts}
                            returning a.id
                        )
                        select count(*)::int from target
                        """;
                AddScope(command, tenant.FarmId.Value, scope, perUser ? caller.UserId : null);
                command.Parameters.AddWithValue("id", id);

                var found = (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0);
                return found == 0
                    ? Results.NotFound(new { error = "Notification not found." })
                    : Results.Ok(new { message = "Marked as read." });
            }
            catch (PostgresException exception)
            {
                return EndpointHelpers.DatabaseProblem(exception);
            }
        })
        .WithName("MarkNotificationRead");

        // 3. Mark all notifications as read
        group.MapPost("/mark-all-read", async (
            HttpContext http,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);

            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                var perUser = await UsePerUserReadsAsync(connection, caller, cancellationToken).ConfigureAwait(false);

                await using var command = connection.CreateCommand();
                command.CommandText = perUser
                    ? $"""
                        insert into public.system_alert_reads (alert_id, organization_id, user_id)
                        select a.id, a.organization_id, @user_id
                        from public.system_alerts a
                        where {ScopedAlerts}
                          and not a.is_dismissed
                        on conflict (alert_id, user_id) do nothing
                        """
                    : $"""
                        update public.system_alerts a
                        set is_read = true, updated_at = now()
                        where {ScopedAlerts}
                          and not a.is_dismissed
                          and not a.is_read
                        """;
                AddScope(command, tenant.FarmId.Value, scope, perUser ? caller.UserId : null);

                var count = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return Results.Ok(new { message = "All notifications marked as read.", updatedCount = count });
            }
            catch (PostgresException exception)
            {
                return EndpointHelpers.DatabaseProblem(exception);
            }
        })
        .WithName("MarkAllNotificationsRead");

        // 4. Dismiss notification
        group.MapDelete("/{id:guid}", async (
            Guid id,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var alert = await db.SystemAlerts
                .FirstOrDefaultAsync(a => a.Id == id, cancellationToken)
                .ConfigureAwait(false);

            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            if (alert is null || !scope.AllowsOptional(alert.FacilityId))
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
        .WithName("DismissNotification")
        .RequirePermission("tasks:edit", "tasks:create", "production:batch_edit");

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
                realtime.Publish(tenant.FarmId.Value, AlertCreatedEvent.EventType, AlertCreatedEvent.Create(
                    a.Id, a.FacilityId, a.AlertType, a.Severity, a.Title, a.Message, a.EntityType, a.EntityId, a.CreatedAt));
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
        .RequirePermission("tasks:create", "production:batch_edit");

        return app;
    }

    private static void AddScope(NpgsqlCommand command, Guid organizationId, FacilityAccessScope scope, Guid? userId)
    {
        command.Parameters.AddWithValue("org_id", organizationId);
        command.Parameters.AddWithValue("all_facilities", scope.AllFacilities);
        command.Parameters.Add(new NpgsqlParameter("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = scope.FacilityIds });
        if (userId is { } user)
        {
            command.Parameters.AddWithValue("user_id", user);
        }
    }

    // Read state stays on the shared system_alerts.is_read flag until pending_alert_read_receipts.sql is applied.
    private static async Task<bool> UsePerUserReadsAsync(NpgsqlConnection connection, ICallerContext caller, CancellationToken cancellationToken)
    {
        if (caller.UserId is null)
        {
            return false;
        }

        if (readReceiptsAvailable)
        {
            return true;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "select to_regclass('public.system_alert_reads') is not null";
        readReceiptsAvailable = (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false);
        return readReceiptsAvailable;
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
