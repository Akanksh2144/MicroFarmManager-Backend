using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// buyers asking to buy from a farm, outlet by outlet, and the farm's answer. A request
/// belongs to the buyer's business; the farm creates or links a customer and approves or
/// declines each outlet. Once a business is a customer, new outlets inside one of the farm's
/// delivery areas are approved straight away and others wait for the farm.
/// </summary>
public static class BuyerRequestEndpoints
{
    public const string RequestEvent = "buyer.connection_request";
    public const string AlertType = "buyer_connection_request";
    private const int MaxListed = 100;

    public static class Statuses
    {
        public const string Pending = "pending";
        public const string Approved = "approved";
        public const string Declined = "declined";
        public const string Cancelled = "cancelled";

        public static readonly string[] All = [Pending, Approved, Declined, Cancelled];
    }

    public static class Decisions
    {
        public const string Pending = "pending";
        public const string Approved = "approved";
        public const string Declined = "declined";
        public const string Withdrawn = "withdrawn";
    }

    /// <param name="LocationIds">Outlets to ask for; empty means every outlet the caller covers.</param>
    /// <remarks>The business and delivery fields are for callers without a business yet: one is created from them.</remarks>
    public sealed record CreateRequest(
        string? Code,
        List<Guid>? LocationIds,
        string? BusinessName,
        string? BusinessType,
        string? ContactName,
        string? Phone,
        string? Email,
        string? Gstin,
        string? LocationName,
        string? DeliveryAddress,
        string? DeliveryCity,
        string? DeliveryPostalCode,
        string? Note);

    public sealed record AddOutletsRequest(List<Guid>? LocationIds);

    public sealed record OutletDecision(Guid Id, bool Approve, Guid? ZoneId, string? Reason);

    /// <param name="CustomerId">Link this existing customer; leave empty to create one from the request.</param>
    /// <param name="Locations">One decision per outlet; leave empty to approve every pending outlet.</param>
    public sealed record ApproveRequest(Guid? CustomerId, Guid? GroupId, List<OutletDecision>? Locations);

    public sealed record DeclineRequest(string? Reason);

    /// <param name="AllowSubstitutes">The default for new orders to this farm.</param>
    public sealed record UpdateConnectionRequest(bool? AllowSubstitutes);

    public static IEndpointRouteBuilder MapBuyerRequestEndpoints(this IEndpointRouteBuilder app)
    {
        var buyer = app.MapGroup("/api/v1/buyer/connections").RequireAuthorization();

        buyer.MapGet("/", ListMineAsync).WithName("ListMyFarmConnections");
        buyer.MapPost("/", CreateAsync).WithName("RequestFarmConnection");
        buyer.MapDelete("/{id:guid}", CancelAsync).WithName("CancelFarmConnectionRequest");
        buyer.MapPatch("/{id:guid}", UpdateMineAsync).WithName("UpdateFarmConnection");
        buyer.MapPost("/{id:guid}/locations", AddOutletsAsync).WithName("AddOutletsToFarmConnection");
        buyer.MapDelete("/{id:guid}/locations/{locationId:guid}", WithdrawOutletAsync).WithName("WithdrawOutletFromFarmConnection");

        var farm = app.MapGroup("/api/v1/buyer-connect/requests").RequireAuthorization().RequireActiveMember();

        farm.MapGet("/", ListForFarmAsync)
            .WithName("ListBuyerConnectionRequests")
            .RequirePermission("customers:view", "customers:manage");
        farm.MapPost("/{id:guid}/approve", ApproveAsync)
            .WithName("ApproveBuyerConnectionRequest")
            .RequirePermission("customers:manage");
        farm.MapPost("/{id:guid}/decline", DeclineAsync)
            .WithName("DeclineBuyerConnectionRequest")
            .RequirePermission("customers:manage");

        return app;
    }

    // ------------------------------------------------------------------------- buyer side

