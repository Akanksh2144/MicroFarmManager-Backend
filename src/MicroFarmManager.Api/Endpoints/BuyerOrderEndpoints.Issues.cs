using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Change requests and problem reports. Once the farm has the order the buyer can ask for a
/// change until it leaves for delivery, one open request at a time; within a day of delivery
/// they can report a problem with a delivered product. The farm answers both in the console
/// or MFM Ops (see BuyerIssueEndpoints).
/// </summary>
public static partial class BuyerOrderEndpoints
{
    public const string ChangeAlertType = "buyer_change_request";
    public const string ChangeEvent = "buyer.change_request";
    public const string ProblemAlertType = "buyer_problem_report";
    public const string ProblemEvent = "buyer.problem_report";

    /// <summary>How long after delivery a buyer can report a problem.</summary>
    public static readonly TimeSpan ProblemWindow = TimeSpan.FromHours(24);

    public static readonly string[] ProblemKinds = ["quality", "short", "wrong_item", "damaged"];

    public sealed record ChangeRequestRequest(string? Message);

    /// <param name="Kind">quality, short, wrong_item or damaged.</param>
    /// <param name="Quantity">How many of the delivered units it affects.</param>
    public sealed record ProblemRequest(Guid ProductId, string? Kind, decimal Quantity, string? Note);

    private static readonly string[] ChangeableStatuses = ["draft", "confirmed", "in_preparation", "packed"];

    private static void MapIssueRoutes(RouteGroupBuilder group)
    {
        group.MapPost("/{id:guid}/change-request", RequestChangeAsync).WithName("RequestBuyerOrderChange");
        group.MapPost("/{id:guid}/problems", ReportProblemAsync).WithName("ReportBuyerOrderProblem");
    }

    private sealed record IssueOrder(Guid OrgId, Guid LocationId, string Number, string Status, string OutletName, DateTimeOffset? DeliveredAt);

