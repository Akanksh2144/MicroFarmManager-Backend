using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Farm-to-farm referrals, for the farm's owners and managers: reading the
/// code, share link, referrals and rewards, and sending email invites.
/// Rewards are granted only by the database (create_organization for the
/// referred farm, the daily process_referrals job for the referrer).
/// </summary>
public static class ReferralEndpoints
{
    public const int MaxInvitesPerRequest = 10;

    public const int MaxInvitesPerDay = 25;

    public const string DefaultAppUrl = "https://www.microfarmmanager.com";

    private static readonly string[] LeadRoles = ["owner", "manager"];

    private const int ListLimit = 200;

    public static IEndpointRouteBuilder MapReferralEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/referrals").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", GetSummaryAsync)
            .WithName("GetReferralSummary")
            .Produces<ReferralSummaryResponse>(StatusCodes.Status200OK);

        group.MapPost("/invites", SendInvitesAsync)
            .WithName("SendReferralInvites")
            .Produces<ReferralInvitesResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        app.MapGet("/api/v1/referrals/validate/{code}", ValidateCodeAsync)
            .WithName("ValidateReferralCode")
            .AllowAnonymous()
            .Produces<ReferralCodeResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        var admin = app.MapGroup("/api/v1/admin/referrals").RequireAuthorization();

        admin.MapGet("/", ListForAdminAsync)
            .WithName("AdminListReferrals")
            .Produces<List<AdminReferralResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        admin.MapPost("/{id:guid}/reject", RejectAsync)
            .WithName("AdminRejectReferral")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    public static string ShareUrl(IConfiguration configuration, string code)
    {
        var baseUrl = configuration["App:PublicUrl"] is { Length: > 0 } url
            ? url.TrimEnd('/')
            : SupabaseInviteEmailSender.WebUrl(configuration) ?? DefaultAppUrl;
        return $"{baseUrl}/r/{code}";
    }

    private static async Task<bool> IsLeadAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid orgId, Guid userId, CancellationToken cancellationToken)
    {
        var roles = await OrganizationAuthorization.GetCallerRolesAsync(connection, transaction, orgId, userId, cancellationToken);
        return LeadRoles.Any(roles.Contains);
    }

    private static IResult LeadsOnly() =>
        OrganizationAuthorization.Forbidden("Only the farm's owners and managers can use referrals.");

    private static async Task<IResult> GetSummaryAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } callerId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        if (!await IsLeadAsync(connection, null, orgId, callerId, cancellationToken))
        {
            return LeadsOnly();
        }

        string code;
        await using (var codeCmd = new NpgsqlCommand("select public.get_or_create_referral_code(@org_id)", connection))
        {
            codeCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
            code = (string)(await codeCmd.ExecuteScalarAsync(cancellationToken))!;
        }

        ReferralSettings settings;
        await using (var settingsCmd = new NpgsqlCommand("""
            select referral_enabled, referrer_reward_days, referee_bonus_days,
                   referral_qualify_min_age_days, referral_annual_cap, referral_milestones::text
            from public.platform_settings where id = 1
            """, connection))
        await using (var reader = await settingsCmd.ExecuteReaderAsync(cancellationToken))
        {
            settings = await reader.ReadAsync(cancellationToken)
                ? new ReferralSettings(
                    reader.GetBoolean(0),
                    reader.GetInt32(1),
                    reader.GetInt32(2),
                    reader.GetInt32(3),
                    reader.GetInt32(4),
                    ReferralSummaryBuilder.ParseMilestones(reader.GetString(5)))
                : ReferralSettings.Disabled;
        }

        var referrals = new List<ReferralItem>();
        await using (var referralsCmd = new NpgsqlCommand("""
            select r.id, o.name, r.status, r.source, r.created_at, r.qualified_at, r.rewarded_at,
                   coalesce(r.rejected_reason, r.note)
            from public.referrals r
            join public.organizations o on o.id = r.referee_org_id
            where r.referrer_org_id = @org_id
            order by r.created_at desc
            limit @limit
            """, connection))
        {
            referralsCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
            referralsCmd.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, ListLimit);
            await using var reader = await referralsCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                referrals.Add(new ReferralItem(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetFieldValue<DateTimeOffset>(4),
                    reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                    reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
            }
        }

        var ledger = new List<RewardLedgerItem>();
        await using (var ledgerCmd = new NpgsqlCommand("""
            select id, kind, amount, currency, milestone_key, note, created_at, consumed_at
            from public.reward_ledger
            where organization_id = @org_id
            order by created_at desc
            limit @limit
            """, connection))
        {
            ledgerCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
            ledgerCmd.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, ListLimit);
            await using var reader = await ledgerCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                ledger.Add(new RewardLedgerItem(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3).Trim(),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetFieldValue<DateTimeOffset>(6),
                    reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7)));
            }
        }

        var invites = new List<ReferralInviteItem>();
        await using (var invitesCmd = new NpgsqlCommand("""
            select i.email, i.created_at,
                   exists (select 1 from public.referrals r
                           where r.referrer_org_id = i.organization_id and r.invited_email = i.email)
            from public.referral_invites i
            where i.organization_id = @org_id
            order by i.created_at desc
            limit @limit
            """, connection))
        {
            invitesCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
            invitesCmd.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, ListLimit);
            await using var reader = await invitesCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                invites.Add(new ReferralInviteItem(
                    reader.GetString(0),
                    reader.GetFieldValue<DateTimeOffset>(1),
                    reader.GetBoolean(2)));
            }
        }

        return Results.Ok(ReferralSummaryBuilder.Build(
            code, ShareUrl(configuration, code), settings, referrals, ledger, invites));
    }

    private static async Task<IResult> SendInvitesAsync(
        SendReferralInvitesRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var parsed = ReferralCodes.ParseInviteEmails(request.Emails);
        if (parsed.Errors.Count != 0)
        {
            return Results.ValidationProblem(parsed.Errors);
        }

        if (OrganizationAuthorization.CallerId(user) is not { } callerId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (connection, transaction) =>
        {
            if (!await IsLeadAsync(connection, transaction, orgId, callerId, cancellationToken))
            {
                return LeadsOnly();
            }

            await using (var lockCmd = EndpointHelpers.Sql(connection, transaction,
                "select pg_advisory_xact_lock(hashtextextended('referral_invites:' || @org_id::text, 0))"))
            {
                lockCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
                await lockCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            long sentToday;
            await using (var countCmd = EndpointHelpers.Sql(connection, transaction, """
                select count(*) from public.referral_invites
                where organization_id = @org_id and created_at > now() - interval '1 day'
                """))
            {
                countCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
                sentToday = (long)(await countCmd.ExecuteScalarAsync(cancellationToken))!;
            }

            if (sentToday + parsed.Emails.Count > MaxInvitesPerDay)
            {
                return Results.Problem(
                    title: "Invite limit reached",
                    detail: $"A farm can send at most {MaxInvitesPerDay} referral invites a day. Share your link instead, or try again tomorrow.",
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            // Members of this farm are skipped; inviting someone twice is a no-op.
            await using var insertCmd = EndpointHelpers.Sql(connection, transaction, """
                with candidates as (
                    select distinct unnest(@emails::text[]) as email
                ),
                inserted as (
                    insert into public.referral_invites (organization_id, email, invited_by_user_id)
                    select @org_id, c.email, @caller_id
                    from candidates c
                    where not exists (
                        select 1 from public.organization_memberships m
                        left join auth.users u on u.id = m.user_id
                        where m.organization_id = @org_id
                          and (lower(m.invited_email) = c.email or lower(u.email) = c.email))
                    on conflict (organization_id, email) do nothing
                    returning email
                )
                select array(select email from inserted order by email)
                """);
            insertCmd.Parameters.AddWithValue("emails", NpgsqlDbType.Array | NpgsqlDbType.Text, parsed.Emails.ToArray());
            insertCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId);
            insertCmd.Parameters.AddWithValue("caller_id", NpgsqlDbType.Uuid, callerId);
            var sent = (string[])(await insertCmd.ExecuteScalarAsync(cancellationToken))!;

            return Results.Ok(new ReferralInvitesResponse(
                sent,
                parsed.Emails.Except(sent, StringComparer.Ordinal).ToArray()));
        }, cancellationToken);
    }

    private static async Task<IResult> ValidateCodeAsync(
        string code,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (ReferralCodes.Normalize(code) is not { } normalized)
        {
            return EndpointHelpers.NotFound("Referral code not found.");
        }

        await using var command = dataSource.CreateCommand("select public.get_referral_by_code(@code)::text");
        command.Parameters.AddWithValue("code", NpgsqlDbType.Text, normalized);
        if (await command.ExecuteScalarAsync(cancellationToken) is not string json)
        {
            return EndpointHelpers.NotFound("Referral code not found.");
        }

        using var document = JsonDocument.Parse(json);
        return Results.Ok(new ReferralCodeResponse(
            document.RootElement.GetProperty("code").GetString()!,
            document.RootElement.GetProperty("farm_name").GetString()!));
    }

    private static async Task<IResult> ListForAdminAsync(
        ClaimsPrincipal user,
        string? status,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } callerId)
        {
            return Results.Unauthorized();
        }

        if (status is not null && !ReferralCodes.Statuses.Contains(status))
        {
            return EndpointHelpers.Invalid(nameof(status), $"Status must be one of: {string.Join(", ", ReferralCodes.Statuses)}.");
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        if (!await IsPlatformAdminAsync(connection, callerId, cancellationToken))
        {
            return AdminOnly();
        }

        await using var command = new NpgsqlCommand("""
            select r.id, referrer.name, referee.name, r.status, r.source, r.invited_email,
                   r.created_at, r.qualified_at, r.rewarded_at, coalesce(r.rejected_reason, r.note)
            from public.referrals r
            join public.organizations referrer on referrer.id = r.referrer_org_id
            join public.organizations referee on referee.id = r.referee_org_id
            where @status::text is null or r.status = @status
            order by r.created_at desc
            limit @limit
            """, connection);
        command.Parameters.AddTyped("status", NpgsqlDbType.Text, status);
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, 500);

        var rows = new List<AdminReferralResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new AdminReferralResponse(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetFieldValue<DateTimeOffset>(6),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
                reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return Results.Ok(rows);
    }

    private static async Task<IResult> RejectAsync(
        Guid id,
        RejectReferralRequest? request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } callerId)
        {
            return Results.Unauthorized();
        }

        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (connection, transaction) =>
        {
            if (!await IsPlatformAdminAsync(connection, callerId, cancellationToken, transaction))
            {
                return AdminOnly();
            }

            try
            {
                await using var command = EndpointHelpers.Sql(connection, transaction,
                    "select public.admin_reject_referral(@id, @reason)");
                command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
                command.Parameters.AddTyped("reason", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request?.Reason));
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.RaiseException)
            {
                return EndpointHelpers.NotFound("Referral not found or already rewarded.");
            }

            return Results.NoContent();
        }, cancellationToken);
    }

    private static async Task<bool> IsPlatformAdminAsync(
        NpgsqlConnection connection,
        Guid userId,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(
            "select exists (select 1 from public.platform_admins where user_id = @user_id)", connection, transaction);
        command.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static IResult AdminOnly() => Results.Problem(
        title: "Permission denied",
        detail: "Only platform admins can manage referrals.",
        statusCode: StatusCodes.Status403Forbidden);
}

