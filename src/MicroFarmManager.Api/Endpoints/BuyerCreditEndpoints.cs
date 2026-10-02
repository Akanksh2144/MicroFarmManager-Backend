using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// A Tatsoi buyer asks a farm for credit terms, the farm offers net days and a limit or
/// declines, and the buyer accepts or turns the offer down. Accepting writes net terms onto the
/// customer, or onto the outlet when the farm bills each outlet on its own.
/// </summary>
public static class BuyerCreditEndpoints
{
    public const string RequestEvent = "buyer.credit_request";
    public const string AlertType = "buyer_credit_request";
    private const int MaxDays = 120;

    public static class Statuses
    {
        public const string Requested = "requested";
        public const string Offered = "offered";
        public const string Accepted = "accepted";
        public const string Declined = "declined";
        public const string TurnedDown = "turned_down";
        public const string Withdrawn = "withdrawn";
    }

    public sealed record AskRequest(Guid? FarmId, Guid? LocationId, int? NetDays, string? Note);

    public sealed record OfferRequest(int? NetDays, decimal? CreditLimit);

    public sealed record DeclineRequest(string? Reason);

    public static IEndpointRouteBuilder MapBuyerCreditEndpoints(this IEndpointRouteBuilder app)
    {
        var buyer = app.MapGroup("/api/v1/buyer/credit-requests").RequireAuthorization();
        buyer.MapGet("/", ListMineAsync).WithName("ListMyCreditRequests");
        buyer.MapPost("/", AskAsync).WithName("AskFarmForCredit");
        buyer.MapPost("/{id:guid}/accept", AcceptAsync).WithName("AcceptCreditOffer");
        buyer.MapPost("/{id:guid}/turn-down", TurnDownAsync).WithName("TurnDownCreditRequest");

        var farm = app.MapGroup("/api/v1/credit-requests").RequireAuthorization().RequireActiveMember();
        farm.MapGet("/", ListForFarmAsync)
            .WithName("ListCreditRequests")
            .RequirePermission("customers:view", "customers:manage");
        farm.MapPost("/{id:guid}/offer", OfferAsync)
            .WithName("OfferCreditTerms")
            .RequirePermission("customers:manage");
        farm.MapPost("/{id:guid}/decline", DeclineAsync)
            .WithName("DeclineCreditRequest")
            .RequirePermission("customers:manage");

        return app;
    }

    /// <summary>Who may ask for or accept credit: admins, accounts, and outlet managers for their own outlets.</summary>
    public static bool CanHandleMoney(BuyerMembership member, Guid locationId) =>
        member.Role is BuyerAccess.Roles.Admin or BuyerAccess.Roles.Accounts
        || (member.Role == BuyerAccess.Roles.OutletManager && BuyerAccess.Covers(member.LocationIds, locationId));

    // ---------------------------------------------------------------------------- buyer

    private static async Task<IResult> ListMineAsync(ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : BuyerAccess.NoBusiness();
        }