    private static async Task<IResult> ListMineAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : Results.Ok(Array.Empty<BuyerConnectionResponse>());
        }

        return Results.Ok(await LoadConnectionsAsync(conn, null, member.BusinessId, null, cancellationToken));
    }

    private static async Task<IResult> CreateAsync(
        ClaimsPrincipal user,
        [FromBody] CreateRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (ReferralCodes.Normalize(request.Code) is not { Length: 8 } code)
        {
            return EndpointHelpers.Invalid("code", "Enter the 8-character farm code from the farm's QR, card or link.");
        }

        var note = EndpointHelpers.TrimOrNull(request.Note);
        if (note is { Length: > 500 })
        {
            return EndpointHelpers.Invalid("note", "Keep the note under 500 characters.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var member = await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken);
        if (member is null)
        {
            var (error, created) = await CreateBusinessFromRequestAsync(conn, tx, user, userId, request, cancellationToken);
            if (error is not null)
            {
                return error;
            }

            member = created!;
        }

        var (farmError, farm) = await FindFarmAsync(conn, tx, code, cancellationToken);
        if (farmError is not null)
        {
            return farmError;
        }

        var outcome = await AskAsync(conn, tx, member, userId, farm!.Value.OrgId, farm.Value.Name, request.LocationIds, note, cancellationToken);
        if (outcome.Error is not null)
        {
            return outcome.Error;
        }

        var connection = (await LoadConnectionsAsync(conn, tx, member.BusinessId, outcome.RequestId, cancellationToken)).Single();
        await tx.CommitAsync(cancellationToken);
        outcome.Publish(realtime);
        return Results.Created($"/api/v1/buyer/connections/{connection.Id}", connection);
    }

    private static async Task<IResult> AddOutletsAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromBody] AddOutletsRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        Guid orgId;
        string farmName;
        await using (var load = EndpointHelpers.Sql(conn, tx, """
            select r.organization_id, o.name from public.buyer_connection_requests r
            join public.organizations o on o.id = r.organization_id
            where r.id = @id and r.buyer_business_id = @business_id and r.status in ('pending', 'approved')
            """))
        {
            load.Parameters.AddWithValue("id", id);
            load.Parameters.AddWithValue("business_id", member.BusinessId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return EndpointHelpers.NotFound("No open connection with that id.");
            }

            orgId = reader.GetGuid(0);
            farmName = reader.GetString(1);
        }

        if (request.LocationIds is not { Count: > 0 })
        {
            return EndpointHelpers.Invalid("locationIds", "Pick the outlets to add.");
        }

        var outcome = await AskAsync(conn, tx, member, userId, orgId, farmName, request.LocationIds, null, cancellationToken);
        if (outcome.Error is not null)
        {
            return outcome.Error;
        }

        var connection = (await LoadConnectionsAsync(conn, tx, member.BusinessId, outcome.RequestId, cancellationToken)).Single();
        await tx.CommitAsync(cancellationToken);
        outcome.Publish(realtime);
        return Results.Ok(connection);
    }

    private sealed record AskOutcome(
        IResult? Error,
        Guid RequestId,
        Guid OrgId,
        string RequestStatus,
        (Guid Id, string Title, string Message, DateTimeOffset At)? Alert)
    {
        public void Publish(IRealtimeEventService realtime)
        {
            if (Alert is { } alert)
            {
                PublishAlert(realtime, OrgId, alert.Id, RequestId, alert.Title, alert.Message, alert.At);
            }

            realtime.Publish(OrgId, RequestEvent, new { requestId = RequestId, status = RequestStatus });
        }
    }

    /// <summary>
    /// Asks a farm to serve some of the business's outlets: starts a request, adds to a pending
    /// one, or, once the business is a customer, approves outlets inside a delivery area and
    /// leaves the rest for the farm.
    /// </summary>
    private static async Task<AskOutcome> AskAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        BuyerMembership member,
        Guid userId,
        Guid orgId,
        string farmName,
        List<Guid>? requestedIds,
        string? note,
        CancellationToken cancellationToken)
    {
        AskOutcome Fail(IResult error) => new(error, Guid.Empty, orgId, string.Empty, null);

        if (!BuyerAccess.CanChooseFarms(member.Role, member.SupplierChoice))
        {
            return Fail(BuyerAccess.NotAllowed(member.Role == BuyerAccess.Roles.OutletManager
                ? "Your business has HQ choose farms. Ask an admin to add this farm."
                : "Only admins and outlet managers can ask farms to deliver."));
        }

        var active = await BuyerOutlets.ActiveAsync(conn, tx, member.BusinessId, cancellationToken);
        List<BuyerLocationRow> outlets;
        if (requestedIds is { Count: > 0 })
        {
            var wanted = requestedIds.Distinct().ToList();
            outlets = active.Where(l => wanted.Contains(l.Id)).ToList();
            if (outlets.Count != wanted.Count)
            {
                return Fail(EndpointHelpers.Invalid("locationIds", "Pick open outlets of your business."));
            }

            if (!BuyerAccess.CanRequestFor(member.Role, member.SupplierChoice, member.LocationIds, wanted))
            {
                return Fail(BuyerAccess.NotAllowed("You can only ask farms to deliver to your own outlets."));
            }
        }
        else
        {
            outlets = active.Where(l => BuyerAccess.Covers(member.LocationIds, l.Id)).ToList();
        }

        if (outlets.Count == 0)
        {
            return Fail(EndpointHelpers.Invalid("locationIds", "Add an outlet first so the farm knows where to deliver."));
        }

        Guid requestId;
        string status;
        Guid? customerId;
        await using (var existing = EndpointHelpers.Sql(conn, tx, """
            select id, status, customer_id from public.buyer_connection_requests
            where organization_id = @org_id and buyer_business_id = @business_id and status in ('pending', 'approved')
            for update
            """))
        {
            existing.Parameters.AddWithValue("org_id", orgId);
            existing.Parameters.AddWithValue("business_id", member.BusinessId);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                requestId = reader.GetGuid(0);
                status = reader.GetString(1);
                customerId = reader.IsDBNull(2) ? null : reader.GetGuid(2);
            }
            else
            {
                requestId = Guid.Empty;
                status = string.Empty;
                customerId = null;
            }
        }

        var isNew = requestId == Guid.Empty;
        if (isNew)
        {
            var first = outlets[0];
            await using var insert = EndpointHelpers.Sql(conn, tx, """
                insert into public.buyer_connection_requests
                    (organization_id, buyer_user_id, buyer_business_id, business_name, business_type, contact_name, phone, email, gstin,
                     location_name, delivery_address, delivery_city, delivery_postal_code, note)
                select @org_id, @user_id, b.id, b.name, b.business_type, coalesce(m.name, @contact_name), @phone, m.invited_email,
                       coalesce(b.gstin, @gstin), @location_name, @address, @city, @postal_code, @note
                from public.buyer_businesses b
                join public.buyer_business_members m on m.id = @member_id
                where b.id = @business_id
                returning id
                """);
            insert.Parameters.AddWithValue("org_id", orgId);
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("business_id", member.BusinessId);
            insert.Parameters.AddWithValue("member_id", member.MemberId);
            insert.Parameters.AddText("contact_name", first.ContactName);
            insert.Parameters.AddText("phone", first.Phone);
            insert.Parameters.AddText("gstin", first.Gstin);
            insert.Parameters.AddWithValue("location_name", first.Name);
            insert.Parameters.AddWithValue("address", first.Address);
            insert.Parameters.AddText("city", first.City);
            insert.Parameters.AddWithValue("postal_code", first.PostalCode);
            insert.Parameters.AddText("note", note);
            try
            {
                requestId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return Fail(Results.Problem($"Your request to {farmName} is waiting for approval.", statusCode: StatusCodes.Status409Conflict, title: "Request already sent"));
            }

            status = Statuses.Pending;
        }

        var open = new HashSet<Guid>();
        await using (var already = EndpointHelpers.Sql(conn, tx, """
            select buyer_location_id from public.buyer_connection_request_locations
            where request_id = @id and buyer_location_id is not null and decision in ('pending', 'approved')
            """))
        {
            already.Parameters.AddWithValue("id", requestId);
            await using var reader = await already.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                open.Add(reader.GetGuid(0));
            }
        }

        var fresh = outlets.Where(l => !open.Contains(l.Id)).ToList();
        if (fresh.Count == 0)
        {
            return Fail(Results.Problem(
                status == Statuses.Approved ? $"You already buy from {farmName} for these outlets." : $"Your request to {farmName} is waiting for approval.",
                statusCode: StatusCodes.Status409Conflict,
                title: status == Statuses.Approved ? "Already connected" : "Request already sent"));
        }

        var waiting = new List<string>();
        foreach (var outlet in fresh)
        {
            var zoneId = await BuyerAccess.MatchZoneAsync(conn, tx, orgId, outlet.PostalCode, cancellationToken);
            var autoApprove = status == Statuses.Approved && customerId is not null && zoneId is not null;
            Guid? customerLocationId = autoApprove
                ? await BuyerOutlets.AttachAsync(conn, tx, orgId, customerId!.Value, outlet, zoneId, "active", false, cancellationToken)
                : null;
            await using var add = EndpointHelpers.Sql(conn, tx, """
                insert into public.buyer_connection_request_locations
                    (request_id, organization_id, buyer_location_id, name, address, city, postal_code, contact_name, phone,
                     matched_zone_id, decision, customer_location_id, requested_by, decided_at)
                values (@request_id, @org_id, @location_id, @name, @address, @city, @postal_code, @contact_name, @phone,
                        @zone_id, @decision, @customer_location_id, @user_id, case when @decision = 'approved' then now() end)
                """);
            add.Parameters.AddWithValue("request_id", requestId);
            add.Parameters.AddWithValue("org_id", orgId);
            add.Parameters.AddWithValue("location_id", outlet.Id);
            add.Parameters.AddWithValue("name", BuyerOutlets.Clip(outlet.Name, 150));
            add.Parameters.AddWithValue("address", outlet.Address);
            add.Parameters.AddText("city", outlet.City);
            add.Parameters.AddWithValue("postal_code", outlet.PostalCode);
            add.Parameters.AddText("contact_name", outlet.ContactName);
            add.Parameters.AddText("phone", outlet.Phone);
            add.Parameters.AddTyped("zone_id", NpgsqlDbType.Uuid, zoneId);
            add.Parameters.AddWithValue("decision", autoApprove ? Decisions.Approved : Decisions.Pending);
            add.Parameters.AddTyped("customer_location_id", NpgsqlDbType.Uuid, customerLocationId);
            add.Parameters.AddWithValue("user_id", userId);
            await add.ExecuteNonQueryAsync(cancellationToken);
            if (!autoApprove)
            {
                waiting.Add(outlet.Name);
            }
        }

        (Guid, string, string, DateTimeOffset)? alert = null;
        if (waiting.Count > 0)
        {
            var title = isNew
                ? $"{member.BusinessName} wants to buy from you"
                : $"{member.BusinessName} wants delivery to {Names(waiting)}";
            var cities = fresh.Select(l => l.City).Where(c => c is not null).Distinct().ToList();
            var message = isNew
                ? $"New buyer request from the buyer app for {Plural(waiting.Count, "outlet")}{(cities.Count > 0 ? $" ({string.Join(", ", cities)})" : string.Empty)}. Approve it in Customers."
                : "Approve or decline the new outlets in Customers.";
            var (alertId, at) = await RaiseAlertAsync(conn, tx, orgId, requestId, BuyerOutlets.Clip(title, 255), message, cancellationToken);
            alert = (alertId, BuyerOutlets.Clip(title, 255), message, at);
        }

        return new AskOutcome(null, requestId, orgId, status, alert);
    }

    private static async Task<IResult> CancelAsync(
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
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : EndpointHelpers.NotFound("No pending request with that id.");
        }

        if (!BuyerAccess.CanChooseFarms(member.Role, member.SupplierChoice))
        {
            return BuyerAccess.NotAllowed("Only admins and outlet managers can withdraw requests.");
        }

        Guid orgId;
        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            with cancelled as (
                update public.buyer_connection_requests set status = 'cancelled'
                where id = @id and buyer_business_id = @business_id and status = 'pending'
                returning id, organization_id
            ),
            withdrawn as (
                update public.buyer_connection_request_locations rl set decision = 'withdrawn'
                from cancelled where rl.request_id = cancelled.id and rl.decision = 'pending'
            )
            select organization_id from cancelled
            """))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("business_id", member.BusinessId);
            if (await cmd.ExecuteScalarAsync(cancellationToken) is not Guid found)
            {
                return EndpointHelpers.NotFound("No pending request with that id.");
            }

            orgId = found;
        }

        await DismissAlertAsync(conn, tx, orgId, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        realtime.Publish(orgId, RequestEvent, new { requestId = id, status = Statuses.Cancelled });
        return Results.NoContent();
    }

    private static async Task<IResult> UpdateMineAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromBody] UpdateConnectionRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return OrganizationAuthorization.CallerId(user) is null ? Results.Unauthorized() : EndpointHelpers.NotFound("No farm connection with that id.");
        }

        if (member.Role is not (BuyerAccess.Roles.Admin or BuyerAccess.Roles.OutletManager))
        {
            return BuyerAccess.NotAllowed("Only admins and outlet managers can change how a farm handles your orders.");
        }

        if (request.AllowSubstitutes is { } allow)
        {
            await using var cmd = new NpgsqlCommand("""
                update public.buyer_connection_requests set allow_substitutes = @allow
                where id = @id and buyer_business_id = @business_id
                """, conn);
            cmd.Parameters.AddWithValue("allow", allow);
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("business_id", member.BusinessId);
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return EndpointHelpers.NotFound("No farm connection with that id.");
            }
        }

        var found = await LoadConnectionsAsync(conn, null, member.BusinessId, id, cancellationToken);
        return found.Count == 0 ? EndpointHelpers.NotFound("No farm connection with that id.") : Results.Ok(found[0]);
    }

    /// <summary>Stops asking a farm for an outlet, or stops its deliveries there.</summary>
    private static async Task<IResult> WithdrawOutletAsync(
        Guid id,
        Guid locationId,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        if (!BuyerAccess.CanRequestFor(member.Role, member.SupplierChoice, member.LocationIds, [locationId]))
        {
            return BuyerAccess.NotAllowed("You can only change farms for your own outlets.");
        }

        Guid orgId;
        string requestStatus;
        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            with target as (
                select rl.id, rl.customer_location_id, r.organization_id, r.status
                from public.buyer_connection_request_locations rl
                join public.buyer_connection_requests r on r.id = rl.request_id
                where rl.request_id = @id and rl.buyer_location_id = @location_id and r.buyer_business_id = @business_id
                  and rl.decision in ('pending', 'approved')
                for update of rl
            ),
            withdrawn as (
                update public.buyer_connection_request_locations rl set decision = 'withdrawn'
                from target where rl.id = target.id
            ),
            stopped as (
                update public.customer_locations l set status = 'archived'
                from target where l.id = target.customer_location_id
            )
            select organization_id, status from target
            """))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("location_id", locationId);
            cmd.Parameters.AddWithValue("business_id", member.BusinessId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return EndpointHelpers.NotFound("That outlet is not part of this connection.");
            }

            orgId = reader.GetGuid(0);
            requestStatus = reader.GetString(1);
        }

        var remaining = await OpenOutletCountAsync(conn, tx, id, cancellationToken);
        if (requestStatus == Statuses.Pending && remaining.Open == 0)
        {
            await using var cancel = EndpointHelpers.Sql(conn, tx, "update public.buyer_connection_requests set status = 'cancelled' where id = @id and buyer_business_id = @business_id");
            cancel.Parameters.AddWithValue("id", id);
            cancel.Parameters.AddWithValue("business_id", member.BusinessId);
            await cancel.ExecuteNonQueryAsync(cancellationToken);
            requestStatus = Statuses.Cancelled;
        }

        if (remaining.Pending == 0)
        {
            await DismissAlertAsync(conn, tx, orgId, id, cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        realtime.Publish(orgId, RequestEvent, new { requestId = id, status = requestStatus });
        return Results.NoContent();
    }

    private static async Task<(IResult? Error, BuyerMembership? Member)> CreateBusinessFromRequestAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        ClaimsPrincipal user,
        Guid userId,
        CreateRequest request,
        CancellationToken cancellationToken)
    {
        var businessName = EndpointHelpers.TrimOrNull(request.BusinessName);
        if (businessName is null)
        {
            return (EndpointHelpers.Invalid("businessName", "Add your business name so the farm knows who is asking."), null);
        }

        var tooLong = new (string Field, string? Value, int Max)[]
        {
            ("businessName", businessName, 150),
            ("businessType", request.BusinessType, 50),
            ("gstin", request.Gstin, 15),
            ("contactName", request.ContactName, 100),
        }.FirstOrDefault(f => EndpointHelpers.TrimOrNull(f.Value) is { } v && v.Length > f.Max);
        if (tooLong.Field is not null)
        {
            return (EndpointHelpers.Invalid(tooLong.Field, $"Keep this under {tooLong.Max} characters."), null);
        }

        var (locationError, location) = BuyerBusinessEndpoints.ValidateLocation(
            new BuyerBusinessEndpoints.LocationInput(
                request.LocationName ?? request.DeliveryCity ?? "Main",
                request.DeliveryAddress,
                request.DeliveryCity,
                null,
                request.DeliveryPostalCode ?? string.Empty,
                request.Gstin,
                request.ContactName,
                request.Phone,
                null,
                null,
                null,
                null),
            string.Empty);
        if (locationError is not null)
        {
            if (EndpointHelpers.TrimOrNull(request.DeliveryPostalCode) is not null)
            {
                return (locationError, null);
            }

            location = new BuyerLocationRow(
                Guid.Empty,
                BuyerOutlets.Clip(EndpointHelpers.TrimOrNull(request.LocationName) ?? EndpointHelpers.TrimOrNull(request.DeliveryCity) ?? "Main", 150),
                EndpointHelpers.TrimOrNull(request.DeliveryAddress) ?? string.Empty,
                EndpointHelpers.TrimOrNull(request.DeliveryCity),
                null,
                string.Empty,
                EndpointHelpers.TrimOrNull(request.Gstin)?.ToUpperInvariant(),
                EndpointHelpers.TrimOrNull(request.ContactName),
                EndpointHelpers.TrimOrNull(request.Phone),
                null,
                null,
                null,
                null);
        }

        var email = (EndpointHelpers.TrimOrNull(request.Email) ?? EndpointHelpers.TrimOrNull(user.FindFirstValue("email")))?.ToLowerInvariant();
        if (email is not null && !System.Text.RegularExpressions.Regex.IsMatch(email, "^[a-z0-9._%+-]+@[a-z0-9.-]+\\.[a-z]{2,}$"))
        {
            return (EndpointHelpers.Invalid("email", "That email address does not look right."), null);
        }

        var member = await BuyerBusinessEndpoints.InsertBusinessAsync(
            conn, tx, userId, email, businessName, EndpointHelpers.TrimOrNull(request.BusinessType),
            EndpointHelpers.TrimOrNull(request.Gstin)?.ToUpperInvariant(), EndpointHelpers.TrimOrNull(request.ContactName), [location!], cancellationToken);
        return (null, member);
    }

    private static async Task<(IResult? Error, (Guid OrgId, string Name)? Farm)> FindFarmAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string code, CancellationToken cancellationToken)
    {
        await using var farm = EndpointHelpers.Sql(conn, tx, """
            select o.id, o.name from public.buyer_connect_codes c
            join public.organizations o on o.id = c.organization_id
            where c.code = @code and o.status = 'active'
            """);
        farm.Parameters.AddWithValue("code", code);
        await using var reader = await farm.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (EndpointHelpers.NotFound("No farm uses that code. Check the code on the farm's QR, card or link."), null);
        }

        return (null, (reader.GetGuid(0), reader.GetString(1)));
    }

    /// <summary>The business's connections, each with its outlets and the terms that apply to them.</summary>
    private static async Task<List<BuyerConnectionResponse>> LoadConnectionsAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid businessId, Guid? requestId, CancellationToken cancellationToken)
    {
        var connections = new List<BuyerConnectionResponse>();
        await using (var cmd = new NpgsqlCommand($"""
            select r.id, r.organization_id, o.name, o.logo_url, r.business_name, r.status, r.decline_reason, r.created_at, r.decided_at,
                   r.allow_substitutes, case when r.status = 'approved' then o.contact_phone end, o.tagline
            from public.buyer_connection_requests r
            join public.organizations o on o.id = r.organization_id
            where r.buyer_business_id = @business_id and (@request_id::uuid is null or r.id = @request_id)
            order by r.created_at desc
            limit {MaxListed}
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("business_id", businessId);
            cmd.Parameters.AddTyped("request_id", NpgsqlDbType.Uuid, requestId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                connections.Add(new BuyerConnectionResponse(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetFieldValue<DateTimeOffset>(7),
                    reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
                    [],
                    reader.GetBoolean(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11)));
            }
        }

        if (connections.Count == 0)
        {
            return connections;
        }

        var outlets = connections.ToDictionary(c => c.Id, _ => new List<BuyerOutletResponse>());
        await using (var cmd = new NpgsqlCommand("""
            select rl.request_id, rl.id, rl.buyer_location_id, coalesce(bl.name, rl.name), rl.decision, rl.decline_reason,
                   live.zone_id is null,
                   z.name, z.delivery_days, z.cutoff_days_before, to_char(z.cutoff_time, 'HH24:MI'),
                   z.minimum_order_amount, z.delivery_fee, z.free_delivery_above, o.currency
            from public.buyer_connection_request_locations rl
            join public.buyer_connection_requests r on r.id = rl.request_id
            join public.organizations o on o.id = r.organization_id
            left join public.buyer_locations bl on bl.id = rl.buyer_location_id
            left join public.customer_locations cl on cl.id = rl.customer_location_id
            left join lateral (
                select p.zone_id from public.delivery_zone_postal_codes p
                join public.delivery_zones dz on dz.id = p.zone_id and dz.is_active
                where p.organization_id = r.organization_id
                  and p.postal_code = upper(regexp_replace(coalesce(bl.postal_code, rl.postal_code, ''), '\s', '', 'g'))
            ) live on true
            left join public.delivery_zones z on z.is_active and z.id = case
                when rl.decision = 'approved' then coalesce(cl.delivery_zone_id, live.zone_id)
                else live.zone_id end
            where rl.request_id = any(@ids) and rl.decision <> 'withdrawn'
            order by rl.created_at, coalesce(bl.name, rl.name)
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("ids", outlets.Keys.ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var terms = reader.IsDBNull(7)
                    ? null
                    : new OutletTermsResponse(
                        reader.GetString(7),
                        reader.GetFieldValue<short[]>(8),
                        reader.GetInt16(9),
                        reader.GetString(10),
                        reader.GetDecimal(11),
                        reader.GetDecimal(12),
                        reader.IsDBNull(13) ? null : reader.GetDecimal(13),
                        reader.GetString(14).Trim());
                outlets[reader.GetGuid(0)].Add(new BuyerOutletResponse(
                    reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetBoolean(6),
                    terms));
            }
        }

        return connections.Select(c => c with { Outlets = outlets[c.Id] }).ToList();
    }

    // -------------------------------------------------------------------------- farm side

    private static async Task<IResult> ListForFarmAsync(
        string? status,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var filter = string.IsNullOrWhiteSpace(status) ? Statuses.Pending : status.Trim();
        if (filter != "all" && !Statuses.All.Contains(filter))
        {
            return EndpointHelpers.Invalid(nameof(status), "Status must be pending, approved, declined, cancelled or all.");
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var rows = new List<BuyerConnectionRequestResponse>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                select r.id, r.business_name, r.business_type, r.contact_name, r.phone, r.email, r.gstin, r.location_name,
                       r.delivery_address, r.delivery_city, r.delivery_postal_code, r.note, r.status, r.customer_id, c.name,
                       r.decline_reason, r.created_at, r.decided_at, r.buyer_business_id
                from public.buyer_connection_requests r
                left join public.customers c on c.id = r.customer_id and c.organization_id = r.organization_id
                where r.organization_id = @org_id
                  and (@status::text is null
                       or r.status = @status
                       or (@status = 'pending' and r.status = 'approved' and exists (
                           select 1 from public.buyer_connection_request_locations rl
                           where rl.request_id = r.id and rl.decision = 'pending')))
                order by r.updated_at desc
                limit {MaxListed}
                """;
            cmd.Parameters.AddWithValue("org_id", orgId);
            cmd.Parameters.AddTyped("status", NpgsqlDbType.Text, filter == "all" ? null : filter);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
                rows.Add(new BuyerConnectionRequestResponse(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    Text(2),
                    Text(3),
                    Text(4),
                    Text(5),
                    Text(6),
                    Text(7),
                    Text(8),
                    Text(9),
                    Text(10),
                    Text(11),
                    reader.GetString(12),
                    reader.IsDBNull(13) ? null : reader.GetGuid(13),
                    Text(14),
                    Text(15),
                    reader.GetFieldValue<DateTimeOffset>(16),
                    reader.IsDBNull(17) ? null : reader.GetFieldValue<DateTimeOffset>(17),
                    reader.GetGuid(18),
                    []));
            }
        }

        if (rows.Count == 0)
        {
            return Results.Ok(rows);
        }

        var outlets = rows.ToDictionary(r => r.Id, _ => new List<FarmRequestOutletResponse>());
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                select rl.request_id, rl.id, rl.buyer_location_id, rl.name, rl.address, rl.city, rl.postal_code,
                       rl.contact_name, rl.phone, rl.decision, rl.decline_reason, live.zone_id, z.name, rl.customer_location_id
                from public.buyer_connection_request_locations rl
                left join lateral (
                    select p.zone_id from public.delivery_zone_postal_codes p
                    join public.delivery_zones dz on dz.id = p.zone_id and dz.is_active
                    where p.organization_id = rl.organization_id
                      and p.postal_code = upper(regexp_replace(coalesce(rl.postal_code, ''), '\s', '', 'g'))
                ) live on true
                left join public.delivery_zones z on z.id = live.zone_id
                where rl.request_id = any(@ids) and rl.decision <> 'withdrawn'
                order by rl.created_at, rl.name
                """;
            cmd.Parameters.AddWithValue("ids", outlets.Keys.ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
                outlets[reader.GetGuid(0)].Add(new FarmRequestOutletResponse(
                    reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    reader.GetString(3),
                    Text(4),
                    Text(5),
                    Text(6),
                    Text(7),
                    Text(8),
                    reader.GetString(9),
                    Text(10),
                    reader.IsDBNull(11) ? null : reader.GetGuid(11),
                    Text(12),
                    reader.IsDBNull(13) ? null : reader.GetGuid(13)));
            }
        }

        return Results.Ok(rows.Select(r => r with { Outlets = outlets[r.Id] }).ToList());
    }

    private static async Task<IResult> ApproveAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromBody] ApproveRequest? request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        var callerId = OrganizationAuthorization.CallerId(user);
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        PendingRequest? pending;
        await using (var load = EndpointHelpers.Sql(conn, tx, """
            select status, business_name, business_type, contact_name, phone, email, gstin, note, customer_id, buyer_business_id
            from public.buyer_connection_requests
            where id = @id and organization_id = @org_id
            for update
            """))
        {
            load.Parameters.AddWithValue("id", id);
            load.Parameters.AddWithValue("org_id", orgId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return EndpointHelpers.NotFound("No buyer request with that id.");
            }

            string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            pending = new PendingRequest(
                reader.GetString(0), reader.GetString(1), Text(2), Text(3), Text(4), Text(5), Text(6), Text(7),
                reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.GetGuid(9));
        }

        var waiting = await PendingOutletsAsync(conn, tx, id, cancellationToken);
        if (pending.Status is not (Statuses.Pending or Statuses.Approved) || waiting.Count == 0)
        {
            return AlreadyDecided(pending.Status);
        }

        var decisions = request?.Locations is { Count: > 0 } given
            ? given
            : waiting.Select(o => new OutletDecision(o.Id, true, null, null)).ToList();
        foreach (var decision in decisions)
        {
            if (!waiting.Any(o => o.Id == decision.Id))
            {
                return EndpointHelpers.Invalid("locations", "Decide only outlets that are waiting for you.");
            }

            if (EndpointHelpers.TrimOrNull(decision.Reason) is { Length: > 300 })
            {
                return EndpointHelpers.Invalid("locations", "Keep each reason under 300 characters.");
            }

            if (decision.Approve && decision.ZoneId is { } zoneId && !await ZoneExistsAsync(conn, tx, orgId, zoneId, cancellationToken))
            {
                return EndpointHelpers.Invalid("locations", "Pick one of your active delivery areas.");
            }
        }

        var approving = decisions.Where(d => d.Approve).ToList();
        if (approving.Count == 0)
        {
            return EndpointHelpers.Invalid("locations", "Approve at least one outlet, or decline the request.");
        }

        if (request?.GroupId is { } groupId && !await GroupExistsAsync(conn, tx, orgId, groupId, cancellationToken))
        {
            return EndpointHelpers.Invalid("groupId", "Pick one of your customer groups.");
        }

        Guid customerId;
        string customerName;
        var createdCustomer = false;
        if (request?.CustomerId is { } linkId)
        {
            if (pending.Status == Statuses.Approved && pending.CustomerId is { } current && current != linkId)
            {
                return EndpointHelpers.Invalid("customerId", "This buyer is already linked to another customer.");
            }

            await using var check = EndpointHelpers.Sql(conn, tx, """
                select name from public.customers where id = @id and organization_id = @org_id and is_active
                """);
            check.Parameters.AddWithValue("id", linkId);
            check.Parameters.AddWithValue("org_id", orgId);
            if (await check.ExecuteScalarAsync(cancellationToken) is not string name)
            {
                return EndpointHelpers.Invalid("customerId", "Pick an active customer to link this buyer to.");
            }

            customerId = linkId;
            customerName = name;
        }
        else if (pending.CustomerId is { } existing)
        {
            customerId = existing;
            await using var name = EndpointHelpers.Sql(conn, tx, "select name from public.customers where id = @id and organization_id = @org_id");
            name.Parameters.AddWithValue("id", existing);
            name.Parameters.AddWithValue("org_id", orgId);
            customerName = (string)(await name.ExecuteScalarAsync(cancellationToken))!;
        }
        else
        {
            var first = waiting.First(o => o.Id == approving[0].Id);
            try
            {
                customerId = await CreateCustomerAsync(conn, tx, orgId, pending, first, callerId, cancellationToken);
            }
            catch (PostgresException exception)
            {
                return EndpointHelpers.DatabaseProblem(exception);
            }

            customerName = pending.BusinessName;
            createdCustomer = true;
        }

        if (request?.GroupId is { } group)
        {
            await using var setGroup = EndpointHelpers.Sql(conn, tx, "update public.customers set group_id = @group_id where id = @id and organization_id = @org_id");
            setGroup.Parameters.AddWithValue("group_id", group);
            setGroup.Parameters.AddWithValue("org_id", orgId);
            setGroup.Parameters.AddWithValue("id", customerId);
            await setGroup.ExecuteNonQueryAsync(cancellationToken);
        }

        var takePrimary = createdCustomer;
        foreach (var decision in decisions)
        {
            var outlet = waiting.First(o => o.Id == decision.Id);
            if (decision.Approve)
            {
                var zoneId = decision.ZoneId ?? await BuyerAccess.MatchZoneAsync(conn, tx, orgId, outlet.Location.PostalCode, cancellationToken);
                var customerLocationId = await BuyerOutlets.AttachAsync(
                    conn, tx, orgId, customerId, outlet.Location, zoneId, "active", takePrimary, cancellationToken);
                takePrimary = false;
                await DecideOutletAsync(conn, tx, orgId, outlet.Id, Decisions.Approved, null, customerLocationId, callerId, cancellationToken);
            }
            else
            {
                await DecideOutletAsync(conn, tx, orgId, outlet.Id, Decisions.Declined, EndpointHelpers.TrimOrNull(decision.Reason), outlet.CustomerLocationId, callerId, cancellationToken);
                if (outlet.CustomerLocationId is { } stale)
                {
                    await SetCustomerLocationStatusAsync(conn, tx, orgId, stale, "declined", EndpointHelpers.TrimOrNull(decision.Reason), cancellationToken);
                }
            }
        }

        if (pending.Status == Statuses.Pending)
        {
            await using var update = EndpointHelpers.Sql(conn, tx, """
                update public.buyer_connection_requests
                set status = 'approved', customer_id = @customer_id, decided_by = @decided_by, decided_at = now()
                where id = @id
                """);
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("customer_id", customerId);
            update.Parameters.AddTyped("decided_by", NpgsqlDbType.Uuid, callerId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        else if (request?.CustomerId is not null && pending.CustomerId is null)
        {
            await using var relink = EndpointHelpers.Sql(conn, tx, "update public.buyer_connection_requests set customer_id = @customer_id where id = @id and organization_id = @org_id");
            relink.Parameters.AddWithValue("id", id);
            relink.Parameters.AddWithValue("org_id", orgId);
            relink.Parameters.AddWithValue("customer_id", customerId);
            await relink.ExecuteNonQueryAsync(cancellationToken);
        }

        if ((await OpenOutletCountAsync(conn, tx, id, cancellationToken)).Pending == 0)
        {
            await DismissAlertAsync(conn, tx, orgId, id, cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        realtime.Publish(orgId, RequestEvent, new { requestId = id, status = Statuses.Approved, customerId });
        return Results.Ok(new { status = Statuses.Approved, customerId, customerName });
    }

    private static async Task<IResult> DeclineAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromBody] DeclineRequest? request,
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
        var callerId = OrganizationAuthorization.CallerId(user);
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        string status;
        await using (var load = EndpointHelpers.Sql(conn, tx, """
            select status from public.buyer_connection_requests where id = @id and organization_id = @org_id for update
            """))
        {
            load.Parameters.AddWithValue("id", id);
            load.Parameters.AddWithValue("org_id", orgId);
            if (await load.ExecuteScalarAsync(cancellationToken) is not string found)
            {
                return EndpointHelpers.NotFound("No buyer request with that id.");
            }

            status = found;
        }

        var waiting = await PendingOutletsAsync(conn, tx, id, cancellationToken);
        if (status is not (Statuses.Pending or Statuses.Approved) || (status == Statuses.Approved && waiting.Count == 0))
        {
            return AlreadyDecided(status);
        }

        foreach (var outlet in waiting)
        {
            await DecideOutletAsync(conn, tx, orgId, outlet.Id, Decisions.Declined, reason, outlet.CustomerLocationId, callerId, cancellationToken);
            if (outlet.CustomerLocationId is { } stale)
            {
                await SetCustomerLocationStatusAsync(conn, tx, orgId, stale, "declined", reason, cancellationToken);
            }
        }

        if (status == Statuses.Pending)
        {
            await using var cmd = EndpointHelpers.Sql(conn, tx, """
                update public.buyer_connection_requests
                set status = 'declined', decline_reason = @reason, decided_by = @decided_by, decided_at = now()
                where id = @id
                """);
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddTyped("reason", NpgsqlDbType.Text, reason);
            cmd.Parameters.AddTyped("decided_by", NpgsqlDbType.Uuid, callerId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await DismissAlertAsync(conn, tx, orgId, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        var result = status == Statuses.Pending ? Statuses.Declined : Statuses.Approved;
        realtime.Publish(orgId, RequestEvent, new { requestId = id, status = result });
        return Results.Ok(new { status = result });
    }

    // ---------------------------------------------------------------------------- helpers

    private sealed record WaitingOutlet(Guid Id, BuyerLocationRow Location, Guid? CustomerLocationId);

    private static async Task<List<WaitingOutlet>> PendingOutletsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid requestId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, $"""
            select rl.id, rl.customer_location_id,
                   coalesce(bl.id, rl.id), coalesce(bl.name, rl.name), coalesce(bl.address, rl.address, ''), coalesce(bl.city, rl.city),
                   bl.state_province, coalesce(bl.postal_code, rl.postal_code, ''), bl.gstin, coalesce(bl.contact_name, rl.contact_name),
                   coalesce(bl.phone, rl.phone), bl.receiving_hours, bl.instructions, bl.approval_threshold, bl.delivery_pin
            from public.buyer_connection_request_locations rl
            left join public.buyer_locations bl on bl.id = rl.buyer_location_id
            where rl.request_id = @id and rl.decision = 'pending'
            order by rl.created_at
            for update of rl
            """);
        cmd.Parameters.AddWithValue("id", requestId);
        var rows = new List<WaitingOutlet>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new WaitingOutlet(reader.GetGuid(0), BuyerOutlets.Read(reader, 2), reader.IsDBNull(1) ? null : reader.GetGuid(1)));
        }

        return rows;
    }

    private static async Task<(long Open, long Pending)> OpenOutletCountAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid requestId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select count(*) filter (where decision in ('pending', 'approved')), count(*) filter (where decision = 'pending')
            from public.buyer_connection_request_locations where request_id = @id
            """);
        cmd.Parameters.AddWithValue("id", requestId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task DecideOutletAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid id, string decision, string? reason, Guid? customerLocationId, Guid? callerId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_connection_request_locations
            set decision = @decision, decline_reason = @reason, customer_location_id = @customer_location_id,
                decided_by = @decided_by, decided_at = now()
            where id = @id and organization_id = @org_id
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("decision", decision);
        cmd.Parameters.AddTyped("reason", NpgsqlDbType.Text, reason);
        cmd.Parameters.AddTyped("customer_location_id", NpgsqlDbType.Uuid, customerLocationId);
        cmd.Parameters.AddTyped("decided_by", NpgsqlDbType.Uuid, callerId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SetCustomerLocationStatusAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid id, string status, string? reason, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, "update public.customer_locations set status = @status, decline_reason = @reason where id = @id and organization_id = @org_id");
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddTyped("reason", NpgsqlDbType.Text, reason);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> ZoneExistsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid zoneId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, "select 1 from public.delivery_zones where id = @id and organization_id = @org_id and is_active");
        cmd.Parameters.AddWithValue("id", zoneId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<bool> GroupExistsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid groupId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, "select 1 from public.customer_groups where id = @id and organization_id = @org_id");
        cmd.Parameters.AddWithValue("id", groupId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<Guid> CreateCustomerAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orgId,
        PendingRequest request,
        WaitingOutlet first,
        Guid? callerId,
        CancellationToken cancellationToken)
    {
        var notes = request.Note is { } note
            ? $"Joined through the buyer app. Their note: {note}"
            : "Joined through the buyer app.";
        var location = first.Location;
        if (!string.Equals(location.Name, request.BusinessName, StringComparison.OrdinalIgnoreCase))
        {
            notes = $"{notes}\nLocation: {location.Name}";
        }

        await using var insert = EndpointHelpers.Sql(conn, tx, """
            insert into public.customers
                (organization_id, name, customer_type, company_name, contact_name, email, phone, currency, tax_identifier,
                 delivery_address_line1, delivery_city, delivery_postal_code, delivery_country, notes, updated_by_user_id)
            select o.id, @name, @customer_type::public.customer_type, @name, @contact_name, @email, @phone, o.currency, @tax_identifier,
                   @address, @city, @postal_code,
                   coalesce((select upper(f.country) from public.facilities f
                             where f.organization_id = o.id and f.is_active and f.country ~* '^[a-z]{2}$'
                             order by f.is_primary desc, f.created_at limit 1), 'IN'),
                   @notes, @updated_by
            from public.organizations o
            where o.id = @org_id
            returning id
            """);
        insert.Parameters.AddWithValue("org_id", orgId);
        insert.Parameters.AddWithValue("name", BuyerOutlets.Clip(request.BusinessName, 150));
        insert.Parameters.AddWithValue("customer_type", CustomerTypeFor(request.BusinessType));
        insert.Parameters.AddTyped("contact_name", NpgsqlDbType.Varchar, request.ContactName ?? location.ContactName);
        insert.Parameters.AddTyped("email", NpgsqlDbType.Varchar, request.Email);
        insert.Parameters.AddTyped("phone", NpgsqlDbType.Varchar, request.Phone ?? location.Phone);
        insert.Parameters.AddTyped("tax_identifier", NpgsqlDbType.Varchar, request.Gstin ?? location.Gstin);
        insert.Parameters.AddWithValue("address", location.Address);
        insert.Parameters.AddWithValue("city", location.City ?? string.Empty);
        insert.Parameters.AddWithValue("postal_code", location.PostalCode);
        insert.Parameters.AddWithValue("notes", notes);
        insert.Parameters.AddTyped("updated_by", NpgsqlDbType.Uuid, callerId);
        return (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>The buyer app's business types (Restaurant, Café, Hotel, Retail or grocery…) mapped to the farm's customer types.</summary>
    public static string CustomerTypeFor(string? businessType)
    {
        var type = businessType?.Trim().ToLowerInvariant() ?? string.Empty;
        if (type.Contains("retail") || type.Contains("grocery") || type.Contains("shop") || type.Contains("store"))
        {
            return "grocery_retail";
        }

        if (type.Contains("cater") || type.Contains("hotel") || type.Contains("institution"))
        {
            return "caterer_institutional";
        }

        if (type.Contains("distribut") || type.Contains("wholesale"))
        {
            return "distributor_wholesale";
        }

        return "restaurant";
    }

    /// <summary>"Banjara Hills", "Banjara Hills and Kokapet", "Banjara Hills, Kokapet and 2 more".</summary>
    public static string Names(IReadOnlyList<string> names) => names.Count switch
    {
        0 => string.Empty,
        1 => names[0],
        2 => $"{names[0]} and {names[1]}",
        3 => $"{names[0]}, {names[1]} and {names[2]}",
        _ => $"{names[0]}, {names[1]} and {names.Count - 2} more",
    };

    private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    public static async Task<(Guid Id, DateTimeOffset At)> RaiseAlertAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid requestId, string title, string message, CancellationToken cancellationToken)
    {
        await using var alert = EndpointHelpers.Sql(conn, tx, """
            with alert as (
                insert into public.system_alerts (organization_id, alert_type, severity, title, message, entity_type, entity_id)
                values (@org_id, @alert_type, 'info', @title, @message, @alert_type, @id)
                on conflict (organization_id, entity_id, alert_type) do update
                set title = excluded.title, message = excluded.message, is_dismissed = false, is_read = false, created_at = now()
                returning id, created_at
            ),
            unread as (
                delete from public.system_alert_reads r using alert where r.alert_id = alert.id
            )
            select id, created_at from alert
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

    public static void PublishAlert(IRealtimeEventService realtime, Guid orgId, Guid alertId, Guid requestId, string title, string message, DateTimeOffset at)
    {
        realtime.Publish(orgId, AlertCreatedEvent.EventType, AlertCreatedEvent.Create(
            alertId, null, AlertType, "info", title, message, AlertType, requestId, at));
        realtime.Publish(orgId, RequestEvent, new { requestId, status = Statuses.Pending });
    }

    public static async Task DismissAlertAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid requestId, CancellationToken cancellationToken)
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

    private static IResult AlreadyDecided(string status) => Results.Problem(
        status switch
        {
            Statuses.Approved => "This buyer was already approved.",
            Statuses.Declined => "This request was already declined.",
            _ => "The buyer cancelled this request.",
        },
        statusCode: StatusCodes.Status409Conflict,
        title: "Already decided");

    private sealed record PendingRequest(
        string Status,
        string BusinessName,
        string? BusinessType,
        string? ContactName,
        string? Phone,
        string? Email,
        string? Gstin,
        string? Note,
        Guid? CustomerId,
        Guid BusinessId);
}

