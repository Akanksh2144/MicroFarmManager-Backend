using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// Personal calendar links. Calendar apps can't send headers, so the token is the
/// last path segment of /calendar/{token}.ics. Like an MCP token it signs in as its
/// member with the sub, membership_id and farm_id claims, and it works on /calendar
/// only.
/// </summary>
public static class CalendarFeeds
{
    public const string Scheme = "CalendarFeed";
    public const string Policy = "CalendarFeedRead";
    public const string Prefix = "mfm_cal_";
    public const string FeedIdClaim = "calendar_feed_id";
    public const string Extension = ".ics";

    public static readonly PathString Path = new("/calendar");

    private const int SecretLength = 32;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static string Generate() => Prefix + RandomNumberGenerator.GetString(Alphabet, SecretLength);

    public static bool IsWellFormed(string token) =>
        token.Length == Prefix.Length + SecretLength
        && token.StartsWith(Prefix, StringComparison.Ordinal)
        && token.AsSpan(Prefix.Length).IndexOfAnyExcept(Alphabet) < 0;

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public static string DisplayPrefix(string token) => token[..(Prefix.Length + 4)];

    public static string? FromPath(HttpRequest request)
    {
        if (!request.Path.StartsWithSegments(Path, out var rest) || !rest.HasValue)
        {
            return null;
        }

        var segment = rest.Value!.TrimStart('/');
        if (segment.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            segment = segment[..^Extension.Length];
        }

        return segment.Length == 0 || segment.Contains('/') ? null : segment;
    }

    public static IServiceCollection AddCalendarFeedAuthentication(this IServiceCollection services)
    {
        services
            .AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, CalendarFeedAuthenticationHandler>(Scheme, null);

        services.AddAuthorizationBuilder().AddPolicy(Policy, policy => policy
            .AddAuthenticationSchemes(Scheme)
            .RequireAuthenticatedUser()
            .RequireClaim(FeedIdClaim));

        return services;
    }
}

public sealed class CalendarFeedAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    NpgsqlDataSource dataSource)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = CalendarFeeds.FromPath(Request);
        if (token is null)
        {
            return AuthenticateResult.NoResult();
        }

        if (!CalendarFeeds.IsWellFormed(token))
        {
            return AuthenticateResult.Fail("Malformed calendar link.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(Context.RequestAborted);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select f.id, f.organization_id, f.membership_id, m.user_id,
                   f.last_fetched_at is null or f.last_fetched_at < now() - interval '5 minutes'
            from public.calendar_feeds f
            join public.organization_memberships m on m.id = f.membership_id and m.organization_id = f.organization_id
            where f.token_hash = @hash
              and f.revoked_at is null
              and m.status = 'active'
              and m.user_id is not null
            """;
        cmd.Parameters.AddWithValue("hash", NpgsqlDbType.Bytea, CalendarFeeds.Hash(token));
        Guid feedId, organizationId, membershipId, userId;
        bool touch;
        await using (var reader = await cmd.ExecuteReaderAsync(Context.RequestAborted))
        {
            if (!await reader.ReadAsync(Context.RequestAborted))
            {
                return AuthenticateResult.Fail("This calendar link was turned off or reset.");
            }

            (feedId, organizationId, membershipId, userId, touch) =
                (reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetBoolean(4));
        }

        if (touch)
        {
            await using var update = conn.CreateCommand();
            update.CommandText = "update public.calendar_feeds set last_fetched_at = now() where id = @id";
            update.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, feedId);
            await update.ExecuteNonQueryAsync(Context.RequestAborted);
        }

        var identity = new ClaimsIdentity(
            [
                new Claim("sub", userId.ToString()),
                new Claim("membership_id", membershipId.ToString()),
                new Claim("farm_id", organizationId.ToString()),
                new Claim(CalendarFeeds.FeedIdClaim, feedId.ToString()),
            ],
            Scheme.Name,
            "sub",
            "role");
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    /// <summary>Unknown and revoked links get 404, so a link's existence isn't confirmed to whoever holds it.</summary>
    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status404NotFound;
        Response.ContentType = "text/plain; charset=utf-8";
        await Response.WriteAsync("This calendar link was turned off or reset. Get a new one in MicroFarm Manager under Settings > Integrations.");
    }
}
