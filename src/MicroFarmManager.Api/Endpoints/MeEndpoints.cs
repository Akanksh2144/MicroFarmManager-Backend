using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Session bootstrap for the web app: who is calling, which organizations they
/// belong to, and which one is active. This is the first call the client makes
/// after sign-in, so it must work before the token carries a farm_id claim —
/// the tenant middleware exempts it and every query is scoped to the verified
/// sub claim instead.
/// </summary>
public static class MeEndpoints
{
    public static IEndpointRouteBuilder MapMeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/me", GetMeAsync)
            .WithName("GetCurrentSession")
            .RequireAuthorization()
            .Produces<SessionResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        app.MapPost("/api/v1/me/active-organization", SetActiveOrganizationAsync)
            .WithName("SetActiveOrganization")
            .RequireAuthorization()
            .Produces<SetActiveOrganizationResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        return app;
    }

    private static async Task<IResult> GetMeAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId) || userId == Guid.Empty)
        {
            return Results.Problem(
                title: "Invalid identity",
                detail: "The Supabase access token does not contain a valid subject.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var email = user.FindFirstValue("email");
        var tokenFarmId = Guid.TryParse(user.FindFirstValue("farm_id"), out var farmClaim)
            ? farmClaim
            : (Guid?)null;

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        var memberships = await ReadMembershipsAsync(connection, userId, cancellationToken)
            .ConfigureAwait(false);
        var (activeOrganizationId, activeMembershipId) =
            await ReadActiveSelectionAsync(connection, userId, cancellationToken)
                .ConfigureAwait(false);

        // Mirror the token hook: an explicit active selection wins, otherwise
        // fall back to the earliest active membership so pre-selection users
        // still resolve to a working tenant.
        var activeMembership = memberships.FirstOrDefault(m => m.MembershipId == activeMembershipId)
            ?? memberships.FirstOrDefault(m => m.Status == "active");
        var effectiveOrganizationId = activeMembership?.OrganizationId ?? activeOrganizationId;

        return Results.Ok(new SessionResponse(
            userId,
            email,
            memberships,
            effectiveOrganizationId,
            activeMembership?.MembershipId,
            activeMembership?.Roles ?? [],
            RequiresOnboarding: !memberships.Any(m => m.Status == "active"),
            TokenRefreshRequired: effectiveOrganizationId is not null && tokenFarmId != effectiveOrganizationId));
    }

    private static async Task<List<MembershipSummary>> ReadMembershipsAsync(
        NpgsqlConnection connection,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var memberships = new List<MembershipSummary>();

        await using var command = connection.CreateCommand();
        command.CommandText = """
            select
                m.id,
                m.organization_id,
                m.status::text,
                m.display_name,
                m.job_title,
                m.all_facilities_access,
                o.name,
                o.slug,
                coalesce(
                    jsonb_agg(distinct r.code order by r.code)
                        filter (where r.code is not null),
                    '[]'::jsonb
                ) as role_codes
            from public.organization_memberships m
            join public.organizations o on o.id = m.organization_id
            left join public.membership_roles mr
              on mr.membership_id = m.id and mr.organization_id = m.organization_id
            left join public.roles r on r.id = mr.role_id and r.is_active
            where m.user_id = @user_id
            group by m.id, o.name, o.slug
            order by m.created_at;
            """;
        command.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var roles = JsonSerializer.Deserialize<string[]>(reader.GetFieldValue<string>(8)) ?? [];
            memberships.Add(new MembershipSummary(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetBoolean(5),
                reader.GetString(6),
                reader.GetString(7),
                roles));
        }

        return memberships;
    }

    private static async Task<(Guid? OrganizationId, Guid? MembershipId)> ReadActiveSelectionAsync(
        NpgsqlConnection connection,
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select organization_id, membership_id
            from public.user_active_organizations
            where user_id = @user_id;
            """;
        command.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return (reader.GetGuid(0), reader.GetGuid(1));
        }

        return (null, null);
    }

    private static async Task<IResult> SetActiveOrganizationAsync(
        SetActiveOrganizationRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (request.OrganizationId == Guid.Empty)
        {
            return EndpointHelpers.Invalid(nameof(request.OrganizationId), "Organization id is required.");
        }

        if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId) || userId == Guid.Empty)
        {
            return Results.Problem(
                title: "Invalid identity",
                detail: "The Supabase access token does not contain a valid subject.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        try
        {
            // The RPC derives identity from auth.uid(), so forward the verified
            // sub claim transaction-locally exactly like onboarding does.
            await using (var identityCommand = connection.CreateCommand())
            {
                identityCommand.Transaction = transaction;
                identityCommand.CommandText = "select set_config('request.jwt.claim.sub', @user_id, true)";
                identityCommand.Parameters.AddWithValue("user_id", NpgsqlDbType.Text, userId.ToString());
                await identityCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            Guid membershipId;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    with result as (
                        select public.set_active_organization(@organization_id) as payload
                    )
                    select
                        (payload ->> 'organization_id')::uuid,
                        (payload ->> 'membership_id')::uuid
                    from result;
                    """;
                command.Parameters.AddWithValue("organization_id", NpgsqlDbType.Uuid, request.OrganizationId);

                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("set_active_organization returned no result.");
                }

                membershipId = reader.GetGuid(1);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            // The client must refresh its Supabase session so the hook-issued
            // token picks up the newly selected farm_id claim.
            return Results.Ok(new SetActiveOrganizationResponse(
                request.OrganizationId,
                membershipId,
                TokenRefreshRequired: true));
        }
        catch (PostgresException exception)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

            var isMembershipMissing =
                exception.MessageText.Contains("membership", StringComparison.OrdinalIgnoreCase);

            return Results.Problem(
                title: isMembershipMissing ? "No active membership" : "Could not switch organization",
                detail: exception.MessageText,
                statusCode: isMembershipMissing
                    ? StatusCodes.Status403Forbidden
                    : StatusCodes.Status400BadRequest);
        }
    }
}

public sealed record MembershipSummary(
    Guid MembershipId,
    Guid OrganizationId,
    string Status,
    string? DisplayName,
    string? JobTitle,
    bool AllFacilitiesAccess,
    string OrganizationName,
    string OrganizationSlug,
    IReadOnlyList<string> Roles);

public sealed record SessionResponse(
    Guid UserId,
    string? Email,
    IReadOnlyList<MembershipSummary> Memberships,
    Guid? ActiveOrganizationId,
    Guid? ActiveMembershipId,
    IReadOnlyList<string> AppRoles,
    bool RequiresOnboarding,
    bool TokenRefreshRequired);

public sealed record SetActiveOrganizationRequest
{
    public Guid OrganizationId { get; init; }
}

public sealed record SetActiveOrganizationResponse(
    Guid OrganizationId,
    Guid MembershipId,
    bool TokenRefreshRequired);
