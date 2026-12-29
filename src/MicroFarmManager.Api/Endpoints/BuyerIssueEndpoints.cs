using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The farm's side of change requests and problem reports: what is waiting, and the
/// answers. Accepting a change means the farm will edit the order itself. Accepting a problem
/// can credit the buyer: a credit note for the reported units at the order's price and tax,
/// applied to the order's invoice when it has that much left to pay, otherwise left on the
/// customer's account.
/// </summary>
public static class BuyerIssueEndpoints
{
    public sealed record ReplyRequest(string? Reply);

    /// <param name="Credit">Issue a credit note for the reported units.</param>
    public sealed record AcceptProblemRequest(bool Credit, string? Reply);

    public static IEndpointRouteBuilder MapBuyerIssueEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/buyer-issues").RequireAuthorization().RequireActiveMember();
        group.MapGet("/", ListAsync).WithName("ListBuyerIssues").RequirePermission("orders:view");
        group.MapPost("/changes/{id:guid}/accept", (Guid id, [FromBody] ReplyRequest? request, ClaimsPrincipal user, [FromServices] ITenantContext tenant,
                [FromServices] NpgsqlDataSource dataSource, [FromServices] IRealtimeEventService realtime, CancellationToken cancellationToken) =>
                AnswerChangeAsync(id, "accepted", request?.Reply, user, tenant, dataSource, realtime, cancellationToken))
            .WithName("AcceptBuyerChangeRequest")
            .RequirePermission("orders:edit");
        group.MapPost("/changes/{id:guid}/decline", (Guid id, [FromBody] ReplyRequest? request, ClaimsPrincipal user, [FromServices] ITenantContext tenant,
                [FromServices] NpgsqlDataSource dataSource, [FromServices] IRealtimeEventService realtime, CancellationToken cancellationToken) =>
                AnswerChangeAsync(id, "declined", request?.Reply, user, tenant, dataSource, realtime, cancellationToken))
            .WithName("DeclineBuyerChangeRequest")
            .RequirePermission("orders:edit");
        group.MapPost("/problems/{id:guid}/accept", AcceptProblemAsync).WithName("AcceptBuyerProblem").RequirePermission("orders:edit");
        group.MapPost("/problems/{id:guid}/reject", RejectProblemAsync).WithName("RejectBuyerProblem").RequirePermission("orders:edit");
        return app;
    }

    private static async Task<IResult> ListAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var changes = new List<FarmChangeRequestResponse>();
        await using (var cmd = new NpgsqlCommand($"""
            select r.id, so.id, so.order_number, so.customer_id, {CustomerName}, b.name, coalesce(bl.name, cl.name),
                   so.target_delivery_date, so.status::text, r.message, r.requested_by_name, r.created_at
            from public.buyer_change_requests r
            join public.sales_orders so on so.id = r.sales_order_id and so.organization_id = r.organization_id
            join public.customers c on c.id = so.customer_id
            join public.buyer_businesses b on b.id = r.buyer_business_id
            left join public.buyer_locations bl on bl.id = r.buyer_location_id
            left join public.customer_locations cl on cl.id = so.customer_location_id
            where r.organization_id = @org_id and r.status = 'pending'
            order by r.created_at
            limit 100
            """, conn))
        {
            cmd.Parameters.AddWithValue("org_id", orgId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                changes.Add(new FarmChangeRequestResponse(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2).ToUpperInvariant(),
                    reader.GetGuid(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetFieldValue<DateOnly>(7),
                    reader.GetString(8),
                    reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.GetFieldValue<DateTimeOffset>(11)));
            }
        }

        var problems = new List<FarmProblemResponse>();
        await using (var cmd = new NpgsqlCommand($"""
            select r.id, so.id, so.order_number, so.customer_id, {CustomerName}, b.name, coalesce(bl.name, cl.name),
                   r.product_name, r.kind, r.quantity, r.note, r.reported_by_name, r.created_at, so.currency,
                   {CreditSql}, inv.id, inv.invoice_number, inv.balance_due
            from public.buyer_problem_reports r
            join public.sales_orders so on so.id = r.sales_order_id and so.organization_id = r.organization_id
            join public.sales_order_lines l on l.id = r.sales_order_line_id
            join public.customers c on c.id = so.customer_id
            join public.buyer_businesses b on b.id = r.buyer_business_id
            left join public.buyer_locations bl on bl.id = r.buyer_location_id
            left join public.customer_locations cl on cl.id = so.customer_location_id
            left join lateral (
                select i.id, i.invoice_number, i.balance_due from public.invoices i
                where i.sales_order_id = so.id and i.organization_id = so.organization_id
                  and i.status in ('issued', 'partially_paid', 'overdue')
                order by i.created_at desc
                limit 1
            ) inv on true
            where r.organization_id = @org_id and r.status = 'open'
            order by r.created_at
            limit 100
            """, conn))
        {
            cmd.Parameters.AddWithValue("org_id", orgId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                problems.Add(new FarmProblemResponse(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2).ToUpperInvariant(),
                    reader.GetGuid(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetString(7),
                    reader.GetString(8),
                    reader.GetDecimal(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.GetFieldValue<DateTimeOffset>(12),
                    reader.GetString(13).Trim(),
                    reader.GetDecimal(14),
                    reader.IsDBNull(15) ? null : reader.GetGuid(15),
                    reader.IsDBNull(16) ? null : reader.GetString(16).ToUpperInvariant(),
                    reader.IsDBNull(17) ? null : reader.GetDecimal(17)));
            }
        }

        return Results.Ok(new FarmBuyerIssuesResponse(changes, problems));
    }

    private static async Task<IResult> AnswerChangeAsync(
        Guid id,
        string status,
        string? reply,
        ClaimsPrincipal user,
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        reply = EndpointHelpers.TrimOrNull(reply);
        if (reply is { Length: > 500 })
        {
            return EndpointHelpers.Invalid("reply", "Keep the reply under 500 characters.");
        }

        var orgId = tenant.FarmId.Value;
        var by = OrganizationAuthorization.CallerId(user);
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        Guid orderId;
        string current;
        await using (var load = EndpointHelpers.Sql(conn, tx, """
            select sales_order_id, status from public.buyer_change_requests where id = @id and organization_id = @org_id for update
            """))
        {
            load.Parameters.AddWithValue("id", id);
            load.Parameters.AddWithValue("org_id", orgId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return EndpointHelpers.NotFound("No change request with that id.");
            }

            (orderId, current) = (reader.GetGuid(0), reader.GetString(1));
        }

        if (current != "pending")
        {
            return Answered(current);
        }

        await using (var update = EndpointHelpers.Sql(conn, tx, $"""
            update public.buyer_change_requests
            set status = @status, reply = @reply, decided_by = @by, decided_by_name = ({DeciderName}), decided_at = now()
            where id = @id
            """))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("org_id", orgId);
            update.Parameters.AddWithValue("status", status);
            update.Parameters.AddText("reply", reply);
            update.Parameters.AddTyped("by", NpgsqlDbType.Uuid, by);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await BuyerOrderEndpoints.DismissIssueAlertAsync(conn, tx, orgId, BuyerOrderEndpoints.ChangeAlertType, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        realtime.Publish(orgId, BuyerOrderEndpoints.ChangeEvent, new { requestId = id, orderId, status });
        return Results.Ok(new { status });
    }

    private static async Task<IResult> AcceptProblemAsync(
        Guid id,
        [FromBody] AcceptProblemRequest? request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var reply = EndpointHelpers.TrimOrNull(request?.Reply);
        if (reply is { Length: > 500 })
        {
            return EndpointHelpers.Invalid("reply", "Keep the reply under 500 characters.");
        }

        var orgId = tenant.FarmId.Value;
        var by = OrganizationAuthorization.CallerId(user);
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await LockProblemAsync(conn, tx, id, orgId, cancellationToken) is not { } problem)
        {
            return EndpointHelpers.NotFound("No problem report with that id.");
        }

        if (problem.Status != "open")
        {
            return Answered(problem.Status);
        }

        Guid? creditNoteId = null;
        decimal? credit = null;
        if (request?.Credit == true)
        {
            await using (var claim = new NpgsqlCommand("select set_config('request.jwt.claim.sub', @sub, true)", conn, tx))
            {
                claim.Parameters.AddWithValue("sub", by?.ToString() ?? string.Empty);
                await claim.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var draft = EndpointHelpers.Sql(conn, tx, $"""
                insert into public.credit_notes (organization_id, customer_id, invoice_id, credit_note_number, currency, reason)
                select @org_id, so.customer_id,
                       (select i.id from public.invoices i
                        where i.organization_id = @org_id and i.sales_order_id = so.id
                          and i.status in ('issued', 'partially_paid', 'overdue')
                          and i.total_amount - i.amount_paid - i.amount_credited >= {CreditSql}
                        order by i.created_at desc
                        limit 1),
                       @number, so.currency,
                       left(l.product_name || ' on ' || upper(so.order_number) || ', reported in the buyer app', 500)
                from public.buyer_problem_reports r
                join public.sales_orders so on so.id = r.sales_order_id and so.organization_id = r.organization_id
                join public.sales_order_lines l on l.id = r.sales_order_line_id
                where r.id = @id
                returning id
                """))
            {
                draft.Parameters.AddWithValue("id", id);
                draft.Parameters.AddWithValue("org_id", orgId);
                draft.Parameters.AddWithValue("number", $"cn-{id.ToString("N")[..12]}");
                creditNoteId = (Guid)(await draft.ExecuteScalarAsync(cancellationToken))!;
            }

            await using (var line = EndpointHelpers.Sql(conn, tx, """
                insert into public.credit_note_lines
                    (organization_id, credit_note_id, product_id, line_number, description, quantity, unit_price, tax_rate_percent, price_includes_tax)
                select @org_id, @credit_note_id, l.product_id, 1, left(l.product_name, 255), r.quantity,
                       round(l.unit_price * (1 - l.discount_percent / 100), 2), l.tax_rate_percent, l.price_includes_tax
                from public.buyer_problem_reports r
                join public.sales_order_lines l on l.id = r.sales_order_line_id
                where r.id = @id
                """))
            {
                line.Parameters.AddWithValue("id", id);
                line.Parameters.AddWithValue("org_id", orgId);
                line.Parameters.AddWithValue("credit_note_id", creditNoteId.Value);
                await line.ExecuteNonQueryAsync(cancellationToken);
            }

            try
            {
                await using var issue = EndpointHelpers.Sql(conn, tx, "select (public.issue_credit_note(@org_id, @id) ->> 'total_amount')::numeric");
                issue.Parameters.AddWithValue("org_id", orgId);
                issue.Parameters.AddWithValue("id", creditNoteId.Value);
                credit = (decimal)(await issue.ExecuteScalarAsync(cancellationToken))!;
            }
            catch (PostgresException exception) when (exception.MessageText == "Access denied")
            {
                return Results.Problem(
                    "Issuing credit needs billing permission. Accept it without credit, or ask an admin.",
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Not allowed");
            }
        }

        await DecideProblemAsync(conn, tx, id, orgId, "accepted", reply, creditNoteId, credit, by, cancellationToken);
        await BuyerOrderEndpoints.DismissIssueAlertAsync(conn, tx, orgId, BuyerOrderEndpoints.ProblemAlertType, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        realtime.Publish(orgId, BuyerOrderEndpoints.ProblemEvent, new { reportId = id, orderId = problem.OrderId, status = "accepted" });
        return Results.Ok(new { status = "accepted", credit, creditNoteId });
    }

    private static async Task<IResult> RejectProblemAsync(
        Guid id,
        [FromBody] ReplyRequest? request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var reply = EndpointHelpers.TrimOrNull(request?.Reply);
        if (reply is { Length: > 500 })
        {
            return EndpointHelpers.Invalid("reply", "Keep the reply under 500 characters.");
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await LockProblemAsync(conn, tx, id, orgId, cancellationToken) is not { } problem)
        {
            return EndpointHelpers.NotFound("No problem report with that id.");
        }

        if (problem.Status != "open")
        {
            return Answered(problem.Status);
        }

        await DecideProblemAsync(conn, tx, id, orgId, "rejected", reply, null, null, OrganizationAuthorization.CallerId(user), cancellationToken);
        await BuyerOrderEndpoints.DismissIssueAlertAsync(conn, tx, orgId, BuyerOrderEndpoints.ProblemAlertType, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        realtime.Publish(orgId, BuyerOrderEndpoints.ProblemEvent, new { reportId = id, orderId = problem.OrderId, status = "rejected" });
        return Results.Ok(new { status = "rejected" });
    }

    /// <summary>The reported units at the order line's price after discount, with tax, as the credit note line computes it.</summary>
    private const string CreditSql = """
        round(r.quantity * round(l.unit_price * (1 - l.discount_percent / 100), 2)
              * (case when l.price_includes_tax then 1 else 1 + l.tax_rate_percent / 100 end), 2)
        """;

    private const string CustomerName = "coalesce(nullif(btrim(c.company_name), ''), c.name)";

    private const string DeciderName = """
        select coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1))
        from public.organization_memberships m
        join auth.users u on u.id = m.user_id
        where m.organization_id = @org_id and m.user_id = @by
        limit 1
        """;

    private sealed record LockedProblem(Guid OrderId, string Status);

    private static async Task<LockedProblem?> LockProblemAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, Guid orgId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select sales_order_id, status from public.buyer_problem_reports where id = @id and organization_id = @org_id for update
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org_id", orgId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new LockedProblem(reader.GetGuid(0), reader.GetString(1)) : null;
    }

    private static async Task DecideProblemAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid id,
        Guid orgId,
        string status,
        string? reply,
        Guid? creditNoteId,
        decimal? credit,
        Guid? by,
        CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, $"""
            update public.buyer_problem_reports
            set status = @status, reply = @reply, credit_note_id = @credit_note_id, credit_amount = @credit,
                decided_by = @by, decided_by_name = ({DeciderName}), decided_at = now()
            where id = @id
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddText("reply", reply);
        cmd.Parameters.AddTyped("credit_note_id", NpgsqlDbType.Uuid, creditNoteId);
        cmd.Parameters.AddTyped("credit", NpgsqlDbType.Numeric, credit);
        cmd.Parameters.AddTyped("by", NpgsqlDbType.Uuid, by);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static IResult Answered(string status) => Results.Problem(
        $"This was already {status}.",
        statusCode: StatusCodes.Status409Conflict,
        title: "Already answered");
}

public sealed record FarmBuyerIssuesResponse(IReadOnlyList<FarmChangeRequestResponse> ChangeRequests, IReadOnlyList<FarmProblemResponse> Problems);

/// <param name="OrderStatus">The order's status now, e.g. confirmed or packed.</param>
public sealed record FarmChangeRequestResponse(
    Guid Id,
    Guid OrderId,
    string OrderNumber,
    Guid CustomerId,
    string CustomerName,
    string BusinessName,
    string? OutletName,
    DateOnly DeliveryDate,
    string OrderStatus,
    string Message,
    string? RequestedBy,
    DateTimeOffset RequestedAt);

/// <param name="Kind">quality, short, wrong_item or damaged.</param>
/// <param name="Credit">What crediting it would come to: the units at the order's price, with tax.</param>
/// <param name="InvoiceId">The order's open invoice, which a credit comes off when it has that much left to pay.</param>
public sealed record FarmProblemResponse(
    Guid Id,
    Guid OrderId,
    string OrderNumber,
    Guid CustomerId,
    string CustomerName,
    string BusinessName,
    string? OutletName,
    string ProductName,
    string Kind,
    decimal Quantity,
    string? Note,
    string? ReportedBy,
    DateTimeOffset ReportedAt,
    string Currency,
    decimal Credit,
    Guid? InvoiceId,
    string? InvoiceNumber,
    decimal? InvoiceBalance);