/// <summary>Request parsing that does not need the database.</summary>
public static partial class ReferralCodes
{
    public static readonly string[] Statuses = ["pending", "qualified", "rewarded", "rejected"];

    /// <summary>Upper-cased with spaces and dashes removed; null when blank or implausibly long.</summary>
    public static string? Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var normalized = SeparatorPattern().Replace(code, string.Empty).ToUpperInvariant();
        return normalized.Length is 0 or > 32 ? null : normalized;
    }

    public static string? NormalizeSource(string? source) =>
        source?.Trim().ToLowerInvariant() is "link" or "code" ? source.Trim().ToLowerInvariant() : null;

    public static (List<string> Emails, Dictionary<string, string[]> Errors) ParseInviteEmails(IEnumerable<string>? emails)
    {
        var errors = new Dictionary<string, string[]>();
        var normalized = (emails ?? [])
            .Select(e => e?.Trim().ToLowerInvariant() ?? string.Empty)
            .Where(e => e.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (normalized.Count == 0)
        {
            errors["Emails"] = ["Add at least one email address."];
        }
        else if (normalized.Count > ReferralEndpoints.MaxInvitesPerRequest)
        {
            errors["Emails"] = [$"Send at most {ReferralEndpoints.MaxInvitesPerRequest} invites at a time."];
        }
        else if (normalized.FirstOrDefault(e => e.Length > 255 || !EmailPattern().IsMatch(e)) is { } bad)
        {
            errors["Emails"] = [$"{bad} is not a valid email address."];
        }

        return (normalized, errors);
    }

    [GeneratedRegex(@"[\s-]+")]
    private static partial Regex SeparatorPattern();

    [GeneratedRegex("^[a-z0-9._%+-]+@[a-z0-9.-]+\\.[a-z]{2,}$")]
    private static partial Regex EmailPattern();
}