/// <summary>A buyer's own view of one farm: where the request stands and which outlets it serves.</summary>
/// <param name="AllowSubstitutes">Whether new orders to this farm start with substitutes allowed.</param>
/// <param name="FarmPhone">The farm's contact phone, shared once it has approved the buyer.</param>
/// <param name="FarmTagline">The short line the farm shows under its name.</param>
public sealed record BuyerConnectionResponse(
    Guid Id,
    Guid FarmId,
    string FarmName,
    string? FarmLogoUrl,
    string BusinessName,
    string Status,
    string? DeclineReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt,
    IReadOnlyList<BuyerOutletResponse> Outlets,
    bool AllowSubstitutes = true,
    string? FarmPhone = null,
    string? FarmTagline = null);

/// <param name="OutsideArea">The outlet's pincode is in none of the farm's delivery areas.</param>
public sealed record BuyerOutletResponse(
    Guid Id,
    Guid? LocationId,
    string Name,
    string Decision,
    string? DeclineReason,
    bool OutsideArea,
    OutletTermsResponse? Terms);

/// <param name="DeliveryDays">0 (Sunday) to 6.</param>
/// <param name="CutoffTime">Local farm time, HH:mm.</param>
public sealed record OutletTermsResponse(
    string AreaName,
    short[] DeliveryDays,
    short CutoffDaysBefore,
    string CutoffTime,
    decimal MinimumOrder,
    decimal DeliveryFee,
    decimal? FreeDeliveryAbove,
    string Currency);

public sealed record BuyerConnectionRequestResponse(
    Guid Id,
    string BusinessName,
    string? BusinessType,
    string? ContactName,
    string? Phone,
    string? Email,
    string? Gstin,
    string? LocationName,
    string? DeliveryAddress,
    string? DeliveryCity,
    string? DeliveryPostalCode,
    string? Note,
    string Status,
    Guid? CustomerId,
    string? CustomerName,
    string? DeclineReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt,
    Guid BuyerBusinessId,
    IReadOnlyList<FarmRequestOutletResponse> Outlets);

/// <param name="ZoneId">The delivery area the outlet's pincode falls in now, if any.</param>
public sealed record FarmRequestOutletResponse(
    Guid Id,
    Guid? BuyerLocationId,
    string Name,
    string? Address,
    string? City,
    string? PostalCode,
    string? ContactName,
    string? Phone,
    string Decision,
    string? DeclineReason,
    Guid? ZoneId,
    string? ZoneName,
    Guid? CustomerLocationId);
