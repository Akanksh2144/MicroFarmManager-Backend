using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// Read-only access tokens for AI assistants. A token acts as the member who created
/// it, carrying the same sub, membership_id and farm_id claims as a Supabase session,
/// so tenant resolution, permission checks and facility scopes apply unchanged. It is
/// accepted on /mcp only: every other route keeps requiring a Supabase session.
/// </summary>
public static class McpTokens
{
    public const string Scheme = "McpToken";
    public const string Policy = "McpRead";
    public const string Prefix = "mfm_ro_";
    public const string TokenIdClaim = "mcp_token_id";
    public const string ScopeClaim = "scope";
    public const string ReadScope = "read";

    public static readonly PathString Path = new("/mcp");

    private const string SelectorScheme = "SupabaseOrMcpToken";
    private const int SecretLength = 32;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static string Generate() => Prefix + RandomNumberGenerator.GetString(Alphabet, SecretLength);

    public static bool IsWellFormed(string token) =>
        token.Length == Prefix.Length + SecretLength
        && token.StartsWith(Prefix, StringComparison.Ordinal)
        && token.AsSpan(Prefix.Length).IndexOfAnyExcept(Alphabet) < 0;

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>What Settings shows to tell tokens apart: the prefix and the first four secret characters.</summary>
    public static string DisplayPrefix(string token) => token[..(Prefix.Length + 4)];

    public static string? FromHeader(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        const string bearer = "Bearer ";
        if (!header.StartsWith(bearer, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = header[bearer.Length..].Trim();
        return token.StartsWith(Prefix, StringComparison.Ordinal) ? token : null;
    }

    public static IServiceCollection AddMcpTokenAuthentication(this IServiceCollection services)
    {
        services
            .AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, McpTokenAuthenticationHandler>(Scheme, null)
            .AddPolicyScheme(SelectorScheme, null, options =>
                options.ForwardDefaultSelector = context =>
                    context.Request.Path.StartsWithSegments(CalendarFeeds.Path) ? CalendarFeeds.Scheme
                    : PosDevices.FromHeader(context.Request) is not null ? PosDevices.Scheme
                    : FromHeader(context.Request) is null ? JwtBearerDefaults.AuthenticationScheme
                    : Scheme);

        services.Configure<AuthenticationOptions>(options =>
        {
            options.DefaultScheme = SelectorScheme;
            options.DefaultAuthenticateScheme = SelectorScheme;
            options.DefaultChallengeScheme = SelectorScheme;
        });

        services.AddAuthorizationBuilder().AddPolicy(Policy, policy => policy
            .AddAuthenticationSchemes(Scheme)
            .RequireAuthenticatedUser()
            .RequireClaim(TokenIdClaim)
            .RequireClaim(ScopeClaim, ReadScope));

        return services;
    }
}

public sealed class McpTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    NpgsqlDataSource dataSource)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = McpTokens.FromHeader(Request);
        if (token is null)
        {
            return AuthenticateResult.NoResult();
        }

        if (!Request.Path.StartsWithSegments(McpTokens.Path))
        {
            return AuthenticateResult.Fail("MCP access tokens only work on /mcp.");
        }

        if (!McpTokens.IsWellFormed(token))
        {
            return AuthenticateResult.Fail("Malformed MCP access token.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(Context.RequestAborted);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select t.id, t.organization_id, t.membership_id, m.user_id,
                   t.last_used_at is null or t.last_used_at < now() - interval '1 minute'
            from public.mcp_tokens t
            join public.organization_memberships m on m.id = t.membership_id and m.organization_id = t.organization_id
            where t.token_hash = @hash
              and t.revoked_at is null
              and (t.expires_at is null or t.expires_at > now())
              and m.status = 'active'
              and m.user_id is not null
            """;
        cmd.Parameters.AddWithValue("hash", NpgsqlDbType.Bytea, McpTokens.Hash(token));
        Guid tokenId, organizationId, membershipId, userId;
        bool touch;
        await using (var reader = await cmd.ExecuteReaderAsync(Context.RequestAborted))
        {
            if (!await reader.ReadAsync(Context.RequestAborted))
            {
                return AuthenticateResult.Fail("This MCP access token is not valid, was revoked or has expired.");
            }

            (tokenId, organizationId, membershipId, userId, touch) =
                (reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetBoolean(4));
        }

        if (touch)
        {
            await using var update = conn.CreateCommand();
            update.CommandText = "update public.mcp_tokens set last_used_at = now() where id = @id";
            update.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, tokenId);
            await update.ExecuteNonQueryAsync(Context.RequestAborted);
        }

        var identity = new ClaimsIdentity(
            [
                new Claim("sub", userId.ToString()),
                new Claim("membership_id", membershipId.ToString()),
                new Claim("farm_id", organizationId.ToString()),
                new Claim(McpTokens.TokenIdClaim, tokenId.ToString()),
                new Claim(McpTokens.ScopeClaim, McpTokens.ReadScope),
            ],
            Scheme.Name,
            "sub",
            "role");
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer realm=\"MicroFarm Manager MCP\"";
        return Task.CompletedTask;
    }
}