public sealed record ReferralSettings(
    bool Enabled,
    int ReferrerRewardDays,
    int RefereeBonusDays,
    int QualifyMinAgeDays,
    int AnnualCap,
    IReadOnlyList<ReferralMilestoneRule> Milestones)
{
    public static ReferralSettings Disabled { get; } = new(false, 0, 0, 0, 0, []);
}

public sealed record ReferralMilestoneRule(
    string Key,
    int Threshold,
    int Days,
    string? Badge,
    int? LifetimeDiscountPercent,
    string? Label);

public sealed record ReferralItem(
    Guid Id,
    string FarmName,
    string Status,
    string Source,
    DateTimeOffset CreatedAt,
    DateTimeOffset? QualifiedAt,
    DateTimeOffset? RewardedAt,
    string? Note);

public sealed record RewardLedgerItem(
    Guid Id,
    string Kind,
    int Amount,
    string? Currency,
    string? MilestoneKey,
    string? Note,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ConsumedAt);

public sealed record ReferralInviteItem(string Email, DateTimeOffset CreatedAt, bool Joined);

public static class ReferralSummaryBuilder
{
    public static IReadOnlyList<ReferralMilestoneRule> ParseMilestones(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var rules = new List<ReferralMilestoneRule>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("key", out var key) || key.GetString() is not { Length: > 0 } keyText
                || !element.TryGetProperty("threshold", out var threshold) || !threshold.TryGetInt32(out var thresholdValue))
            {
                continue;
            }