    private static async Task<IResult> RequestChangeAsync(
        Guid id,
        [FromBody] ChangeRequestRequest? request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var message = EndpointHelpers.TrimOrNull(request?.Message);
        if (message is null)
        {
            return EndpointHelpers.Invalid("message", "Say what should change.");
        }

        if (message.Length > 500)
        {
            return EndpointHelpers.Invalid("message", "Keep the request under 500 characters.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : NotFound();
        }

        if (await LoadIssueOrderAsync(conn, tx, member, id, cancellationToken) is not { } order)
        {
            return NotFound();
        }

        if (!BuyerAccess.Covers(member.LocationIds, order.LocationId) || member.Role == BuyerAccess.Roles.Accounts)
        {
            return BuyerAccess.NotAllowed("You can only ask for changes to orders for your own outlets.");
        }

        if (!ChangeableStatuses.Contains(order.Status))
        {
            return Results.Problem(
                order.Status == "cancelled" ? "This order is cancelled." : "This order has left the farm. Message them, or report a problem once it arrives.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Too late to change");
        }

        var name = await MemberNameAsync(conn, tx, member.MemberId, cancellationToken);
        Guid requestId;
        try
        {
            await using var insert = EndpointHelpers.Sql(conn, tx, """
                insert into public.buyer_change_requests
                    (organization_id, sales_order_id, buyer_business_id, buyer_location_id, message, requested_by, requested_by_name)
                values (@org_id, @order_id, @business_id, @location_id, @message, @by, @name)
                returning id
                """);
            insert.Parameters.AddWithValue("org_id", order.OrgId);
            insert.Parameters.AddWithValue("order_id", id);
            insert.Parameters.AddWithValue("business_id", member.BusinessId);
            insert.Parameters.AddWithValue("location_id", order.LocationId);
            insert.Parameters.AddWithValue("message", message);
            insert.Parameters.AddTyped("by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
            insert.Parameters.AddText("name", name);
            requestId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Problem(
                "You already asked for a change to this order. The farm answers that one first.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Already asked");
        }

        var title = BuyerOutlets.Clip($"{member.BusinessName} asks to change {order.Number.ToUpperInvariant()}", 255);
        var body = BuyerOutlets.Clip($"{order.OutletName}: \u201c{message}\u201d Accept or decline it in Orders.", 1000);
        var (alertId, at) = await RaiseIssueAlertAsync(conn, tx, order.OrgId, ChangeAlertType, requestId, title, body, cancellationToken);
        var answer = await LoadOneAsync(conn, tx, member, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        realtime.Publish(order.OrgId, AlertCreatedEvent.EventType, AlertCreatedEvent.Create(alertId, null, ChangeAlertType, "info", title, body, ChangeAlertType, requestId, at));
        realtime.Publish(order.OrgId, ChangeEvent, new { requestId, orderId = id, status = "pending" });
        return Results.Ok(answer);
    }

    private static async Task<IResult> ReportProblemAsync(
        Guid id,
        [FromBody] ProblemRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var kind = EndpointHelpers.TrimOrNull(request.Kind);
        if (kind is null || !ProblemKinds.Contains(kind))
        {
            return EndpointHelpers.Invalid("kind", "Kind must be quality, short, wrong_item or damaged.");
        }

        if (request.Quantity <= 0 || request.Quantity != decimal.Round(request.Quantity, 2))
        {
            return EndpointHelpers.Invalid("quantity", "Say how many units it affects.");
        }

        var note = EndpointHelpers.TrimOrNull(request.Note);
        if (note is { Length: > 500 })
        {
            return EndpointHelpers.Invalid("note", "Keep the note under 500 characters.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : NotFound();
        }

        if (await LoadIssueOrderAsync(conn, tx, member, id, cancellationToken) is not { } order)
        {
            return NotFound();
        }

        if (!BuyerAccess.Covers(member.LocationIds, order.LocationId))
        {
            return BuyerAccess.NotAllowed("You can only report problems with orders for your own outlets.");
        }

        if (order.Status != "delivered")
        {
            return Results.Problem("Report a problem once the order is delivered.", statusCode: StatusCodes.Status409Conflict, title: "Not delivered yet");
        }

        if (order.DeliveredAt is { } deliveredAt && deliveredAt + ProblemWindow < DateTimeOffset.UtcNow)
        {
            return Results.Problem(
                $"Problems can be reported for {ProblemWindow.TotalHours:0} hours after delivery. Message the farm instead.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Too late to report");
        }

        Guid lineId;
        string productName;
        int delivered;
        int ordered;
        bool open;
        await using (var line = EndpointHelpers.Sql(conn, tx, """
            select l.id, l.product_name, l.quantity_fulfilled, l.quantity_ordered,
                   exists (select 1 from public.buyer_problem_reports r where r.sales_order_line_id = l.id and r.status = 'open')
            from public.sales_order_lines l
            where l.sales_order_id = @order_id and l.organization_id = @org_id and l.line_kind = 'product' and l.product_id = @product_id
            order by l.line_number
            limit 1
            """))
        {
            line.Parameters.AddWithValue("order_id", id);
            line.Parameters.AddWithValue("org_id", order.OrgId);
            line.Parameters.AddWithValue("product_id", request.ProductId);
            await using var reader = await line.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return EndpointHelpers.Invalid("productId", "That product is not on this order.");
            }

            (lineId, productName, delivered, ordered, open) =
                (reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetBoolean(4));
        }

        var most = delivered > 0 ? delivered : ordered;
        if (request.Quantity > most)
        {
            return EndpointHelpers.Invalid("quantity", $"{most} of {productName} came on this order.");
        }

        if (open)
        {
            return Results.Problem(
                $"You already reported {productName}. The farm answers that report first.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Already reported");
        }

        var name = await MemberNameAsync(conn, tx, member.MemberId, cancellationToken);
        Guid reportId;
        await using (var insert = EndpointHelpers.Sql(conn, tx, """
            insert into public.buyer_problem_reports
                (organization_id, sales_order_id, sales_order_line_id, buyer_business_id, buyer_location_id, product_name,
                 kind, quantity, note, reported_by, reported_by_name)
            values (@org_id, @order_id, @line_id, @business_id, @location_id, @product, @kind, @quantity, @note, @by, @name)
            returning id
            """))
        {
            insert.Parameters.AddWithValue("org_id", order.OrgId);
            insert.Parameters.AddWithValue("order_id", id);
            insert.Parameters.AddWithValue("line_id", lineId);
            insert.Parameters.AddWithValue("business_id", member.BusinessId);
            insert.Parameters.AddWithValue("location_id", order.LocationId);
            insert.Parameters.AddWithValue("product", productName);
            insert.Parameters.AddWithValue("kind", kind);
            insert.Parameters.AddWithValue("quantity", request.Quantity);
            insert.Parameters.AddText("note", note);
            insert.Parameters.AddTyped("by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
            insert.Parameters.AddText("name", name);
            reportId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }

        var title = BuyerOutlets.Clip($"{member.BusinessName} reported a problem with {productName}", 255);
        var body = BuyerOutlets.Clip(
            $"{order.OutletName}, {order.Number.ToUpperInvariant()}: {request.Quantity:0.##} {KindLabel(kind)}" + (note is null ? "." : $". \u201c{note}\u201d"),
            1000);
        var (alertId, at) = await RaiseIssueAlertAsync(conn, tx, order.OrgId, ProblemAlertType, reportId, title, body, cancellationToken);
        var answer = await LoadOneAsync(conn, tx, member, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        realtime.Publish(order.OrgId, AlertCreatedEvent.EventType, AlertCreatedEvent.Create(alertId, null, ProblemAlertType, "warning", title, body, ProblemAlertType, reportId, at));
        realtime.Publish(order.OrgId, ProblemEvent, new { reportId, orderId = id, status = "open" });
        return Results.Ok(answer);
    }

    public static string KindLabel(string kind) => kind switch
    {
        "quality" => "wilted or poor quality",
        "short" => "short or missing",
        "wrong_item" => "wrong item",
        _ => "damaged",
    };

    private static async Task<IssueOrder?> LoadIssueOrderAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, BuyerMembership member, Guid id, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select so.organization_id, bo.buyer_location_id, so.order_number, so.status::text,
                   coalesce(bl.name, cl.name, ''), case when so.status = 'delivered' then coalesce(so.delivered_at, so.updated_at) end
            from public.buyer_orders bo
            join public.sales_orders so on so.id = bo.sales_order_id and so.organization_id = bo.organization_id
            left join public.buyer_locations bl on bl.id = bo.buyer_location_id
            left join public.customer_locations cl on cl.id = so.customer_location_id
            where bo.sales_order_id = @id and bo.buyer_business_id = @business_id
            for update of so
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("business_id", member.BusinessId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new IssueOrder(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5));
    }

    public static async Task<(Guid Id, DateTimeOffset At)> RaiseIssueAlertAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, string type, Guid entityId, string title, string message, CancellationToken cancellationToken)
    {
        await using var alert = EndpointHelpers.Sql(conn, tx, """
            insert into public.system_alerts (organization_id, alert_type, severity, title, message, entity_type, entity_id)
            values (@org_id, @type, @severity, @title, @message, @type, @id)
            on conflict (organization_id, entity_id, alert_type) do update
            set title = excluded.title, message = excluded.message, is_dismissed = false, is_read = false, created_at = now()
            returning id, created_at
            """);
        alert.Parameters.AddWithValue("org_id", orgId);
        alert.Parameters.AddWithValue("type", type);
        alert.Parameters.AddWithValue("severity", type == ProblemAlertType ? "warning" : "info");
        alert.Parameters.AddWithValue("title", title);
        alert.Parameters.AddWithValue("message", message);
        alert.Parameters.AddWithValue("id", entityId);
        await using var reader = await alert.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1));
    }

    public static async Task DismissIssueAlertAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, string type, Guid entityId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            update public.system_alerts set is_dismissed = true, updated_at = now()
            where organization_id = @org_id and entity_type = @type and entity_id = @id and not is_dismissed
            """);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("type", type);
        cmd.Parameters.AddWithValue("id", entityId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Each order's latest change request and its problem reports, oldest first.</summary>
    private static async Task<(Dictionary<Guid, BuyerChangeRequestResponse> Changes, Dictionary<Guid, List<BuyerProblemResponse>> Problems)> LoadIssuesAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid[] orderIds, CancellationToken cancellationToken)
    {
        var changes = new Dictionary<Guid, BuyerChangeRequestResponse>();
        await using (var cmd = new NpgsqlCommand("""
            select distinct on (sales_order_id) sales_order_id, id, message, status, reply, requested_by_name, created_at, decided_at
            from public.buyer_change_requests
            where sales_order_id = any(@ids)
            order by sales_order_id, created_at desc
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("ids", orderIds);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                changes[reader.GetGuid(0)] = new BuyerChangeRequestResponse(
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetFieldValue<DateTimeOffset>(6),
                    reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7));
            }
        }

        var problems = new Dictionary<Guid, List<BuyerProblemResponse>>();
        await using (var cmd = new NpgsqlCommand("""
            select r.sales_order_id, r.id, l.product_id, r.product_name, r.kind, r.quantity, r.note, r.status, r.reply,
                   r.credit_amount, cn.credit_note_number, r.reported_by_name, r.created_at, r.decided_at
            from public.buyer_problem_reports r
            left join public.sales_order_lines l on l.id = r.sales_order_line_id
            left join public.credit_notes cn on cn.id = r.credit_note_id
            where r.sales_order_id = any(@ids)
            order by r.sales_order_id, r.created_at
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("ids", orderIds);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var orderId = reader.GetGuid(0);
                if (!problems.TryGetValue(orderId, out var list))
                {
                    problems[orderId] = list = [];
                }

                list.Add(new BuyerProblemResponse(
                    reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetDecimal(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetDecimal(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10).ToUpperInvariant(),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.GetFieldValue<DateTimeOffset>(12),
                    reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13)));
            }
        }

        return (changes, problems);
    }
}

/// <param name="Status">pending, accepted (the farm will make the change) or declined.</param>
/// <param name="Reply">What the farm said back.</param>
public sealed record BuyerChangeRequestResponse(
    Guid Id,
    string Message,
    string Status,
    string? Reply,
    string? RequestedBy,
    DateTimeOffset RequestedAt,
    DateTimeOffset? DecidedAt);

/// <param name="Kind">quality, short, wrong_item or damaged.</param>
/// <param name="Status">open (with the farm), accepted or rejected.</param>
/// <param name="Credit">The credit note's total, with tax, when the farm credited it.</param>
public sealed record BuyerProblemResponse(
    Guid Id,
    Guid? ProductId,
    string ProductName,
    string Kind,
    decimal Quantity,
    string? Note,
    string Status,
    string? Reply,
    decimal? Credit,
    string? CreditNoteNumber,
    string? ReportedBy,
    DateTimeOffset ReportedAt,
    DateTimeOffset? DecidedAt);
