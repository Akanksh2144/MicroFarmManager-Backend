using System.Text.Json;
using System.Threading.Channels;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Operations;
using MicroFarmManager.Infrastructure.Realtime;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MicroFarmManager.Infrastructure.Push;

/// <summary>
/// Turns realtime events into phone notifications: new alerts go to every
/// active member who can access the alert's facility, task assignments to the
/// assignee's devices, and a driver handing a stop back to the dispatchers.
/// Each API replica sends its own copy, so the API runs as a single replica.
/// </summary>
public sealed class PushDispatcher : BackgroundService, IRealtimeEventObserver
{
    private const string TaskUpdated = "task.updated";

    private const string DeliveryAssigned = "delivery.assigned";

    private const long DropWarningIntervalMs = 60_000;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static readonly HashSet<string> QuietSeverities = new(StringComparer.OrdinalIgnoreCase) { "info", "low" };

    private readonly NpgsqlDataSource _dataSource;

    private readonly FcmSender _sender;

    private readonly ILogger<PushDispatcher> _logger;

    private readonly Channel<RealtimeEvent> _queue;

    private long _dropped;

    private long _lastDropWarningAt = long.MinValue;

    private readonly WorkerHeartbeats _heartbeats;

    public PushDispatcher(NpgsqlDataSource dataSource, FcmSender sender, ILogger<PushDispatcher> logger, WorkerHeartbeats? heartbeats = null)
    {
        _dataSource = dataSource;
        _sender = sender;
        _logger = logger;
        _heartbeats = heartbeats ?? new WorkerHeartbeats(TimeProvider.System);
        _queue = Channel.CreateBounded<RealtimeEvent>(
            new BoundedChannelOptions(1024)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            OnDropped);
    }

    internal long DroppedEvents => Interlocked.Read(ref _dropped);

