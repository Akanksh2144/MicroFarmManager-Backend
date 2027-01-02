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

    /// <summary>
    /// Android is on as soon as the branded app is approved. iOS uses the APNs
    /// key already on the shared Firebase project. Farms do not upload a key.
    /// </summary>
    public static readonly string[] PushPlatforms = ["android", "ios"];

    public static string AppScope(Guid organizationId) => $"branded:{organizationId:D}";

    /// <summary>
    /// A branded-app token the campaign worker will send to. Needs @scope,
    /// @platforms, and @stale_days. Consent is the branded app account only.
    /// </summary>
    public static string PushTokenEligibleSql(string userIdExpression) => $"""
        exists (
            select 1
            from public.app_device_tokens t
            join public.app_accounts consent
              on consent.user_id = t.user_id and consent.app_id = t.app_scope
            where t.user_id = {userIdExpression}
              and t.app_scope = @scope
              and t.platform = any(@platforms)
              and t.invalidated_at is null
              and t.permission = 'granted'
              and t.last_seen_at >= now() - make_interval(days => @stale_days)
              and consent.marketing_consent_at is not null
              and consent.marketing_opted_out_at is null
        )
        """;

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

    /// <summary>
    /// Push (and push+WhatsApp) need an approved branded app. WhatsApp-only does not.
    /// </summary>
    public static bool ChannelRequiresBrandedApp(string? channelMode)
    {
        var channel = channelMode?.Trim().ToLowerInvariant() ?? "";
        return channel is "push" or "both";
    }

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

        if (t.Contains("2K", StringComparison.Ordinal))
        {
            return 2_000;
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

    /// <summary>
    /// Campaigns target iOS and Android tokens. The stored APNs key and the
    /// Android ready flag are not required; one shared Firebase project delivers both.
    /// </summary>
    public static Task<PushPlatformReadiness> LoadPushReadinessAsync(
        NpgsqlConnection connection,
        Guid organizationId,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        _ = connection;
        _ = organizationId;
        _ = cancellationToken;
        _ = transaction;
        return Task.FromResult(new PushPlatformReadiness(
            ["ios", "android"],
            IosReady: true,
            AndroidReady: true,
            PushReady: true,
            Missing: null));
    }
}
