using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Tatsoi buyers asking to buy from a farm, and the farm's answer. Buyers are signed-in
/// users with no farm membership: their routes under /api/v1/buyer are scoped to the
/// verified sub claim, not a tenant. The farm approves by creating a customer from the
/// request or linking an existing one, or declines; approving is what lets the buyer order.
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

    public sealed record CreateRequest(
        string? Code,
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

    /// <param name="CustomerId">Link this existing customer; leave empty to create one from the request.</param>
    public sealed record ApproveRequest(Guid? CustomerId);

    public sealed record DeclineRequest(string? Reason);

    public static IEndpointRouteBuilder MapBuyerRequestEndpoints(this IEndpointRouteBuilder app)
    {
        var buyer = app.MapGroup("/api/v1/buyer/connections").RequireAuthorization();

        buyer.MapGet("/", ListMineAsync).WithName("ListMyFarmConnections");
        buyer.MapPost("/", CreateAsync).WithName("RequestFarmConnection");
        buyer.MapDelete("/{id:guid}", CancelAsync).WithName("CancelFarmConnectionRequest");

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

    private static async Task<IResult> ListMineAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            select r.id, r.organization_id, o.name, o.logo_url, r.business_name, r.status, r.decline_reason, r.created_at, r.decided_at
            from public.buyer_connection_requests r
            join public.organizations o on o.id = r.organization_id
            where r.buyer_user_id = @user_id
            order by r.created_at desc
            limit {MaxListed}
            """;
        cmd.Parameters.AddWithValue("user_id", userId);
        var rows = new List<BuyerConnectionResponse>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new BuyerConnectionResponse(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetFieldValue<DateTimeOffset>(7),
                reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8)));
        }

        return Results.Ok(rows);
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

        var (error, validated) = Validate(request, user);
        if (error is not null)
        {
            return error;
        }

        var details = validated!;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        Guid orgId;
        string farmName;
        await using (var farm = EndpointHelpers.Sql(conn, tx, """
            select o.id, o.name from public.buyer_connect_codes c
            join public.organizations o on o.id = c.organization_id
            where c.code = @code and o.status = 'active'
            """))
        {
            farm.Parameters.AddWithValue("code", code);
            await using var reader = await farm.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return EndpointHelpers.NotFound("No farm uses that code. Check the code on the farm's QR, card or link.");
            }

            orgId = reader.GetGuid(0);
            farmName = reader.GetString(1);
        }

        await using (var existing = EndpointHelpers.Sql(conn, tx, """
            select status from public.buyer_connection_requests
            where organization_id = @org_id and buyer_user_id = @user_id and status in ('pending', 'approved')
            """))
        {
            existing.Parameters.AddWithValue("org_id", orgId);
            existing.Parameters.AddWithValue("user_id", userId);
            if (await existing.ExecuteScalarAsync(cancellationToken) is string status)
            {
                return Results.Problem(
                    status == Statuses.Approved
                        ? $"You already buy from {farmName}."
                        : $"Your request to {farmName} is waiting for approval.",
                    statusCode: StatusCodes.Status409Conflict,
                    title: status == Statuses.Approved ? "Already connected" : "Request already sent");
            }
        }

        Guid id;
        DateTimeOffset createdAt;
        try
        {
            await using var insert = EndpointHelpers.Sql(conn, tx, """
                insert into public.buyer_connection_requests
                    (organization_id, buyer_user_id, business_name, business_type, contact_name, phone, email, gstin,
                     location_name, delivery_address, delivery_city, delivery_postal_code, note)
                values (@org_id, @user_id, @business_name, @business_type, @contact_name, @phone, @email, @gstin,
                        @location_name, @delivery_address, @delivery_city, @delivery_postal_code, @note)
                returning id, created_at
                """);
            insert.Parameters.AddWithValue("org_id", orgId);
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("business_name", details.BusinessName);
            insert.Parameters.AddTyped("business_type", NpgsqlDbType.Varchar, details.BusinessType);
            insert.Parameters.AddTyped("contact_name", NpgsqlDbType.Varchar, details.ContactName);
            insert.Parameters.AddTyped("phone", NpgsqlDbType.Varchar, details.Phone);
            insert.Parameters.AddTyped("email", NpgsqlDbType.Varchar, details.Email);
            insert.Parameters.AddTyped("gstin", NpgsqlDbType.Varchar, details.Gstin);
            insert.Parameters.AddTyped("location_name", NpgsqlDbType.Varchar, details.LocationName);
            insert.Parameters.AddTyped("delivery_address", NpgsqlDbType.Varchar, details.DeliveryAddress);
            insert.Parameters.AddTyped("delivery_city", NpgsqlDbType.Varchar, details.DeliveryCity);
            insert.Parameters.AddTyped("delivery_postal_code", NpgsqlDbType.Varchar, details.DeliveryPostalCode);
            insert.Parameters.AddTyped("note", NpgsqlDbType.Text, details.Note);
            await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            id = reader.GetGuid(0);
            createdAt = reader.GetFieldValue<DateTimeOffset>(1);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Problem(
                $"Your request to {farmName} is waiting for approval.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Request already sent");
        }

        var title = $"{details.BusinessName} wants to buy from you";
        var message = details.DeliveryCity is { } city
            ? $"New buyer request from Tatsoi ({city}). Approve it in Customers."
            : "New buyer request from Tatsoi. Approve it in Customers.";
        Guid alertId;
        await using (var alert = EndpointHelpers.Sql(conn, tx, """
            insert into public.system_alerts (organization_id, alert_type, severity, title, message, entity_type, entity_id)
            values (@org_id, @alert_type, 'info', @title, @message, @alert_type, @id)
            returning id
            """))
        {
            alert.Parameters.AddWithValue("org_id", orgId);
            alert.Parameters.AddWithValue("alert_type", AlertType);
            alert.Parameters.AddWithValue("title", Clip(title, 255));
            alert.Parameters.AddWithValue("message", message);
            alert.Parameters.AddWithValue("id", id);
            alertId = (Guid)(await alert.ExecuteScalarAsync(cancellationToken))!;
        }

        await tx.CommitAsync(cancellationToken);

        realtime.Publish(orgId, AlertCreatedEvent.EventType, AlertCreatedEvent.Create(
            alertId, null, AlertType, "info", Clip(title, 255), message, AlertType, id, createdAt));
        realtime.Publish(orgId, RequestEvent, new { requestId = id, status = Statuses.Pending });

        return Results.Created(
            $"/api/v1/buyer/connections/{id}",
            new BuyerConnectionResponse(id, orgId, farmName, null, details.BusinessName, Statuses.Pending, null, createdAt, null));
    }

    private static async Task<IResult> CancelAsync(
        Guid id,
        ClaimsPrincipal user,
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
        Guid orgId;
        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_connection_requests set status = 'cancelled'
            where id = @id and buyer_user_id = @user_id and status = 'pending'
            returning organization_id
            """))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("user_id", userId);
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

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            select r.id, r.business_name, r.business_type, r.contact_name, r.phone, r.email, r.gstin, r.location_name,
                   r.delivery_address, r.delivery_city, r.delivery_postal_code, r.note, r.status, r.customer_id, c.name,
                   r.decline_reason, r.created_at, r.decided_at
            from public.buyer_connection_requests r
            left join public.customers c on c.id = r.customer_id and c.organization_id = r.organization_id
            where r.organization_id = @org_id and (@status::text is null or r.status = @status)
            order by r.created_at desc
            limit {MaxListed}
            """;
        cmd.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
        cmd.Parameters.AddTyped("status", NpgsqlDbType.Text, filter == "all" ? null : filter);
        var rows = new List<BuyerConnectionRequestResponse>();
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
                reader.IsDBNull(17) ? null : reader.GetFieldValue<DateTimeOffset>(17)));
        }

        return Results.Ok(rows);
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
            select status, business_name, business_type, contact_name, phone, email, gstin,
                   location_name, delivery_address, delivery_city, delivery_postal_code, note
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
                reader.GetString(0), reader.GetString(1), Text(2), Text(3), Text(4), Text(5), Text(6),
                Text(7), Text(8), Text(9), Text(10), Text(11));
        }

        if (pending.Status != Statuses.Pending)
        {
            return AlreadyDecided(pending.Status);
        }

        Guid customerId;
        string customerName;
        if (request?.CustomerId is { } linkId)
        {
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
        else
        {
            try
            {
                customerId = await CreateCustomerAsync(conn, tx, orgId, pending, callerId, cancellationToken);
                customerName = pending.BusinessName;
            }
            catch (PostgresException exception)
            {
                return EndpointHelpers.DatabaseProblem(exception);
            }
        }

        await using (var update = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_connection_requests
            set status = 'approved', customer_id = @customer_id, decided_by = @decided_by, decided_at = now()
            where id = @id
            """))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("customer_id", customerId);
            update.Parameters.AddTyped("decided_by", NpgsqlDbType.Uuid, callerId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await DismissAlertAsync(conn, tx, orgId, id, cancellationToken);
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
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            with target as (
                select id, status from public.buyer_connection_requests
                where id = @id and organization_id = @org_id
                for update
            ),
            changed as (
                update public.buyer_connection_requests r
                set status = 'declined', decline_reason = @reason, decided_by = @decided_by, decided_at = now()
                from target
                where r.id = target.id and target.status = 'pending'
                returning r.id
            )
            select (select status from target), exists (select 1 from changed)
            """))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("org_id", orgId);
            cmd.Parameters.AddTyped("reason", NpgsqlDbType.Text, reason);
            cmd.Parameters.AddTyped("decided_by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.IsDBNull(0))
            {
                return EndpointHelpers.NotFound("No buyer request with that id.");
            }

            if (!reader.GetBoolean(1))
            {
                return AlreadyDecided(reader.GetString(0));
            }
        }

        await DismissAlertAsync(conn, tx, orgId, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        realtime.Publish(orgId, RequestEvent, new { requestId = id, status = Statuses.Declined });
        return Results.Ok(new { status = Statuses.Declined });
    }

    private static async Task<Guid> CreateCustomerAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orgId,
        PendingRequest request,
        Guid? callerId,
        CancellationToken cancellationToken)
    {
        var notes = request.Note is { } note
            ? $"Joined through Tatsoi. Their note: {note}"
            : "Joined through Tatsoi.";
        if (request.LocationName is { } location && !string.Equals(location, request.BusinessName, StringComparison.OrdinalIgnoreCase))
        {
            notes = $"{notes}\nLocation: {location}";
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
        insert.Parameters.AddWithValue("name", Clip(request.BusinessName, 150));
        insert.Parameters.AddWithValue("customer_type", CustomerTypeFor(request.BusinessType));
        insert.Parameters.AddTyped("contact_name", NpgsqlDbType.Varchar, request.ContactName);
        insert.Parameters.AddTyped("email", NpgsqlDbType.Varchar, request.Email);
        insert.Parameters.AddTyped("phone", NpgsqlDbType.Varchar, request.Phone);
        insert.Parameters.AddTyped("tax_identifier", NpgsqlDbType.Varchar, request.Gstin);
        insert.Parameters.AddWithValue("address", request.DeliveryAddress ?? string.Empty);
        insert.Parameters.AddWithValue("city", request.DeliveryCity ?? string.Empty);
        insert.Parameters.AddWithValue("postal_code", request.DeliveryPostalCode ?? string.Empty);
        insert.Parameters.AddWithValue("notes", notes);
        insert.Parameters.AddTyped("updated_by", NpgsqlDbType.Uuid, callerId);
        return (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Tatsoi's business types (Restaurant, Café, Hotel, Retail or grocery…) mapped to the farm's customer types.</summary>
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

    private static IResult AlreadyDecided(string status) => Results.Problem(
        status switch
        {
            Statuses.Approved => "This buyer was already approved.",
            Statuses.Declined => "This request was already declined.",
            _ => "The buyer cancelled this request.",
        },
        statusCode: StatusCodes.Status409Conflict,
        title: "Already decided");

    private static (IResult? Error, RequestDetails? Details) Validate(CreateRequest request, ClaimsPrincipal user)
    {
        var businessName = EndpointHelpers.TrimOrNull(request.BusinessName);
        if (businessName is null)
        {
            return (EndpointHelpers.Invalid("businessName", "Add your business name so the farm knows who is asking."), null);
        }

        var email = (EndpointHelpers.TrimOrNull(request.Email) ?? EndpointHelpers.TrimOrNull(user.FindFirstValue("email")))?.ToLowerInvariant();
        if (email is not null && !System.Text.RegularExpressions.Regex.IsMatch(email, "^[a-z0-9._%+-]+@[a-z0-9.-]+\\.[a-z]{2,}$"))
        {
            return (EndpointHelpers.Invalid("email", "That email address does not look right."), null);
        }

        var note = EndpointHelpers.TrimOrNull(request.Note);
        if (note is { Length: > 500 })
        {
            return (EndpointHelpers.Invalid("note", "Keep the note under 500 characters."), null);
        }

        var fields = new (string Field, string? Value, int Max)[]
        {
            ("businessName", businessName, 150),
            ("businessType", request.BusinessType, 50),
            ("contactName", request.ContactName, 100),
            ("phone", request.Phone, 50),
            ("gstin", request.Gstin, 15),
            ("locationName", request.LocationName, 150),
            ("deliveryAddress", request.DeliveryAddress, 255),
            ("deliveryCity", request.DeliveryCity, 100),
            ("deliveryPostalCode", request.DeliveryPostalCode, 20),
        };
        foreach (var (field, value, max) in fields)
        {
            if (EndpointHelpers.TrimOrNull(value) is { } trimmed && trimmed.Length > max)
            {
                return (EndpointHelpers.Invalid(field, $"Keep this under {max} characters."), null);
            }
        }

        return (null, new RequestDetails(
            businessName,
            EndpointHelpers.TrimOrNull(request.BusinessType),
            EndpointHelpers.TrimOrNull(request.ContactName),
            EndpointHelpers.TrimOrNull(request.Phone),
            email,
            EndpointHelpers.TrimOrNull(request.Gstin)?.ToUpperInvariant(),
            EndpointHelpers.TrimOrNull(request.LocationName),
            EndpointHelpers.TrimOrNull(request.DeliveryAddress),
            EndpointHelpers.TrimOrNull(request.DeliveryCity),
            EndpointHelpers.TrimOrNull(request.DeliveryPostalCode),
            note));
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];

    private sealed record RequestDetails(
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
        string? Note);

    private sealed record PendingRequest(
        string Status,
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
        string? Note);
}

/// <summary>A buyer's own view of one request: which farm, and where it stands.</summary>
public sealed record BuyerConnectionResponse(
    Guid Id,
    Guid FarmId,
    string FarmName,
    string? FarmLogoUrl,
    string BusinessName,
    string Status,
    string? DeclineReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt);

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
    DateTimeOffset? DecidedAt);
