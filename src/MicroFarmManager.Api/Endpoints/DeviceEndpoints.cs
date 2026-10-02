using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Push notification registration for the MFM Ops mobile app. Tokens are
/// scoped to the caller's active organization.
/// </summary>
public static class DeviceEndpoints
{
    internal static readonly HashSet<string> Platforms = ["android", "ios"];

    public static IEndpointRouteBuilder MapDeviceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/devices").RequireAuthorization().RequireActiveMember();

        group.MapPost("/", async (
            RegisterDeviceRequest request,
            ClaimsPrincipal user,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            var errors = Validate(request.Token);
            var platform = request.Platform?.Trim().ToLowerInvariant() ?? string.Empty;
            if (!Platforms.Contains(platform))
            {
                errors[nameof(request.Platform)] = ["Platform must be android or ios."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId))
            {
                return Results.Unauthorized();
            }

            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand("""
                delete from public.device_push_tokens
                where token = @token and user_id <> @user;

                insert into public.device_push_tokens (token, organization_id, user_id, platform)
                values (@token, @org, @user, @platform)
                on conflict (token) do update
                set organization_id = excluded.organization_id,
                    platform = excluded.platform,
                    last_seen_at = now()
                where device_push_tokens.user_id = excluded.user_id;
                """, connection, transaction);
            command.Parameters.AddWithValue("token", request.Token!.Trim());
            command.Parameters.AddWithValue("org", tenant.FarmId.Value);
            command.Parameters.AddWithValue("user", userId);
            command.Parameters.AddWithValue("platform", platform);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return Results.NoContent();
        })
        .WithName("RegisterDevice");

        group.MapPost("/unregister", async (
            UnregisterDeviceRequest request,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            var errors = Validate(request.Token);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId))
            {
                return Results.Unauthorized();
            }

            await using var command = dataSource.CreateCommand(
                "delete from public.device_push_tokens where token = @token and user_id = @user");
            command.Parameters.AddWithValue("token", request.Token!.Trim());
            command.Parameters.AddWithValue("user", userId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return Results.NoContent();
        })
        .WithName("UnregisterDevice");

        return app;
    }

    internal static Dictionary<string, string[]> Validate(string? token)
    {
        var errors = new Dictionary<string, string[]>();
        var length = token?.Trim().Length ?? 0;
        if (length is < 20 or > 4096)
        {
            errors["Token"] = ["A valid FCM registration token is required."];
        }

        return errors;
    }
}

public sealed record RegisterDeviceRequest(string? Token, string? Platform);

public sealed record UnregisterDeviceRequest(string? Token);
