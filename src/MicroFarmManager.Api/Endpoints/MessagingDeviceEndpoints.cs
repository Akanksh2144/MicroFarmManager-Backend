using System.Security.Claims;
using MicroFarmManager.Api.Messaging;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Consumer app device registration: upsert rebinds user_id; logout invalidates.
/// </summary>
public static class MessagingDeviceEndpoints
{
    public static IEndpointRouteBuilder MapMessagingDeviceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/me/devices").RequireAuthorization();

        group.MapPost("/", Register);
        group.MapPatch("/{token}", PatchPermission);
        group.MapDelete("/{token}", Unregister);

        return app;
    }

    private static async Task<IResult> Register(
        [FromBody] AppDeviceRegisterRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var errors = DeviceEndpoints.Validate(request.Token);
        var platform = request.Platform?.Trim().ToLowerInvariant() ?? "";
        if (!DeviceEndpoints.Platforms.Contains(platform))
        {
            errors[nameof(request.Platform)] = ["Platform must be android or ios."];
        }

        var appScope = request.AppScope?.Trim() ?? "";
        if (appScope != "shiso"
            && !System.Text.RegularExpressions.Regex.IsMatch(
                appScope,
                @"^branded:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            errors[nameof(request.AppScope)] = ["AppScope must be shiso or branded:<organization-id>."];
        }

        var permission = string.IsNullOrWhiteSpace(request.Permission)
            ? "unknown"
            : request.Permission.Trim().ToLowerInvariant();
        if (permission is not ("granted" or "denied" or "provisional" or "unknown"))
        {
            errors[nameof(request.Permission)] = ["Permission must be granted, denied, provisional, or unknown."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        await using var cmd = dataSource.CreateCommand("""
            insert into public.app_device_tokens (
                token, user_id, app_scope, platform, app_version, os_version, locale, permission,
                last_seen_at, invalidated_at, invalid_reason)
            values (
                @token, @user, @scope, @platform, @app_version, @os_version, @locale, @permission,
                now(), null, null)
            on conflict (token) do update set
                user_id = excluded.user_id,
                app_scope = excluded.app_scope,
                platform = excluded.platform,
                app_version = excluded.app_version,
                os_version = excluded.os_version,
                locale = excluded.locale,
                permission = excluded.permission,
                last_seen_at = now(),
                invalidated_at = null,
                invalid_reason = null
            """);
        cmd.Parameters.AddWithValue("token", request.Token!.Trim());
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("scope", appScope);
        cmd.Parameters.AddWithValue("platform", platform);
        cmd.Parameters.AddWithValue("app_version", (object?)request.AppVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("os_version", (object?)request.OsVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("locale", (object?)request.Locale ?? DBNull.Value);
        cmd.Parameters.AddWithValue("permission", permission);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Touch last_seen on the branded app account when present; optional marketing consent.
        if (appScope.StartsWith("branded:", StringComparison.OrdinalIgnoreCase))
        {
            await using var touch = dataSource.CreateCommand("""
                insert into public.app_accounts (
                    user_id, app_id, source, status, last_seen_at,
                    marketing_consent_at, marketing_consent_source)
                values (
                    @user, @scope, 'app_signup', 'prospect', now(),
                    case when @consent then now() else null end,
                    case when @consent then 'app_signup' else null end)
                on conflict (user_id, app_id) do update set
                    last_seen_at = now(),
                    marketing_consent_at = case
                        when @consent and public.app_accounts.marketing_consent_at is null
                        then now()
                        else public.app_accounts.marketing_consent_at
                    end,
                    marketing_consent_source = case
                        when @consent and public.app_accounts.marketing_consent_source is null
                        then 'app_signup'
                        else public.app_accounts.marketing_consent_source
                    end
                """);
            touch.Parameters.AddWithValue("user", userId);
            touch.Parameters.AddWithValue("scope", appScope);
            touch.Parameters.AddWithValue("consent", request.MarketingConsent == true);
            await touch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return Results.NoContent();
    }

    private static async Task<IResult> PatchPermission(
        string token,
        [FromBody] AppDevicePermissionRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var permission = request.Permission?.Trim().ToLowerInvariant() ?? "";
        if (permission is not ("granted" or "denied" or "provisional" or "unknown"))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["permission"] = ["Permission must be granted, denied, provisional, or unknown."],
            });
        }

        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        await using var cmd = dataSource.CreateCommand("""
            update public.app_device_tokens
            set permission = @permission, last_seen_at = now()
            where token = @token and user_id = @user and invalidated_at is null
            """);
        cmd.Parameters.AddWithValue("permission", permission);
        cmd.Parameters.AddWithValue("token", Uri.UnescapeDataString(token));
        cmd.Parameters.AddWithValue("user", userId);
        var updated = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return updated == 0 ? Results.NotFound() : Results.NoContent();
    }

    private static async Task<IResult> Unregister(
        string token,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        await using var cmd = dataSource.CreateCommand("""
            update public.app_device_tokens
            set invalidated_at = now(), invalid_reason = 'logged_out'
            where token = @token and user_id = @user and invalidated_at is null
            """);
        cmd.Parameters.AddWithValue("token", Uri.UnescapeDataString(token));
        cmd.Parameters.AddWithValue("user", userId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return Results.NoContent();
    }
}

public sealed record AppDeviceRegisterRequest(
    string? Token,
    string? Platform,
    string? AppScope,
    string? AppVersion,
    string? OsVersion,
    string? Locale,
    string? Permission,
    bool? MarketingConsent);

public sealed record AppDevicePermissionRequest(string? Permission);