            rules.Add(new ReferralMilestoneRule(
                keyText,
                thresholdValue,
                element.TryGetProperty("days", out var days) && days.TryGetInt32(out var d) ? Math.Max(d, 0) : 0,
                element.TryGetProperty("badge", out var badge) ? badge.GetString() : null,
                element.TryGetProperty("lifetime_discount_percent", out var discount) && discount.TryGetInt32(out var p) ? p : null,
                element.TryGetProperty("label", out var label) ? label.GetString() : null));
        }

        return rules.OrderBy(r => r.Threshold).ToList();
    }

    public static ReferralSummaryResponse Build(
        string code,
        string shareUrl,
        ReferralSettings settings,
        IReadOnlyList<ReferralItem> referrals,
        IReadOnlyList<RewardLedgerItem> ledger,
        IReadOnlyList<ReferralInviteItem> invites)
    {
        int Count(string status) => referrals.Count(r => r.Status == status);
        var qualifiedCount = Count("qualified") + Count("rewarded");

        var reachedAt = ledger
            .Where(l => l.Kind == "milestone" && l.MilestoneKey is not null)
            .GroupBy(l => l.MilestoneKey!)
            .ToDictionary(g => g.Key, g => g.Min(l => l.CreatedAt), StringComparer.Ordinal);

        var milestones = settings.Milestones
            .Select(m => new ReferralMilestoneResponse(
                m.Key,
                m.Label ?? $"{m.Threshold} farms referred",
                m.Threshold,
                m.Days,
                m.Badge,
                m.LifetimeDiscountPercent,
                reachedAt.ContainsKey(m.Key),
                reachedAt.TryGetValue(m.Key, out var at) ? at : null))
            .ToList();

        var credit = ledger
            .Where(l => l.Kind == "credit" && l.ConsumedAt is null && l.Currency is not null)
            .GroupBy(l => l.Currency!)
            .Select(g => new ReferralCreditBalance(g.Key, g.Sum(l => l.Amount)))
            .OrderBy(c => c.Currency, StringComparer.Ordinal)
            .ToList();

        return new ReferralSummaryResponse(
            code,
            shareUrl,
            settings.Enabled,
            new ReferralRulesResponse(
                settings.ReferrerRewardDays,
                settings.RefereeBonusDays,
                settings.QualifyMinAgeDays,
                settings.AnnualCap),
            new ReferralCountsResponse(
                Count("pending"), Count("qualified"), Count("rewarded"), Count("rejected"), referrals.Count),
            qualifiedCount,
            ledger.Where(l => l.Kind is "subscription_days" or "milestone").Sum(l => l.Amount),
            credit,
            milestones,
            milestones.FirstOrDefault(m => !m.Reached),
            milestones.Where(m => m.Reached && m.Badge is not null).Select(m => m.Badge!).ToArray(),
            milestones.Where(m => m.Reached).Max(m => m.LifetimeDiscountPercent),
            referrals,
            ledger.Select(l => new RewardResponse(l.Id, l.Kind, l.Amount, l.Currency, l.Note, l.CreatedAt, l.ConsumedAt)).ToList(),
            invites);
    }
}