    private void OnDropped(RealtimeEvent dropped)
    {
        var count = Interlocked.Increment(ref _dropped);
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastDropWarningAt);
        if ((last == long.MinValue || now - last >= DropWarningIntervalMs)
            && Interlocked.CompareExchange(ref _lastDropWarningAt, now, last) == last)
        {
            _logger.LogWarning("Staff push queue is full; dropped {Count} events so far (latest {EventType}).", count, dropped.EventType);
        }
    }

    public void OnEvent(RealtimeEvent @event)
    {
        if (@event.EventType is AlertCreatedEvent.EventType or TaskUpdated or DeliveryAssigned or DeliveryDispatch.HandbackEvent)
        {
            _queue.Writer.TryWrite(@event);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var @event in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await HandleAsync(@event, stoppingToken).ConfigureAwait(false);
                _heartbeats.Succeeded("StaffPush");
            }
            // HttpClient timeouts also surface as OperationCanceledException; only
            // shutdown may end this loop.
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWorkerFailure(_heartbeats, "StaffPush", ex, $"Push for {@event.EventType} failed.");
            }
        }
    }

    private async Task HandleAsync(RealtimeEvent @event, CancellationToken cancellationToken)
    {
        var data = @event.Data is JsonElement element ? element : JsonSerializer.SerializeToElement(@event.Data, WebJson);
        string? Text(string name) => data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        var facilityId = RealtimeEventFacility.Of(@event);
        Dictionary<string, string> DeliveryPayload(Guid orderId)
        {
            var payload = new Dictionary<string, string> { ["type"] = "delivery", ["orderId"] = orderId.ToString() };
            if (Text("deliveryDate") is { } date)
            {
                payload["date"] = date;
            }

            return payload;
        }

        if (@event.EventType == AlertCreatedEvent.EventType)
        {
            if (QuietSeverities.Contains(Text("severity") ?? string.Empty))
            {
                return;
            }

            var payload = new Dictionary<string, string>
            {
                ["type"] = "alert",
                ["alertId"] = Text("id") ?? Text("alertId") ?? string.Empty,
                ["entityType"] = Text("entityType") ?? string.Empty,
                ["entityId"] = Text("entityId") ?? string.Empty,
            };
            await SendAsync(@event.OrganizationId, userId: null, facilityId, Text("title") ?? "New alert", Text("message") ?? string.Empty, payload, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (@event.EventType == DeliveryAssigned)
        {
            if (!Guid.TryParse(Text("assignedDriverUserId"), out var driver)
                || Text("assignedByUserId") == driver.ToString()
                || !Guid.TryParse(Text("orderId"), out var orderId))
            {
                return;
            }

            await SendAsync(
                @event.OrganizationId,
                driver,
                facilityId,
                "New delivery stop",
                $"Order {Text("orderNumber")} was added to your route.",
                DeliveryPayload(orderId),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (@event.EventType == DeliveryDispatch.HandbackEvent)
        {
            if (!Guid.TryParse(Text("orderId"), out var orderId) || !Guid.TryParse(Text("driverUserId"), out var driver))
            {
                return;
            }

            await SendAsync(
                @event.OrganizationId,
                userId: null,
                facilityId,
                $"Driver can't do {Text("orderNumber")}",
                Text("reason") ?? "Reassign this stop.",
                DeliveryPayload(orderId),
                cancellationToken,
                anyPermission: DeliveryDispatch.PermissionCodes,
                exceptUserId: driver).ConfigureAwait(false);
            return;
        }

        // Only the assign endpoint includes assignedToUserId, so reopen and completion updates are ignored.
        if (Text("status") != "assigned" || !Guid.TryParse(Text("assignedToUserId"), out var assignee) || !Guid.TryParse(Text("taskId"), out var taskId))
        {
            return;
        }

        var title = await TaskTitleAsync(@event.OrganizationId, taskId, cancellationToken).ConfigureAwait(false);
        await SendAsync(
            @event.OrganizationId,
            assignee,
            facilityId,
            "New task for you",
            title ?? "Open MFM Ops to see it.",
            new Dictionary<string, string> { ["type"] = "task", ["taskId"] = taskId.ToString() },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> TaskTitleAsync(Guid organizationId, Guid taskId, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(
            "select title from public.tasks where id = @id and organization_id = @org");
        command.Parameters.AddWithValue("id", taskId);
        command.Parameters.AddWithValue("org", organizationId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    private async Task SendAsync(
        Guid organizationId,
        Guid? userId,
        Guid? facilityId,
        string title,
        string body,
        IReadOnlyDictionary<string, string> payload,
        CancellationToken cancellationToken,
        string[]? anyPermission = null,
        Guid? exceptUserId = null)
    {
        var tokens = new List<string>();
        await using (var command = _dataSource.CreateCommand("""
            select d.token
            from public.device_push_tokens d
            join public.organization_memberships m
              on m.organization_id = d.organization_id and m.user_id = d.user_id and m.status = 'active'
            where d.organization_id = @org and (@user::uuid is null or d.user_id = @user::uuid)
              and (@except::uuid is null or d.user_id <> @except::uuid)
              and (@facility::uuid is null or m.all_facilities_access or exists (
                  select 1 from public.facility_access fa
                  where fa.membership_id = m.id and fa.organization_id = m.organization_id and fa.facility_id = @facility::uuid))
              and (@codes::text[] is null or exists (
                  select 1 from private.membership_permission_codes(m.id) c(code) where c.code = any(@codes::text[])))
            """))
        {
            command.Parameters.AddWithValue("org", organizationId);
            command.Parameters.Add(new NpgsqlParameter("user", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)userId ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("except", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)exceptUserId ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("facility", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)facilityId ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("codes", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)anyPermission ?? DBNull.Value });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                tokens.Add(reader.GetString(0));
            }
        }

        foreach (var token in tokens)
        {
            if (await _sender.SendAsync(token, title, body, payload, cancellationToken).ConfigureAwait(false) == PushResult.InvalidToken)
            {
                await using var delete = _dataSource.CreateCommand("delete from public.device_push_tokens where token = @token");
                delete.Parameters.AddWithValue("token", token);
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
