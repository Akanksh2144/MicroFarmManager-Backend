using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Messaging;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Farm push-platform readiness: APNs .p8 for iOS, Android Firebase note flag.</summary>
public static class MessagingApnsEndpoints
{
    private const string AndroidNote =
        "Android push uses MicroFarmManager Firebase. Mark ready after this farm's Android package is registered — no farm FCM key to paste.";

    public static IEndpointRouteBuilder MapMessagingApnsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/messaging/apns")
            .RequireAuthorization()
            .RequireActiveMember();

        group.MapGet("/", Get).RequirePermission("organization:manage", "crops:manage", MoneySettings.Apps);
        group.MapPut("/", Put).AddEndpointFilter(MayChangeAsync);
        group.MapPut("/platforms", PutPlatforms).AddEndpointFilter(MayChangeAsync);

        return app;
    }

    /// <summary>A farm's crop team set these up before apps had a permission of their own, so it still can.</summary>
    private static async ValueTask<object?> MayChangeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var permissions = context.HttpContext.RequestServices.GetRequiredService<IPermissionChecker>();
        var cancelled = context.HttpContext.RequestAborted;
        return await permissions.HasPermissionAsync(MoneySettings.Apps, cancelled)
            || (await permissions.IsModuleEnabledAsync(Modules.Farm, cancelled) && await permissions.HasPermissionAsync("crops:manage", cancelled))
                ? await next(context)
                : PermissionAuthorizationExtensions.PermissionDenied(MoneySettings.Apps);
    }

    private static async Task<IResult> Get(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await BrandedMessaging.IsActiveAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false))
        {
            return BrandedMessaging.NotActive();
        }

        await using var cmd = new NpgsqlCommand("""
            select apns_key_id, apns_team_id, apns_bundle_id, apns_p8_ciphertext is not null, apns_uploaded_at,
                   coalesce(push_platforms, array['ios','android']::text[]), coalesce(android_push_ready, false)
            from public.branded_app_settings where organization_id = @org
            """, connection);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return Results.Ok(EmptyStatus());
        }

        var hasKey = reader.GetBoolean(3);
        var iosReady = hasKey
            && !reader.IsDBNull(0)
            && !reader.IsDBNull(1)
            && !reader.IsDBNull(2);
        var platforms = reader.GetFieldValue<string[]>(5);
        var androidReady = reader.GetBoolean(6);
        return Results.Ok(BuildStatus(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            hasKey,
            reader.IsDBNull(4) ? null : reader.GetDateTime(4),
            iosReady,
            platforms,
            androidReady));
    }

    private static async Task<IResult> Put(
        [FromBody] UploadApnsRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        CancellationToken cancellationToken)
    {
        if (!secrets.IsConfigured)
        {
            return Results.Json(
                new { error = "Integrations encryption key is not configured." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await BrandedMessaging.IsActiveAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false))
        {
            return BrandedMessaging.NotActive();
        }

        var keyId = request.KeyId?.Trim() ?? "";
        var teamId = request.TeamId?.Trim() ?? "";
        var bundleId = request.BundleId?.Trim() ?? "";
        var p8 = request.P8Pem?.Trim() ?? "";
        var errors = new Dictionary<string, string[]>();
        if (keyId.Length is < 8 or > 20)
        {
            errors["keyId"] = ["Enter the APNs Key ID from Apple Developer."];
        }

        if (teamId.Length is < 8 or > 20)
        {
            errors["teamId"] = ["Enter the Apple Team ID."];
        }

        if (bundleId.Length is < 3 or > 200 || !bundleId.Contains('.'))
        {
            errors["bundleId"] = ["Enter the iOS bundle id."];
        }

        if (!p8.Contains("BEGIN PRIVATE KEY", StringComparison.Ordinal) || p8.Length > 16_000)
        {
            errors["p8Pem"] = ["Paste the contents of the .p8 Auth Key file."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var cipher = secrets.Seal(p8, $"{tenant.FarmId.Value}:apns:p8");
        await using var cmd = new NpgsqlCommand("""
            insert into public.branded_app_settings (
                organization_id, referrer_reward_kind, referee_reward_kind,
                apns_key_id, apns_team_id, apns_bundle_id, apns_p8_ciphertext, apns_uploaded_at)
            values (
                @org, 'fixed', 'fixed',
                @key_id, @team_id, @bundle_id, @cipher, now())
            on conflict (organization_id) do update set
                apns_key_id = excluded.apns_key_id,
                apns_team_id = excluded.apns_team_id,
                apns_bundle_id = excluded.apns_bundle_id,
                apns_p8_ciphertext = excluded.apns_p8_ciphertext,
                apns_uploaded_at = now(),
                updated_at = now()
            """, connection);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        cmd.Parameters.AddWithValue("key_id", keyId);
        cmd.Parameters.AddWithValue("team_id", teamId);
        cmd.Parameters.AddWithValue("bundle_id", bundleId);
        cmd.Parameters.AddWithValue("cipher", cipher);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> PutPlatforms(
        [FromBody] UpdatePushPlatformsRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await BrandedMessaging.IsActiveAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false))
        {
            return BrandedMessaging.NotActive();
        }

        var platforms = NormalizePlatforms(request.PushPlatforms);
        if (platforms.Length == 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["pushPlatforms"] = ["Select at least one of ios or android."],
            });
        }

        await using var cmd = new NpgsqlCommand("""
            insert into public.branded_app_settings (
                organization_id, referrer_reward_kind, referee_reward_kind,
                push_platforms, android_push_ready)
            values (@org, 'fixed', 'fixed', @platforms, @android_ready)
            on conflict (organization_id) do update set
                push_platforms = excluded.push_platforms,
                android_push_ready = excluded.android_push_ready,
                updated_at = now()
            """, connection);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        cmd.Parameters.AddWithValue("platforms", platforms);
        cmd.Parameters.AddWithValue("android_ready", request.AndroidPushReady == true);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Return fresh status so the UI can refresh chips without a second GET.
        await using var get = new NpgsqlCommand("""
            select apns_key_id, apns_team_id, apns_bundle_id, apns_p8_ciphertext is not null, apns_uploaded_at,
                   coalesce(push_platforms, array['ios','android']::text[]), coalesce(android_push_ready, false)
            from public.branded_app_settings where organization_id = @org
            """, connection);
        get.Parameters.AddWithValue("org", tenant.FarmId.Value);
        await using var reader = await get.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return Results.Ok(EmptyStatus());
        }

        var hasKey = reader.GetBoolean(3);
        var iosReady = hasKey
            && !reader.IsDBNull(0)
            && !reader.IsDBNull(1)
            && !reader.IsDBNull(2);
        return Results.Ok(BuildStatus(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            hasKey,
            reader.IsDBNull(4) ? null : reader.GetDateTime(4),
            iosReady,
            reader.GetFieldValue<string[]>(5),
            reader.GetBoolean(6)));
    }

    internal static string[] NormalizePlatforms(IEnumerable<string>? raw)
    {
        if (raw is null)
        {
            return [];
        }

        return raw
            .Select(p => p?.Trim().ToLowerInvariant())
            .Where(p => p is "ios" or "android")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray()!;
    }

    internal static object EmptyStatus() => BuildStatus(
        null, null, null, false, null, false, ["ios", "android"], false);

    internal static object BuildStatus(
        string? keyId,
        string? teamId,
        string? bundleId,
        bool hasKey,
        DateTime? uploadedAt,
        bool iosPushReady,
        string[] pushPlatforms,
        bool androidPushReady)
    {
        var platforms = pushPlatforms.Length == 0 ? ["ios", "android"] : pushPlatforms;
        var needsIos = platforms.Contains("ios", StringComparer.Ordinal);
        var needsAndroid = platforms.Contains("android", StringComparer.Ordinal);
        var pushReady = (!needsIos || iosPushReady) && (!needsAndroid || androidPushReady);
        return new
        {
            keyId,
            teamId,
            bundleId,
            hasKey,
            uploadedAt,
            iosPushReady,
            androidPushReady,
            pushPlatforms = platforms,
            androidNote = AndroidNote,
            pushReady,
        };
    }
}

public sealed record UploadApnsRequest(string? KeyId, string? TeamId, string? BundleId, string? P8Pem);

public sealed record UpdatePushPlatformsRequest(string[]? PushPlatforms, bool? AndroidPushReady);