public sealed record SendReferralInvitesRequest(string[]? Emails);

/// <param name="Sent">Invites created now; each gets one email.</param>
/// <param name="Skipped">Already invited, or already a member of this farm.</param>
public sealed record ReferralInvitesResponse(string[] Sent, string[] Skipped);

public sealed record ReferralCodeResponse(string Code, string FarmName);

public sealed record RejectReferralRequest(string? Reason);

public sealed record ReferralRulesResponse(
    int ReferrerRewardDays,
    int RefereeBonusDays,
    int QualifyMinAgeDays,
    int AnnualCap);

public sealed record ReferralCountsResponse(int Pending, int Qualified, int Rewarded, int Rejected, int Total);

/// <param name="Amount">Minor currency units (cents, paise).</param>
public sealed record ReferralCreditBalance(string Currency, int Amount);

public sealed record ReferralMilestoneResponse(
    string Key,
    string Label,
    int Threshold,
    int Days,
    string? Badge,
    int? LifetimeDiscountPercent,
    bool Reached,
    DateTimeOffset? ReachedAt);

/// <param name="Amount">Days for subscription_days and milestone rows, minor currency units for credit.</param>
public sealed record RewardResponse(
    Guid Id,
    string Kind,
    int Amount,
    string? Currency,
    string? Note,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ConsumedAt);

/// <param name="QualifiedCount">Referrals that met the activity rule, rewarded or over the annual cap.</param>
/// <param name="DaysEarned">Free days from referral rewards and milestones, including a referred farm's welcome bonus.</param>
/// <param name="Credit">Unspent credit per currency; spent once billing is live.</param>
public sealed record ReferralSummaryResponse(
    string Code,
    string ShareUrl,
    bool Enabled,
    ReferralRulesResponse Rules,
    ReferralCountsResponse Counts,
    int QualifiedCount,
    int DaysEarned,
    List<ReferralCreditBalance> Credit,
    List<ReferralMilestoneResponse> Milestones,
    ReferralMilestoneResponse? NextMilestone,
    string[] Badges,
    int? LifetimeDiscountPercent,
    IReadOnlyList<ReferralItem> Referrals,
    List<RewardResponse> Rewards,
    IReadOnlyList<ReferralInviteItem> Invites);

public sealed record AdminReferralResponse(
    Guid Id,
    string ReferrerName,
    string RefereeName,
    string Status,
    string Source,
    string? InvitedEmail,
    DateTimeOffset CreatedAt,
    DateTimeOffset? QualifiedAt,
    DateTimeOffset? RewardedAt,
    string? Note);
