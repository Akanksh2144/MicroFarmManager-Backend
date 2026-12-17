using System.Security.Claims;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Push registration for the buyer app. A token belongs to the user signed in on that phone;
/// signing in as someone else moves it.
/// </summary>
public static class BuyerDeviceEndpoints
{
    public static IEndpointRouteBuilder MapBuyerDeviceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/buyer/devices").RequireAuthorization();

        group.MapPost("/", async (
            RegisterDeviceRequest request,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            var errors = DeviceEndpoints.Validate(request.Token);
            var platform = request.Platform?.Trim().ToLowerInvariant() ?? string.Empty;
            if (!DeviceEndpoints.Platforms.Contains(platform))
            {
                errors[nameof(request.Platform)] = ["Platform must be android or ios."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            if (OrganizationAuthorization.CallerId(user) is not { } userId)
            {
                return Results.Unauthorized();
            }

            await using var command = dataSource.CreateCommand("""
                insert into public.buyer_push_tokens (token, user_id, platform)
                values (@token, @user, @platform)
                on conflict (token) do update
                set user_id = excluded.user_id, platform = excluded.platform, last_seen_at = now()
                """);
            command.Parameters.AddWithValue("token", request.Token!.Trim());
            command.Parameters.AddWithValue("user", userId);
            command.Parameters.AddWithValue("platform", platform);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return Results.NoContent();
        })
        .WithName("RegisterBuyerDevice");

        group.MapPost("/unregister", async (
            UnregisterDeviceRequest request,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            var errors = DeviceEndpoints.Validate(request.Token);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            if (OrganizationAuthorization.CallerId(user) is not { } userId)
            {
                return Results.Unauthorized();
            }

            await using var command = dataSource.CreateCommand("delete from public.buyer_push_tokens where token = @token and user_id = @user");
            command.Parameters.AddWithValue("token", request.Token!.Trim());
            command.Parameters.AddWithValue("user", userId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return Results.NoContent();
        })
        .WithName("UnregisterBuyerDevice");

        return app;
    }
}