        var all = await LoadForBuyerAsync(conn, null, member.BusinessId, null, cancellationToken);
        return Results.Ok(all.Where(r => r.Scope == "customer" || r.LocationId is not { } location || BuyerAccess.Covers(member.LocationIds, location)).ToList());
    }

    private static async Task<IResult> AskAsync(
        [FromBody] AskRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (request.FarmId is not { } orgId)
        {
            return EndpointHelpers.Invalid("farmId", "Pick the farm to ask.");
        }

        if (request.LocationId is not { } locationId)
        {
            return EndpointHelpers.Invalid("locationId", "Pick the outlet the credit is for.");
        }

        if (request.NetDays is not (>= 1 and <= MaxDays) || request.NetDays is not { } days)
        {
            return EndpointHelpers.Invalid("netDays", $"Ask for 1 to {MaxDays} days.");
        }

        var note = EndpointHelpers.TrimOrNull(request.Note);
        if (note is { Length: > 300 })
        {
            return EndpointHelpers.Invalid("note", "Keep the note under 300 characters.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : BuyerAccess.NoBusiness();
        }

        if (!CanHandleMoney(member, locationId))
        {
            return BuyerAccess.NotAllowed("Ask an admin or accounts to request credit.");
        }

        if (await BuyerCatalogEndpoints.LoadOutletAsync(conn, tx, orgId, member.BusinessId, locationId, cancellationToken) is not { } outlet)
        {
            return BuyerCatalogEndpoints.NotServed();
        }

        if (outlet.PaymentMode == BuyerCatalogEndpoints.PaymentModes.Credit)
        {
            return Results.Problem(
                $"{outlet.FarmName} already gives you Net {outlet.PaymentTermsDays ?? 0}.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Already on credit");
        }

        var perOutlet = outlet.BillingMode == "per_location";
        Guid id;
        try
        {
            await using var insert = EndpointHelpers.Sql(conn, tx, """
                insert into public.buyer_credit_requests
                    (organization_id, customer_id, customer_location_id, buyer_business_id, buyer_location_id, requested_days, note, requested_by)
                values (@org_id, @customer_id, @customer_location_id, @business_id, @location_id, @days, @note, @requested_by)
                returning id
                """);
            insert.Parameters.AddWithValue("org_id", orgId);
            insert.Parameters.AddWithValue("customer_id", outlet.CustomerId);
            insert.Parameters.AddTyped("customer_location_id", NpgsqlDbType.Uuid, perOutlet ? outlet.CustomerLocationId : null);
            insert.Parameters.AddWithValue("business_id", member.BusinessId);
            insert.Parameters.AddWithValue("location_id", locationId);
            insert.Parameters.AddWithValue("days", (short)days);
            insert.Parameters.AddText("note", note);
            insert.Parameters.AddTyped("requested_by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
            id = (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Problem(
                $"You already asked {outlet.FarmName}. They reply in Tatsoi.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Already asked");
        }

        var title = BuyerOutlets.Clip($"{member.BusinessName} asks for Net {days} credit", 255);
        var message = (perOutlet ? $"For {outlet.OutletName}. " : string.Empty) + (note is null ? "Offer terms and a limit, or decline." : $"“{note}”");
        var (alertId, at) = await RaiseAlertAsync(conn, tx, orgId, id, title, message, cancellationToken);
        var created = (await LoadForBuyerAsync(conn, tx, member.BusinessId, id, cancellationToken)).Single();
        await tx.CommitAsync(cancellationToken);

        realtime.Publish(orgId, AlertCreatedEvent.EventType, AlertCreatedEvent.Create(alertId, null, AlertType, "info", title, message, AlertType, id, at));
        realtime.Publish(orgId, RequestEvent, new { requestId = id, status = Statuses.Requested });
        return Results.Ok(created);
    }

    private static async Task<IResult> AcceptAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : BuyerAccess.NoBusiness();
        }

        if (await LockForBuyerAsync(conn, tx, id, member.BusinessId, cancellationToken) is not { } row)
        {
            return EndpointHelpers.NotFound("No credit request with that id.");
        }

        if (row.LocationId is { } location && !CanHandleMoney(member, location))
        {
            return BuyerAccess.NotAllowed("Ask an admin or accounts to accept credit terms.");
        }

        if (row.Status != Statuses.Offered)
        {
            return Settled(row.Status);
        }

        await using (var apply = EndpointHelpers.Sql(conn, tx, row.CustomerLocationId is null
            ? """
              update public.customers
              set payment_terms = 'net', payment_terms_days = @days, credit_limit = @limit, updated_at = now()
              where id = @customer_id and organization_id = @org_id
              """
            : """
              update public.customer_locations
              set payment_terms = 'net', payment_terms_days = @days, credit_limit = @limit, updated_at = now()
              where id = @customer_location_id and organization_id = @org_id
              """))
        {
            apply.Parameters.AddWithValue("days", (short)row.OfferedDays!.Value);
            apply.Parameters.AddWithValue("limit", row.OfferedLimit!.Value);
            apply.Parameters.AddWithValue("customer_id", row.CustomerId);
            apply.Parameters.AddTyped("customer_location_id", NpgsqlDbType.Uuid, row.CustomerLocationId);
            apply.Parameters.AddWithValue("org_id", row.OrgId);
            if (await apply.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                return EndpointHelpers.NotFound("The farm no longer has this customer.");
            }
        }

        await AnswerAsync(conn, tx, id, Statuses.Accepted, OrganizationAuthorization.CallerId(user), cancellationToken);
        var result = (await LoadForBuyerAsync(conn, tx, member.BusinessId, id, cancellationToken)).Single();
        await tx.CommitAsync(cancellationToken);
        realtime.Publish(row.OrgId, RequestEvent, new { requestId = id, status = Statuses.Accepted });
        return Results.Ok(result);
    }

    /// <summary>Withdraws a request the farm has not answered, or turns down its offer.</summary>
    private static async Task<IResult> TurnDownAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : BuyerAccess.NoBusiness();
        }

        if (await LockForBuyerAsync(conn, tx, id, member.BusinessId, cancellationToken) is not { } row)
        {
            return EndpointHelpers.NotFound("No credit request with that id.");
        }

        if (row.LocationId is { } location && !CanHandleMoney(member, location))
        {
            return BuyerAccess.NotAllowed("Ask an admin or accounts to answer the farm.");
        }

        if (row.Status is not (Statuses.Requested or Statuses.Offered))
        {
            return Settled(row.Status);
        }

        var status = row.Status == Statuses.Offered ? Statuses.TurnedDown : Statuses.Withdrawn;
        await AnswerAsync(conn, tx, id, status, OrganizationAuthorization.CallerId(user), cancellationToken);
        await DismissAlertAsync(conn, tx, row.OrgId, id, cancellationToken);
        var result = (await LoadForBuyerAsync(conn, tx, member.BusinessId, id, cancellationToken)).Single();
        await tx.CommitAsync(cancellationToken);
        realtime.Publish(row.OrgId, RequestEvent, new { requestId = id, status });
        return Results.Ok(result);
    }

    // ---------------------------------------------------------------------------- farm

    private static async Task<IResult> ListForFarmAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand("""
            select r.id, r.status, r.customer_id, c.name, b.name, coalesce(bl.name, cl.name), r.customer_location_id is not null,
                   r.requested_days, r.note, r.offered_days, r.offered_limit,
                   coalesce(cl.payment_terms, c.payment_terms)::text, coalesce(cl.payment_terms_days, c.payment_terms_days)::int,
                   case when r.customer_location_id is not null then coalesce(cl.credit_limit, nullif(c.credit_limit, 0)) else nullif(c.credit_limit, 0) end,
                   coalesce(nullif(btrim(c.currency), ''), o.currency), r.created_at
            from public.buyer_credit_requests r
            join public.customers c on c.id = r.customer_id
            join public.organizations o on o.id = r.organization_id
            join public.buyer_businesses b on b.id = r.buyer_business_id
            left join public.buyer_locations bl on bl.id = r.buyer_location_id
            left join public.customer_locations cl on cl.id = r.customer_location_id
            where r.organization_id = @org_id and r.status in ('requested', 'offered')
            order by r.created_at desc
            limit 100
            """, conn);
        cmd.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
        var list = new List<FarmCreditRequestResponse>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new FarmCreditRequestResponse(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetGuid(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetBoolean(6) ? "outlet" : "customer",
                reader.GetInt16(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetInt16(9),
                reader.IsDBNull(10) ? null : reader.GetDecimal(10),
                reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetInt32(12),
                reader.IsDBNull(13) ? null : reader.GetDecimal(13),
                reader.GetString(14).Trim(),
                reader.GetFieldValue<DateTimeOffset>(15)));
        }

        return Results.Ok(list);
    }

    private static async Task<IResult> OfferAsync(
        Guid id,
        [FromBody] OfferRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (request.NetDays is not (>= 1 and <= MaxDays) || request.NetDays is not { } days)
        {
            return EndpointHelpers.Invalid("netDays", $"Offer 1 to {MaxDays} days.");
        }

        if (request.CreditLimit is not { } limit || limit <= 0 || limit > 9_999_999_999m)
        {
            return EndpointHelpers.Invalid("creditLimit", "Set a credit limit above zero.");
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await LockForFarmAsync(conn, tx, id, orgId, cancellationToken) is not { } status)
        {
            return EndpointHelpers.NotFound("No credit request with that id.");
        }

        if (status is not (Statuses.Requested or Statuses.Offered))
        {
            return Settled(status);
        }

        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_credit_requests
            set status = 'offered', offered_days = @days, offered_limit = @limit, offered_by = @by, offered_at = now()
            where id = @id
            """))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("days", (short)days);
            cmd.Parameters.AddWithValue("limit", decimal.Round(limit, 2));
            cmd.Parameters.AddTyped("by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await DismissAlertAsync(conn, tx, orgId, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        realtime.Publish(orgId, RequestEvent, new { requestId = id, status = Statuses.Offered });
        return Results.Ok(new { status = Statuses.Offered });
    }

    private static async Task<IResult> DeclineAsync(
        Guid id,
        [FromBody] DeclineRequest? request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var reason = EndpointHelpers.TrimOrNull(request?.Reason);
        if (reason is { Length: > 300 })
        {
            return EndpointHelpers.Invalid("reason", "Keep the reason under 300 characters.");
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await LockForFarmAsync(conn, tx, id, orgId, cancellationToken) is not { } status)
        {
            return EndpointHelpers.NotFound("No credit request with that id.");
        }

        if (status is not (Statuses.Requested or Statuses.Offered))
        {
            return Settled(status);
        }

        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_credit_requests
            set status = 'declined', decline_reason = @reason, offered_by = @by, offered_at = now()
            where id = @id
            """))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddText("reason", reason);
            cmd.Parameters.AddTyped("by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await DismissAlertAsync(conn, tx, orgId, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        realtime.Publish(orgId, RequestEvent, new { requestId = id, status = Statuses.Declined });
        return Results.Ok(new { status = Statuses.Declined });
    }

    // ---------------------------------------------------------------------------- helpers

    private sealed record LockedRequest(Guid OrgId, string Status, Guid CustomerId, Guid? CustomerLocationId, Guid? LocationId, int? OfferedDays, decimal? OfferedLimit);

    private static async Task<LockedRequest?> LockForBuyerAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, Guid businessId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select organization_id, status, customer_id, customer_location_id, buyer_location_id, offered_days, offered_limit
            from public.buyer_credit_requests where id = @id and buyer_business_id = @business_id for update
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("business_id", businessId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new LockedRequest(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetGuid(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3),
            reader.IsDBNull(4) ? null : reader.GetGuid(4),
            reader.IsDBNull(5) ? null : reader.GetInt16(5),
            reader.IsDBNull(6) ? null : reader.GetDecimal(6));
    }

    private static async Task<string?> LockForFarmAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, Guid orgId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, "select status from public.buyer_credit_requests where id = @id and organization_id = @org_id for update");
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org_id", orgId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task AnswerAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, string status, Guid? by, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, "update public.buyer_credit_requests set status = @status, answered_by = @by, answered_at = now() where id = @id");
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddTyped("by", NpgsqlDbType.Uuid, by);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The latest request per farm and scope (the whole customer, or one outlet when billed on its own).</summary>
    private static async Task<List<BuyerCreditRequestResponse>> LoadForBuyerAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid businessId, Guid? id, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select distinct on (r.organization_id, coalesce(r.customer_location_id, '00000000-0000-0000-0000-000000000000'::uuid))
                   r.id, r.organization_id, o.name, r.buyer_location_id, r.customer_location_id is not null, r.status,
                   r.requested_days, r.note, r.offered_days, r.offered_limit, r.decline_reason, r.created_at, r.updated_at
            from public.buyer_credit_requests r
            join public.organizations o on o.id = r.organization_id
            where r.buyer_business_id = @business_id and (@id::uuid is null or r.id = @id)
            order by r.organization_id, coalesce(r.customer_location_id, '00000000-0000-0000-0000-000000000000'::uuid), r.created_at desc
            """, conn, tx);
        cmd.Parameters.AddWithValue("business_id", businessId);
        cmd.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id);
        var list = new List<BuyerCreditRequestResponse>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new BuyerCreditRequestResponse(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.GetBoolean(4) ? "outlet" : "customer",
                reader.GetString(5),
                reader.GetInt16(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetInt16(8),
                reader.IsDBNull(9) ? null : reader.GetDecimal(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetFieldValue<DateTimeOffset>(11),
                reader.GetFieldValue<DateTimeOffset>(12)));
        }

        return list;
    }

    private static async Task<(Guid Id, DateTimeOffset At)> RaiseAlertAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid requestId, string title, string message, CancellationToken cancellationToken)
    {
        await using var alert = EndpointHelpers.Sql(conn, tx, """
            insert into public.system_alerts (organization_id, alert_type, severity, title, message, entity_type, entity_id)
            values (@org_id, @alert_type, 'info', @title, @message, @alert_type, @id)
            on conflict (organization_id, entity_id, alert_type) do update
            set title = excluded.title, message = excluded.message, is_dismissed = false, is_read = false, created_at = now()
            returning id, created_at
            """);
        alert.Parameters.AddWithValue("org_id", orgId);
        alert.Parameters.AddWithValue("alert_type", AlertType);
        alert.Parameters.AddWithValue("title", title);
        alert.Parameters.AddWithValue("message", message);
        alert.Parameters.AddWithValue("id", requestId);
        await using var reader = await alert.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1));
    }

    private static async Task DismissAlertAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid requestId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            update public.system_alerts set is_dismissed = true, updated_at = now()
            where organization_id = @org_id and entity_type = @type and entity_id = @id and not is_dismissed
            """);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("type", AlertType);
        cmd.Parameters.AddWithValue("id", requestId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static IResult Settled(string status) => Results.Problem(
        status switch
        {
            Statuses.Accepted => "These terms were already accepted.",
            Statuses.Declined => "The farm already declined this request.",
            Statuses.TurnedDown => "The buyer turned this offer down.",
            Statuses.Withdrawn => "The buyer withdrew this request.",
            Statuses.Requested => "The farm has not offered terms yet.",
            _ => "This request is already settled.",
        },
        statusCode: StatusCodes.Status409Conflict,
        title: "Already settled");
}

/// <param name="Scope">customer: the terms cover every outlet; outlet: the farm bills this outlet on its own.</param>
public sealed record BuyerCreditRequestResponse(
    Guid Id,
    Guid FarmId,
    string FarmName,
    Guid? LocationId,
    string Scope,
    string Status,
    int RequestedDays,
    string? Note,
    int? OfferedDays,
    decimal? OfferedLimit,
    string? DeclineReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <param name="OutletName">The outlet that asked.</param>
/// <param name="PaymentTerms">The customer's (or outlet's) terms today.</param>
public sealed record FarmCreditRequestResponse(
    Guid Id,
    string Status,
    Guid CustomerId,
    string CustomerName,
    string BusinessName,
    string? OutletName,
    string Scope,
    int RequestedDays,
    string? Note,
    int? OfferedDays,
    decimal? OfferedLimit,
    string PaymentTerms,
    int? PaymentTermsDays,
    decimal? CreditLimit,
    string Currency,
    DateTimeOffset CreatedAt);
