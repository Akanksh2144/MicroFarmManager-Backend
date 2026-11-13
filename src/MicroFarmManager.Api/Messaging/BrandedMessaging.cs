using Npgsql;

namespace MicroFarmManager.Api.Messaging;

/// <summary>Shared helpers for branded-app customer messaging.</summary>
public static class BrandedMessaging
{
    public const int MaxRecipientsPerCampaign = 5_000;

    public const int QuietHourStart = 8;

    public const int QuietHourEnd = 21;

    public const int StaleSendingMinutes = 15;

    public const int TokenStaleDays = 90;

    public static string AppScope(Guid organizationId) => $"branded:{organizationId:D}";

    /// <summary>App ids whose marketing consent counts for WhatsApp to this farm's customers.</summary>
    public const string ShisoAppId = "shiso";

    /// <summary>
    /// SQL predicate: the user has marketing consent in the farm's branded app or in Shiso,
    /// and has not opted out in either. Requires an <c>@scope</c> parameter (branded app scope).
    /// Push never uses this: Shiso customers are not reachable by the farm via push.
    /// </summary>
    public static string WhatsAppConsentSql(string userIdExpression) => $"""
        exists (
            select 1 from public.app_accounts wc
            where wc.user_id = {userIdExpression}
              and wc.app_id in (@scope, 'shiso')
              and wc.marketing_consent_at is not null
        )
        and not exists (
            select 1 from public.app_accounts wo
            where wo.user_id = {userIdExpression}
              and wo.app_id in (@scope, 'shiso')
              and wo.marketing_opted_out_at is not null
        )
        """;

    public static async Task<bool> IsActiveAsync(
        NpgsqlConnection connection,
        Guid organizationId,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        await using var cmd = new NpgsqlCommand(
            "select branded_app_status from public.organizations where id = @org_id",
            connection,
            transaction);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        var status = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return string.Equals(status, "active", StringComparison.Ordinal);
    }

    public static IResult NotActive() =>
        Results.Json(
            new { error = "Branded app messaging is only available when branded_app_status is active." },
            statusCode: StatusCodes.Status403Forbidden);

    public static bool InQuietHours(DateTimeOffset farmLocalNow) =>
        farmLocalNow.Hour < QuietHourStart || farmLocalNow.Hour >= QuietHourEnd;

    public static bool InQuietHours(DateTime farmLocalNow) =>
        farmLocalNow.Hour < QuietHourStart || farmLocalNow.Hour >= QuietHourEnd;

    public static int ParseTierLimit(string? tier)
    {
        if (string.IsNullOrWhiteSpace(tier))
        {
            return 250;
        }

        var t = tier.Trim().ToUpperInvariant();
        if (t.Contains("100K", StringComparison.Ordinal) || t.Contains("TIER_100K", StringComparison.Ordinal))
        {
            return 100_000;
        }

        if (t.Contains("10K", StringComparison.Ordinal) || t.Contains("TIER_10K", StringComparison.Ordinal))
        {
            return 10_000;
        }

        if (t.Contains("1K", StringComparison.Ordinal) || t.Contains("TIER_1K", StringComparison.Ordinal))
        {
            return 1_000;
        }

        if (t.Contains("UNLIMITED", StringComparison.Ordinal))
        {
            return int.MaxValue;
        }

        return 250;
    }

    public sealed record PushPlatformReadiness(
        string[] Platforms,
        bool IosReady,
        bool AndroidReady,
        bool PushReady,
        string? Missing);

    public static async Task<PushPlatformReadiness> LoadPushReadinessAsync(
        NpgsqlConnection connection,
        Guid organizationId,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        await using var cmd = new NpgsqlCommand("""
            select coalesce(push_platforms, array['ios','android']::text[]),
                   coalesce(android_push_ready, false),
                   apns_p8_ciphertext is not null
                       and apns_key_id is not null
                       and apns_team_id is not null
                       and apns_bundle_id is not null
            from public.branded_app_settings
            where organization_id = @org
            """, connection, transaction);
        cmd.Parameters.AddWithValue("org", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        string[] platforms = ["ios", "android"];
        var androidReady = false;
        var iosReady = false;
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            platforms = reader.GetFieldValue<string[]>(0);
            if (platforms.Length == 0)
            {
                platforms = ["ios", "android"];
            }

            androidReady = reader.GetBoolean(1);
            iosReady = reader.GetBoolean(2);
        }

        var needsIos = platforms.Contains("ios", StringComparer.Ordinal);
        var needsAndroid = platforms.Contains("android", StringComparer.Ordinal);
        var missing = new List<string>();
        if (needsIos && !iosReady)
        {
            missing.Add("iOS (upload Apple APNs key)");
        }

        if (needsAndroid && !androidReady)
        {
            missing.Add("Android (mark Firebase package ready)");
        }

        var pushReady = missing.Count == 0;
        return new PushPlatformReadiness(
            platforms,
            iosReady,
            androidReady,
            pushReady,
            pushReady ? null : string.Join("; ", missing));
    }

    public static IResult PushNotReady(PushPlatformReadiness readiness) =>
        Results.Json(
            new
            {
                error = $"Push is not ready for the platforms you selected: {readiness.Missing}.",
                pushPlatforms = readiness.Platforms,
                iosPushReady = readiness.IosReady,
                androidPushReady = readiness.AndroidReady,
                pushReady = false,
            },
            statusCode: StatusCodes.Status400BadRequest);
}
