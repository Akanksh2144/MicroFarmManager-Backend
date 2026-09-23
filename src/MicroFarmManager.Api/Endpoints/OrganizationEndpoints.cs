using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Settings for the caller's current organization (the tenant resolved from
/// the farm_id claim). Reads are open to any member; writes require an
/// owner or manager role from the hook-issued app_roles claim.
/// </summary>
public static class OrganizationEndpoints
{
    public static IEndpointRouteBuilder MapOrganizationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/organization").RequireAuthorization();

        group.MapGet("/", GetOrganizationAsync)
            .WithName("GetOrganization")
            .Produces<OrganizationResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPatch("/", UpdateOrganizationAsync)
            .WithName("UpdateOrganization")
            .Produces<OrganizationResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<IResult> GetOrganizationAsync(
        [FromServices] MicroFarmDbContext db,
        CancellationToken cancellationToken)
    {
        // The global query filter already scopes this to the token's farm_id.
        var organization = await db.Organizations
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return organization is null
            ? Results.NotFound()
            : Results.Ok(OrganizationResponse.From(organization));
    }

    private static async Task<IResult> UpdateOrganizationAsync(
        UpdateOrganizationRequest request,
        ClaimsPrincipal user,
        [FromServices] MicroFarmDbContext db,
        CancellationToken cancellationToken)
    {
        if (!HasOrgAdminRole(user))
        {
            return Results.Problem(
                title: "Insufficient role",
                detail: "Only owners and managers can change organization settings.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        var errors = OrganizationSettingsValidator.Validate(request);
        if (errors.Count != 0)
        {
            return Results.ValidationProblem(errors);
        }

        var organization = await db.Organizations
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (organization is null)
        {
            return Results.NotFound();
        }

        if (request.Name is not null)
        {
            organization.Name = request.Name.Trim();
        }

        if (request.Timezone is not null)
        {
            organization.Timezone = request.Timezone.Trim();
        }

        if (request.Currency is not null)
        {
            organization.Currency = request.Currency.Trim().ToUpperInvariant();
        }

        if (request.MeasurementSystem is not null)
        {
            organization.MeasurementSystem = request.MeasurementSystem.Trim().ToLowerInvariant();
        }

        if (Guid.TryParse(user.FindFirstValue("sub"), out var userId))
        {
            organization.UpdatedByUserId = userId;
        }

        return await EndpointHelpers.SaveAsync(
            db,
            () => Results.Ok(OrganizationResponse.From(organization)),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The hook issues app_roles as a JSON array; JWT bearer may either split
    /// it into one claim per element or keep the raw array, so accept both.
    /// </summary>
    public static bool HasOrgAdminRole(ClaimsPrincipal user)
    {
        foreach (var claim in user.FindAll("app_roles"))
        {
            foreach (var role in ExpandRoles(claim.Value))
            {
                if (role is "owner" or "manager")
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IEnumerable<string> ExpandRoles(string claimValue)
    {
        if (claimValue.StartsWith("[", StringComparison.Ordinal))
        {
            string[]? parsed = null;
            try
            {
                parsed = JsonSerializer.Deserialize<string[]>(claimValue);
            }
            catch (JsonException)
            {
                // Not JSON after all; treat the raw value as a single role.
            }

            if (parsed is not null)
            {
                return parsed;
            }
        }

        return [claimValue];
    }
}

public static class OrganizationSettingsValidator
{
    public static Dictionary<string, string[]> Validate(UpdateOrganizationRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (request.Name is not null && string.IsNullOrWhiteSpace(request.Name))
        {
            errors[nameof(request.Name)] = ["Name cannot be empty."];
        }

        if (request.Timezone is not null)
        {
            var timezone = request.Timezone.Trim();
            if (timezone.Length is 0 or > 100 || !IsKnownTimeZone(timezone))
            {
                errors[nameof(request.Timezone)] = ["Timezone must be a valid IANA time zone."];
            }
        }

        if (request.Currency is not null && request.Currency.Trim().Length != 3)
        {
            errors[nameof(request.Currency)] = ["Currency must be a 3-letter ISO code."];
        }

        var measurementSystem = request.MeasurementSystem?.Trim().ToLowerInvariant();
        if (request.MeasurementSystem is not null && measurementSystem is not ("metric" or "imperial"))
        {
            errors[nameof(request.MeasurementSystem)] = ["Measurement system must be metric or imperial."];
        }

        return errors;
    }

    private static bool IsKnownTimeZone(string timezone)
    {
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timezone);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            return false;
        }
        catch
        {
            // tz database unavailable in this environment; do not block the write.
            return true;
        }
    }
}

public sealed record UpdateOrganizationRequest
{
    public string? Name { get; init; }

    public string? Timezone { get; init; }

    public string? Currency { get; init; }

    public string? MeasurementSystem { get; init; }
}

public sealed record OrganizationResponse(
    Guid Id,
    string Name,
    string Slug,
    string? LogoUrl,
    string Currency,
    string MeasurementSystem,
    string Timezone,
    string Status)
{
    public static OrganizationResponse From(OrganizationRecord record) => new(
        record.Id,
        record.Name,
        record.Slug,
        record.LogoUrl,
        record.Currency.Trim(),
        record.MeasurementSystem,
        record.Timezone,
        record.Status);
}
