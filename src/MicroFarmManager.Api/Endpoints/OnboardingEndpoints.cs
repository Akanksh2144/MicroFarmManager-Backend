using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Pre-tenant endpoints for turning an authenticated Supabase user into the
/// owner of a new organization. The database RPC is the atomic source of truth
/// for organization, roles, membership, facility skeleton, invite consumption,
/// and trial provisioning.
/// </summary>
public static class OnboardingEndpoints
{
    public static IEndpointRouteBuilder MapOnboardingEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/onboarding/organization", CreateOrganizationAsync)
            .WithName("CreateOrganization")
            .RequireAuthorization()
            .Produces<CreateOrganizationResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }

    private static async Task<IResult> CreateOrganizationAsync(
        CreateOrganizationRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var validation = Validate(request);
        if (validation is not null)
        {
            return validation;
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
            // Supabase auth.uid() reads the request.jwt.claim.sub setting. The
            // API validates the JWT first, then forwards only its verified sub
            // into this transaction so the existing security-definer RPC can
            // derive identity without accepting a user id from the request.
            await using (var identityCommand = connection.CreateCommand())
            {
                identityCommand.Transaction = transaction;
                identityCommand.CommandText = "select set_config('request.jwt.claim.sub', @user_id, true)";
                identityCommand.Parameters.AddWithValue("user_id", NpgsqlDbType.Text, userId.ToString());
                await identityCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                with result as (
                    select public.create_organization(
                        p_name => @name,
                        p_slug => @slug,
                        p_timezone => @timezone,
                        p_currency => cast(@currency as character(3)),
                        p_measurement_system => @measurement_system,
                        p_country => cast(@country as character(2)),
                        p_invite_token => @invite_token
                    ) as payload
                )
                select
                    (payload ->> 'organization_id')::uuid,
                    (payload ->> 'membership_id')::uuid,
                    (payload ->> 'owner_role_id')::uuid,
                    nullif(payload ->> 'facility_id', '')::uuid,
                    nullif(payload ->> 'invite_id', '')::uuid
                from result;
                """;

            command.Parameters.AddWithValue("name", NpgsqlDbType.Text, request.Name.Trim());
            command.Parameters.AddWithValue("slug", NpgsqlDbType.Text, request.Slug.Trim().ToLowerInvariant());
            command.Parameters.AddWithValue("timezone", NpgsqlDbType.Text, request.Timezone.Trim());
            command.Parameters.AddWithValue("currency", NpgsqlDbType.Text, request.Currency.Trim().ToUpperInvariant());
            command.Parameters.AddWithValue(
                "measurement_system",
                NpgsqlDbType.Text,
                request.MeasurementSystem.Trim().ToLowerInvariant());
            command.Parameters.Add(
                new NpgsqlParameter("country", NpgsqlDbType.Text)
                {
                    Value = string.IsNullOrWhiteSpace(request.Country)
                        ? DBNull.Value
                        : request.Country.Trim().ToUpperInvariant(),
                });
            command.Parameters.Add(
                new NpgsqlParameter("invite_token", NpgsqlDbType.Uuid)
                {
                    Value = request.InviteToken is null ? DBNull.Value : request.InviteToken.Value,
                });

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Organization onboarding returned no result.");
            }

            var response = new CreateOrganizationResponse(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4));

            await reader.DisposeAsync().ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return Results.Created($"/api/v1/organizations/{response.OrganizationId}", response);
        }
        catch (PostgresException exception)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return ToProblem(exception);
        }
    }

    private static IResult? Validate(CreateOrganizationRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            errors[nameof(request.Name)] = ["Organization name is required."];
        }

        if (string.IsNullOrWhiteSpace(request.Slug)
            || !System.Text.RegularExpressions.Regex.IsMatch(
                request.Slug.Trim(),
                "^[a-z0-9]+(-[a-z0-9]+)*$"))
        {
            errors[nameof(request.Slug)] =
                ["Use lowercase letters, numbers, and single hyphens."];
        }

        if (string.IsNullOrWhiteSpace(request.Timezone))
        {
            errors[nameof(request.Timezone)] = ["An IANA timezone is required."];
        }

        if (request.Currency.Trim().Length != 3)
        {
            errors[nameof(request.Currency)] = ["Currency must be a 3-letter ISO code."];
        }

        if (request.MeasurementSystem is not ("metric" or "imperial"))
        {
            errors[nameof(request.MeasurementSystem)] = ["Measurement system must be metric or imperial."];
        }

        if (!string.IsNullOrWhiteSpace(request.Country) && request.Country.Trim().Length != 2)
        {
            errors[nameof(request.Country)] = ["Country must be a 2-letter ISO code."];
        }

        return errors.Count == 0 ? null : Results.ValidationProblem(errors);
    }

    private static IResult ToProblem(PostgresException exception)
    {
        var detail = exception.MessageText;

        if (exception.SqlState == PostgresErrorCodes.UniqueViolation
            || detail.Contains("already taken", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Problem(
                title: "Organization already exists",
                detail: detail,
                statusCode: StatusCodes.Status409Conflict);
        }

        if (detail.Contains("invite", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("invitation", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("signups", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Problem(
                title: "Signup not permitted",
                detail: detail,
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (exception.SqlState == PostgresErrorCodes.RaiseException
            || exception.SqlState == PostgresErrorCodes.CheckViolation)
        {
            return Results.Problem(
                title: "Invalid onboarding request",
                detail: detail,
                statusCode: StatusCodes.Status400BadRequest);
        }

        return Results.Problem(
            title: "Organization onboarding failed",
            detail: detail,
            statusCode: StatusCodes.Status500InternalServerError);
    }
}

public sealed record CreateOrganizationRequest
{
    public string Name { get; init; } = string.Empty;

    public string Slug { get; init; } = string.Empty;

    public string Timezone { get; init; } = "UTC";

    public string Currency { get; init; } = "USD";

    public string MeasurementSystem { get; init; } = "metric";

    public string? Country { get; init; }

    public Guid? InviteToken { get; init; }
}

public sealed record CreateOrganizationResponse(
    Guid OrganizationId,
    Guid MembershipId,
    Guid OwnerRoleId,
    Guid? FacilityId,
    Guid? InviteId);
