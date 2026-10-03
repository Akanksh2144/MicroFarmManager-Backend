using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// A Tatsoi buyer's business, outlets and team, shared by everyone who signs in to it. Routes
/// sit under /api/v1/buyer, scoped to the verified sub claim rather than a farm tenant.
/// </summary>
public static partial class BuyerBusinessEndpoints
{
    public sealed record LocationInput(
        string? Name,
        string? Address,
        string? City,
        string? StateProvince,
        string? PostalCode,
        string? Gstin,
        string? ContactName,
        string? Phone,
        string? ReceivingHours,
        string? Instructions,
        decimal? ApprovalThreshold,
        string? DeliveryPin);

    public sealed record CreateBusinessRequest(string? Name, string? BusinessType, string? Gstin, string? YourName, List<LocationInput>? Locations);

    public sealed record UpdateBusinessRequest(string? Name, string? BusinessType, string? Gstin, string? SupplierChoice);

    public sealed record InviteRequest(string? Email, string? Name, string? Role, List<Guid>? LocationIds);

    public sealed record UpdateMemberRequest(string? Name, string? Role, List<Guid>? LocationIds);

    public static IEndpointRouteBuilder MapBuyerBusinessEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/buyer/business").RequireAuthorization();
        group.MapGet("/", GetAsync).WithName("GetBuyerBusiness");
        group.MapPost("/", CreateAsync).WithName("CreateBuyerBusiness");
        group.MapPatch("/", UpdateAsync).WithName("UpdateBuyerBusiness");
        group.MapPost("/locations", AddLocationAsync).WithName("AddBuyerLocation");
        group.MapPatch("/locations/{id:guid}", UpdateLocationAsync).WithName("UpdateBuyerLocation");
        group.MapDelete("/locations/{id:guid}", ArchiveLocationAsync).WithName("ArchiveBuyerLocation");
        group.MapPost("/members", InviteAsync).WithName("InviteBuyerMember");
        group.MapPatch("/members/{id:guid}", UpdateMemberAsync).WithName("UpdateBuyerMember");
        group.MapDelete("/members/{id:guid}", RemoveMemberAsync).WithName("RemoveBuyerMember");
        return app;
    }

    private static async Task<IResult> GetAsync(ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, null, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        return Results.Ok(await LoadBusinessAsync(conn, null, member, cancellationToken));
    }

    private static async Task<IResult> CreateAsync(
        ClaimsPrincipal user,
        [FromBody] CreateBusinessRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        var name = EndpointHelpers.TrimOrNull(request.Name);
        if (name is null)
        {
            return EndpointHelpers.Invalid("name", "Add your business name.");
        }

        if (request.Locations is not { Count: > 0 } inputs)
        {
            return EndpointHelpers.Invalid("locations", "Add at least one outlet so farms know where to deliver.");
        }

        if (inputs.Count > 200)
        {
            return EndpointHelpers.Invalid("locations", "Add up to 200 outlets at a time.");
        }

        var fieldError = Check(("name", name, 150), ("businessType", request.BusinessType, 50), ("gstin", request.Gstin, 15), ("yourName", request.YourName, 100));
        if (fieldError is not null)
        {
            return fieldError;
        }

        var locations = new List<BuyerLocationRow>();
        for (var i = 0; i < inputs.Count; i++)
        {
            var (error, location) = ValidateLocation(inputs[i], $"locations[{i}].");
            if (error is not null)
            {
                return error;
            }

            locations.Add(location!);
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not null)
        {
            return Results.Problem("You already belong to a business on Tatsoi.", statusCode: StatusCodes.Status409Conflict, title: "Business exists");
        }

        var email = EndpointHelpers.TrimOrNull(user.FindFirstValue("email"))?.ToLowerInvariant();
        var member = await InsertBusinessAsync(
            conn, tx, userId, email, name, EndpointHelpers.TrimOrNull(request.BusinessType), EndpointHelpers.TrimOrNull(request.Gstin)?.ToUpperInvariant(),
            EndpointHelpers.TrimOrNull(request.YourName), locations, cancellationToken);
        var business = await LoadBusinessAsync(conn, tx, member, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Results.Created("/api/v1/buyer/business", business);
    }

    /// <summary>Creates a business with its outlets and makes the caller its admin.</summary>
    public static async Task<BuyerMembership> InsertBusinessAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid userId,
        string? email,
        string name,
        string? businessType,
        string? gstin,
        string? yourName,
        IReadOnlyList<BuyerLocationRow> locations,
        CancellationToken cancellationToken)
    {
        Guid businessId;
        await using (var business = EndpointHelpers.Sql(conn, tx, """
            insert into public.buyer_businesses (name, business_type, gstin, created_by)
            values (@name, @type, @gstin, @user_id)
            returning id
            """))
        {
            business.Parameters.AddWithValue("name", name);
            business.Parameters.AddText("type", businessType);
            business.Parameters.AddText("gstin", gstin);
            business.Parameters.AddWithValue("user_id", userId);
            businessId = (Guid)(await business.ExecuteScalarAsync(cancellationToken))!;
        }

        foreach (var location in locations)
        {
            await InsertLocationAsync(conn, tx, businessId, location, cancellationToken);
        }

        Guid memberId;
        await using (var admin = EndpointHelpers.Sql(conn, tx, """
            insert into public.buyer_business_members (business_id, user_id, invited_email, name, role, status)
            values (@business_id, @user_id, @email, @name, 'admin', 'active')
            returning id
            """))
        {
            admin.Parameters.AddWithValue("business_id", businessId);
            admin.Parameters.AddWithValue("user_id", userId);
            admin.Parameters.AddText("email", email);
            admin.Parameters.AddText("name", yourName);
            memberId = (Guid)(await admin.ExecuteScalarAsync(cancellationToken))!;
        }

        return new BuyerMembership(memberId, businessId, name, BuyerAccess.Roles.Admin, [], BuyerAccess.SupplierChoices.Hq);
    }

    private static async Task<IResult> UpdateAsync(
        ClaimsPrincipal user,
        [FromBody] UpdateBusinessRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var fieldError = Check(("name", request.Name, 150), ("businessType", request.BusinessType, 50), ("gstin", request.Gstin, 15));
        if (fieldError is not null)
        {
            return fieldError;
        }

        if (request.Name is not null && EndpointHelpers.TrimOrNull(request.Name) is null)
        {
            return EndpointHelpers.Invalid("name", "Add your business name.");
        }

        if (request.SupplierChoice is { } choice && !BuyerAccess.SupplierChoices.All.Contains(choice))
        {
            return EndpointHelpers.Invalid("supplierChoice", "Choose hq or outlets.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        if (!member.IsAdmin)
        {
            return BuyerAccess.NotAllowed("Only admins can change the business.");
        }

        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_businesses
            set name = coalesce(@name, name),
                business_type = case when @type_set then @type else business_type end,
                gstin = case when @gstin_set then @gstin else gstin end,
                supplier_choice = coalesce(@supplier_choice, supplier_choice)
            where id = @id
            """))
        {
            cmd.Parameters.AddWithValue("id", member.BusinessId);
            cmd.Parameters.AddText("name", EndpointHelpers.TrimOrNull(request.Name));
            cmd.Parameters.AddWithValue("type_set", request.BusinessType is not null);
            cmd.Parameters.AddText("type", EndpointHelpers.TrimOrNull(request.BusinessType));
            cmd.Parameters.AddWithValue("gstin_set", request.Gstin is not null);
            cmd.Parameters.AddText("gstin", EndpointHelpers.TrimOrNull(request.Gstin)?.ToUpperInvariant());
            cmd.Parameters.AddText("supplier_choice", request.SupplierChoice);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var reloaded = await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken);
        var business = await LoadBusinessAsync(conn, tx, reloaded!, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Results.Ok(business);
    }

    private static async Task<IResult> AddLocationAsync(
        ClaimsPrincipal user,
        [FromBody] LocationInput request,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var (error, location) = ValidateLocation(request, string.Empty);
        if (error is not null)
        {
            return error;
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        if (!member.IsAdmin)
        {
            return BuyerAccess.NotAllowed("Only admins can add outlets.");
        }

        var id = await InsertLocationAsync(conn, tx, member.BusinessId, location!, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Results.Created($"/api/v1/buyer/business/locations/{id}", location! with { Id = id });
    }

    private static async Task<IResult> UpdateLocationAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromBody] LocationInput request,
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

        if (!BuyerAccess.CanEditLocation(member.Role, member.LocationIds, id))
        {
            return BuyerAccess.NotAllowed("You can only change your own outlets.");
        }

        BuyerLocationRow? current = null;
        await using (var load = EndpointHelpers.Sql(conn, tx, $"""
            select {BuyerOutlets.LocationColumns} from public.buyer_locations
            where id = @id and business_id = @business_id and archived_at is null
            for update
            """))
        {
            load.Parameters.AddWithValue("id", id);
            load.Parameters.AddWithValue("business_id", member.BusinessId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                current = BuyerOutlets.Read(reader);
            }
        }

        if (current is null)
        {
            return EndpointHelpers.NotFound("No outlet with that id.");
        }

        var merged = new LocationInput(
            request.Name ?? current.Name,
            request.Address ?? current.Address,
            request.City ?? current.City,
            request.StateProvince ?? current.StateProvince,
            request.PostalCode ?? current.PostalCode,
            request.Gstin ?? current.Gstin,
            request.ContactName ?? current.ContactName,
            request.Phone ?? current.Phone,
            request.ReceivingHours ?? current.ReceivingHours,
            request.Instructions ?? current.Instructions,
            request.ApprovalThreshold ?? current.ApprovalThreshold,
            request.DeliveryPin ?? current.DeliveryPin);
        var (error, validated) = ValidateLocation(merged, string.Empty);
        if (error is not null)
        {
            return error;
        }

        var updated = validated! with { Id = id };
        await using (var save = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_locations
            set name = @name, address = @address, city = @city, state_province = @state, postal_code = @postal_code,
                gstin = @gstin, contact_name = @contact_name, phone = @phone, receiving_hours = @receiving_hours,
                instructions = @instructions, approval_threshold = @approval_threshold, delivery_pin = @delivery_pin
            where id = @id
            """))
        {
            BindLocation(save.Parameters, updated);
            save.Parameters.AddWithValue("id", id);
            await save.ExecuteNonQueryAsync(cancellationToken);
        }

        var postalChanged = BuyerAccess.NormalizePostalCode(current.PostalCode) != BuyerAccess.NormalizePostalCode(updated.PostalCode);
        var moved = await BuyerOutlets.SyncEditAsync(conn, tx, member.BusinessName, updated, postalChanged, cancellationToken);
        var alerts = new List<(Guid OrgId, Guid AlertId, Guid RequestId, string Title, string Message, DateTimeOffset At)>();
        foreach (var outlet in moved)
        {
            var title = BuyerOutlets.Clip($"{outlet.BusinessName} moved {outlet.OutletName}", 255);
            const string message = "The new pincode is outside your delivery areas. Approve or decline it in Customers.";
            var (alertId, at) = await BuyerRequestEndpoints.RaiseAlertAsync(conn, tx, outlet.OrganizationId, outlet.RequestId, title, message, cancellationToken);
            alerts.Add((outlet.OrganizationId, alertId, outlet.RequestId, title, message, at));
        }

        await tx.CommitAsync(cancellationToken);
        foreach (var (orgId, alertId, requestId, title, message, at) in alerts)
        {
            BuyerRequestEndpoints.PublishAlert(realtime, orgId, alertId, requestId, title, message, at);
        }

        return Results.Ok(updated);
    }

    private static async Task<IResult> ArchiveLocationAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        if (!member.IsAdmin)
        {
            return BuyerAccess.NotAllowed("Only admins can close outlets.");
        }

        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            select count(*) filter (where id = @id), count(*)
            from public.buyer_locations where business_id = @business_id and archived_at is null
            """))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("business_id", member.BusinessId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetInt64(0) == 0)
            {
                return EndpointHelpers.NotFound("No outlet with that id.");
            }

            if (reader.GetInt64(1) == 1)
            {
                return Results.Problem("Keep at least one outlet open.", statusCode: StatusCodes.Status409Conflict, title: "Last outlet");
            }
        }

        await using (var archive = EndpointHelpers.Sql(conn, tx, "update public.buyer_locations set archived_at = now() where id = @id and business_id = @business_id"))
        {
            archive.Parameters.AddWithValue("id", id);
            archive.Parameters.AddWithValue("business_id", member.BusinessId);
            await archive.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var scope = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_business_members set location_ids = array_remove(location_ids, @id)
            where business_id = @business_id and @id = any(location_ids)
            """))
        {
            scope.Parameters.AddWithValue("id", id);
            scope.Parameters.AddWithValue("business_id", member.BusinessId);
            await scope.ExecuteNonQueryAsync(cancellationToken);
        }

        await BuyerOutlets.ArchiveAsync(conn, tx, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> InviteAsync(
        ClaimsPrincipal user,
        [FromBody] InviteRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var email = EndpointHelpers.TrimOrNull(request.Email)?.ToLowerInvariant();
        if (email is null || !EmailPattern().IsMatch(email) || email.Length > 255)
        {
            return EndpointHelpers.Invalid("email", "Enter their work email.");
        }

        var fieldError = Check(("name", request.Name, 100));
        if (fieldError is not null)
        {
            return fieldError;
        }

        if (request.Role is not { } role || !BuyerAccess.Roles.All.Contains(role))
        {
            return EndpointHelpers.Invalid("role", "Choose admin, outlet_manager, staff or accounts.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        if (!member.IsAdmin)
        {
            return BuyerAccess.NotAllowed("Only admins can invite people.");
        }

        var (scopeError, locationIds) = await ScopeAsync(conn, tx, member.BusinessId, role, request.LocationIds, cancellationToken);
        if (scopeError is not null)
        {
            return scopeError;
        }

        await using (var dup = EndpointHelpers.Sql(conn, tx, """
            select 1 from public.buyer_business_members
            where business_id = @business_id and lower(invited_email) = @email and status in ('invited', 'active')
            """))
        {
            dup.Parameters.AddWithValue("business_id", member.BusinessId);
            dup.Parameters.AddWithValue("email", email);
            if (await dup.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return Results.Problem($"{email} is already on your team.", statusCode: StatusCodes.Status409Conflict, title: "Already on the team");
            }
        }

        await using (var insert = EndpointHelpers.Sql(conn, tx, """
            insert into public.buyer_business_members (business_id, invited_email, name, role, location_ids, status, invited_by)
            values (@business_id, @email, @name, @role, @location_ids, 'invited', @invited_by)
            """))
        {
            insert.Parameters.AddWithValue("business_id", member.BusinessId);
            insert.Parameters.AddWithValue("email", email);
            insert.Parameters.AddText("name", EndpointHelpers.TrimOrNull(request.Name));
            insert.Parameters.AddWithValue("role", role);
            insert.Parameters.AddWithValue("location_ids", locationIds!);
            insert.Parameters.AddTyped("invited_by", NpgsqlDbType.Uuid, OrganizationAuthorization.CallerId(user));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        var business = await LoadBusinessAsync(conn, tx, member, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Results.Ok(business);
    }

    private static async Task<IResult> UpdateMemberAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromBody] UpdateMemberRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var fieldError = Check(("name", request.Name, 100));
        if (fieldError is not null)
        {
            return fieldError;
        }

        if (request.Role is { } requestedRole && !BuyerAccess.Roles.All.Contains(requestedRole))
        {
            return EndpointHelpers.Invalid("role", "Choose admin, outlet_manager, staff or accounts.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        var self = id == member.MemberId;
        if (!member.IsAdmin && (!self || request.Role is not null || request.LocationIds is not null))
        {
            return BuyerAccess.NotAllowed("Only admins can change roles and outlets.");
        }

        await LockBusinessAsync(conn, tx, member.BusinessId, cancellationToken);
        string currentRole;
        Guid[] currentLocations;
        await using (var load = EndpointHelpers.Sql(conn, tx, """
            select role, location_ids from public.buyer_business_members
            where id = @id and business_id = @business_id and status <> 'removed'
            for update
            """))
        {
            load.Parameters.AddWithValue("id", id);
            load.Parameters.AddWithValue("business_id", member.BusinessId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return EndpointHelpers.NotFound("No team member with that id.");
            }

            currentRole = reader.GetString(0);
            currentLocations = reader.GetFieldValue<Guid[]>(1);
        }

        var role = request.Role ?? currentRole;
        if (currentRole == BuyerAccess.Roles.Admin && role != BuyerAccess.Roles.Admin
            && await AdminCountAsync(conn, tx, member.BusinessId, cancellationToken) <= 1)
        {
            return Results.Problem("Keep at least one admin.", statusCode: StatusCodes.Status409Conflict, title: "Last admin");
        }

        var (scopeError, locationIds) = await ScopeAsync(
            conn, tx, member.BusinessId, role, request.LocationIds ?? [.. currentLocations], cancellationToken);
        if (scopeError is not null)
        {
            return scopeError;
        }

        await using (var save = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_business_members
            set name = coalesce(@name, name), role = @role, location_ids = @location_ids
            where id = @id
            """))
        {
            save.Parameters.AddWithValue("id", id);
            save.Parameters.AddText("name", EndpointHelpers.TrimOrNull(request.Name));
            save.Parameters.AddWithValue("role", role);
            save.Parameters.AddWithValue("location_ids", locationIds!);
            await save.ExecuteNonQueryAsync(cancellationToken);
        }

        var reloaded = await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken);
        var business = await LoadBusinessAsync(conn, tx, reloaded!, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Results.Ok(business);
    }

    private static async Task<IResult> RemoveMemberAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is not { } member)
        {
            return BuyerAccess.NoBusiness();
        }

        if (!member.IsAdmin && id != member.MemberId)
        {
            return BuyerAccess.NotAllowed("Only admins can remove people.");
        }

        await LockBusinessAsync(conn, tx, member.BusinessId, cancellationToken);
        string role;
        await using (var load = EndpointHelpers.Sql(conn, tx, """
            select role from public.buyer_business_members
            where id = @id and business_id = @business_id and status <> 'removed'
            for update
            """))
        {
            load.Parameters.AddWithValue("id", id);
            load.Parameters.AddWithValue("business_id", member.BusinessId);
            if (await load.ExecuteScalarAsync(cancellationToken) is not string found)
            {
                return EndpointHelpers.NotFound("No team member with that id.");
            }

            role = found;
        }

        if (role == BuyerAccess.Roles.Admin && await AdminCountAsync(conn, tx, member.BusinessId, cancellationToken) <= 1)
        {
            return Results.Problem("Keep at least one admin.", statusCode: StatusCodes.Status409Conflict, title: "Last admin");
        }

        await using (var remove = EndpointHelpers.Sql(conn, tx, "update public.buyer_business_members set status = 'removed' where id = @id and business_id = @business_id"))
        {
            remove.Parameters.AddWithValue("id", id);
            remove.Parameters.AddWithValue("business_id", member.BusinessId);
            await remove.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Held to commit, so two admins demoting or removing each other at once cannot both pass the last-admin check.</summary>
    private static async Task LockBusinessAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid businessId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, "select 1 from public.buyer_businesses where id = @id for update");
        cmd.Parameters.AddWithValue("id", businessId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> AdminCountAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid businessId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select count(*) from public.buyer_business_members
            where business_id = @business_id and role = 'admin' and status = 'active'
            """);
        cmd.Parameters.AddWithValue("business_id", businessId);
        return (long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Outlet managers and staff need outlets of this business; admins and accounts cover all.</summary>
    private static async Task<(IResult? Error, Guid[]? LocationIds)> ScopeAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid businessId, string role, List<Guid>? requested, CancellationToken cancellationToken)
    {
        if (!BuyerAccess.NeedsOutlets(role))
        {
            return (null, []);
        }

        var ids = (requested ?? []).Distinct().ToArray();
        if (ids.Length == 0)
        {
            return (EndpointHelpers.Invalid("locationIds", "Pick the outlets they work at."), null);
        }

        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select count(*) from public.buyer_locations
            where business_id = @business_id and archived_at is null and id = any(@ids)
            """);
        cmd.Parameters.AddWithValue("business_id", businessId);
        cmd.Parameters.AddWithValue("ids", ids);
        return (long)(await cmd.ExecuteScalarAsync(cancellationToken))! == ids.Length
            ? (null, ids)
            : (EndpointHelpers.Invalid("locationIds", "Pick open outlets of your business."), null);
    }

    private static async Task<Guid> InsertLocationAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid businessId, BuyerLocationRow location, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            insert into public.buyer_locations
                (business_id, name, address, city, state_province, postal_code, gstin, contact_name, phone,
                 receiving_hours, instructions, approval_threshold, delivery_pin)
            values (@business_id, @name, @address, @city, @state, @postal_code, @gstin, @contact_name, @phone,
                    @receiving_hours, @instructions, @approval_threshold, @delivery_pin)
            returning id
            """);
        BindLocation(cmd.Parameters, location);
        cmd.Parameters.AddWithValue("business_id", businessId);
        return (Guid)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    private static void BindLocation(NpgsqlParameterCollection parameters, BuyerLocationRow location)
    {
        parameters.AddWithValue("name", location.Name);
        parameters.AddWithValue("address", location.Address);
        parameters.AddText("city", location.City);
        parameters.AddText("state", location.StateProvince);
        parameters.AddWithValue("postal_code", location.PostalCode);
        parameters.AddText("gstin", location.Gstin);
        parameters.AddText("contact_name", location.ContactName);
        parameters.AddText("phone", location.Phone);
        parameters.AddText("receiving_hours", location.ReceivingHours);
        parameters.AddText("instructions", location.Instructions);
        parameters.AddTyped("approval_threshold", NpgsqlDbType.Numeric, location.ApprovalThreshold);
        parameters.AddText("delivery_pin", location.DeliveryPin);
    }

    public static (IResult? Error, BuyerLocationRow? Location) ValidateLocation(LocationInput input, string prefix)
    {
        var name = EndpointHelpers.TrimOrNull(input.Name);
        if (name is null)
        {
            return (EndpointHelpers.Invalid($"{prefix}name", "Name the outlet, e.g. Banjara Hills."), null);
        }

        var postal = EndpointHelpers.TrimOrNull(input.PostalCode);
        if (postal is null)
        {
            return (EndpointHelpers.Invalid($"{prefix}postalCode", "Add the outlet's pincode so farms can tell if they deliver there."), null);
        }

        if (input.ApprovalThreshold is < 0)
        {
            return (EndpointHelpers.Invalid($"{prefix}approvalThreshold", "The approval limit cannot be negative."), null);
        }

        var error = Check(
            ($"{prefix}name", name, 150),
            ($"{prefix}address", input.Address, 255),
            ($"{prefix}city", input.City, 100),
            ($"{prefix}stateProvince", input.StateProvince, 100),
            ($"{prefix}postalCode", postal, 20),
            ($"{prefix}gstin", input.Gstin, 15),
            ($"{prefix}contactName", input.ContactName, 100),
            ($"{prefix}phone", input.Phone, 50),
            ($"{prefix}receivingHours", input.ReceivingHours, 100),
            ($"{prefix}instructions", input.Instructions, 500),
            ($"{prefix}deliveryPin", input.DeliveryPin, 8));
        if (error is not null)
        {
            return (error, null);
        }

        return (null, new BuyerLocationRow(
            Guid.Empty,
            name,
            EndpointHelpers.TrimOrNull(input.Address) ?? string.Empty,
            EndpointHelpers.TrimOrNull(input.City),
            EndpointHelpers.TrimOrNull(input.StateProvince),
            postal,
            EndpointHelpers.TrimOrNull(input.Gstin)?.ToUpperInvariant(),
            EndpointHelpers.TrimOrNull(input.ContactName),
            EndpointHelpers.TrimOrNull(input.Phone),
            EndpointHelpers.TrimOrNull(input.ReceivingHours),
            EndpointHelpers.TrimOrNull(input.Instructions),
            input.ApprovalThreshold,
            EndpointHelpers.TrimOrNull(input.DeliveryPin)));
    }

    private static IResult? Check(params (string Field, string? Value, int Max)[] fields)
    {
        foreach (var (field, value, max) in fields)
        {
            if (EndpointHelpers.TrimOrNull(value) is { } trimmed && trimmed.Length > max)
            {
                return EndpointHelpers.Invalid(field, $"Keep this under {max} characters.");
            }
        }

        return null;
    }

    public static async Task<BuyerBusinessResponse> LoadBusinessAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, BuyerMembership member, CancellationToken cancellationToken)
    {
        string name;
        string? type;
        string? gstin;
        string supplierChoice;
        await using (var business = new NpgsqlCommand(
            "select name, business_type, gstin, supplier_choice from public.buyer_businesses where id = @id", conn, tx))
        {
            business.Parameters.AddWithValue("id", member.BusinessId);
            await using var reader = await business.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            name = reader.GetString(0);
            type = reader.IsDBNull(1) ? null : reader.GetString(1);
            gstin = reader.IsDBNull(2) ? null : reader.GetString(2);
            supplierChoice = reader.GetString(3);
        }

        var locations = await BuyerOutlets.ActiveAsync(conn, tx, member.BusinessId, cancellationToken);
        var members = new List<BuyerMemberResponse>();
        await using (var team = new NpgsqlCommand("""
            select id, user_id, name, invited_email, role, location_ids, status
            from public.buyer_business_members
            where business_id = @id and status <> 'removed'
            order by (role = 'admin') desc, created_at
            """, conn, tx))
        {
            team.Parameters.AddWithValue("id", member.BusinessId);
            await using var reader = await team.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                members.Add(new BuyerMemberResponse(
                    reader.GetGuid(0),
                    reader.IsDBNull(1) ? null : reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetString(4),
                    reader.GetFieldValue<Guid[]>(5),
                    reader.GetString(6)));
            }
        }

        return new BuyerBusinessResponse(
            member.BusinessId,
            name,
            type,
            gstin,
            supplierChoice,
            new BuyerMeResponse(member.MemberId, member.Role, member.LocationIds),
            locations,
            members);
    }

    [GeneratedRegex("^[a-z0-9._%+-]+@[a-z0-9.-]+\\.[a-z]{2,}$")]
    private static partial Regex EmailPattern();
}

public sealed record BuyerBusinessResponse(
    Guid Id,
    string Name,
    string? BusinessType,
    string? Gstin,
    string SupplierChoice,
    BuyerMeResponse Me,
    IReadOnlyList<BuyerLocationRow> Locations,
    IReadOnlyList<BuyerMemberResponse> Members);

public sealed record BuyerMeResponse(Guid MemberId, string Role, Guid[] LocationIds);

public sealed record BuyerMemberResponse(Guid Id, Guid? UserId, string? Name, string? Email, string Role, Guid[] LocationIds, string Status);
