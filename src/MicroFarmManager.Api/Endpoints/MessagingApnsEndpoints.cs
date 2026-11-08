using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Messaging;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Upload the farm's Apple APNs .p8 for branded iOS push.</summary>
public static class MessagingApnsEndpoints
{
    public static IEndpointRouteBuilder MapMessagingApnsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/messaging/apns")
            .RequireAuthorization()
            .RequireActiveMember();

        group.MapGet("/", Get).RequirePermission("organization:manage", "crops:manage");
        group.MapPut("/", Put).RequirePermission("organization:manage", "crops:manage");

        return app;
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
            select apns_key_id, apns_team_id, apns_bundle_id, apns_p8_ciphertext is not null, apns_uploaded_at
            from public.branded_app_settings where organization_id = @org
            """, connection);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return Results.Ok(new
            {
                keyId = (string?)null,
                teamId = (string?)null,
                bundleId = (string?)null,
                hasKey = false,
                uploadedAt = (DateTime?)null,
                iosPushReady = false,
            });
        }

        var hasKey = reader.GetBoolean(3);
        return Results.Ok(new
        {
            keyId = reader.IsDBNull(0) ? null : reader.GetString(0),
            teamId = reader.IsDBNull(1) ? null : reader.GetString(1),
            bundleId = reader.IsDBNull(2) ? null : reader.GetString(2),
            hasKey,
            uploadedAt = reader.IsDBNull(4) ? (DateTime?)null : reader.GetDateTime(4),
            iosPushReady = hasKey
                && !reader.IsDBNull(0)
                && !reader.IsDBNull(1)
                && !reader.IsDBNull(2),
        });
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
}

public sealed record UploadApnsRequest(string? KeyId, string? TeamId, string? BundleId, string? P8Pem);
