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
/// How a POS device signs in: with a secret it got once, when the owner typed its code in Settings. It belongs to one
/// counter of one brand and to nobody in particular, so there is no <c>sub</c>. It's accepted under /api/v1/pos only,
/// and nothing else is accepted there: a stolen tablet can sell, and can't open orders, reports or settings.
/// </summary>
public static class PosDevices
{
    public const string Scheme = "PosDevice";
    public const string Policy = "PosDevice";
    public const string Prefix = "mfm_pos_";
    public const string DeviceIdClaim = "pos_device_id";
    public const string CounterIdClaim = "pos_counter_id";

    /// <summary>Only while the brand has POS switched on.</summary>
    private const string SwitchedOnClaim = "pos_on";

    public static readonly PathString Path = new("/api/v1/pos");

    private const int SecretLength = 32;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static string Generate() => Prefix + RandomNumberGenerator.GetString(Alphabet, SecretLength);

    public static bool IsWellFormed(string token) =>
        token.Length == Prefix.Length + SecretLength
        && token.StartsWith(Prefix, StringComparison.Ordinal)
        && token.AsSpan(Prefix.Length).IndexOfAnyExcept(Alphabet) < 0;

    /// <summary>What we keep of a secret, as the database writes it.</summary>
    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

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

    public static (Guid Device, Guid Counter) Of(ClaimsPrincipal user) =>
        (Guid.Parse(user.FindFirstValue(DeviceIdClaim)!), Guid.Parse(user.FindFirstValue(CounterIdClaim)!));

    /// <summary>
    /// Refuses everything while the brand has POS switched off. The usual module check asks what a member may use, and a
    /// device isn't one.
    /// </summary>
    public static RouteGroupBuilder RequirePosSwitchedOn(this RouteGroupBuilder group)
    {
        group.AddEndpointFilter(async (context, next) => context.HttpContext.User.HasClaim(claim => claim.Type == SwitchedOnClaim)
            ? await next(context)
            : PermissionAuthorizationExtensions.ModuleOff(Modules.Pos));
        return group;
    }

    internal static Claim SwitchedOn() => new(SwitchedOnClaim, "true");

    public static IServiceCollection AddPosDeviceAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, PosDeviceAuthenticationHandler>(Scheme, null);
        services.AddAuthorizationBuilder().AddPolicy(Policy, policy => policy
            .AddAuthenticationSchemes(Scheme)
            .RequireAuthenticatedUser()
            .RequireClaim(DeviceIdClaim));
        return services;
    }
}

public sealed class PosDeviceAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    NpgsqlDataSource dataSource)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = PosDevices.FromHeader(Request);
        if (token is null)
        {
            return AuthenticateResult.NoResult();
        }

        if (!Request.Path.StartsWithSegments(PosDevices.Path))
        {
            return AuthenticateResult.Fail("A POS device can only sell.");
        }

        if (!PosDevices.IsWellFormed(token))
        {
            return AuthenticateResult.Fail("Malformed POS device token.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(Context.RequestAborted);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select d.id, d.organization_id, d.counter_id, d.last_seen_at is null or d.last_seen_at < now() - interval '1 minute',
                   exists (select 1 from private.organization_module_codes(d.organization_id) as code where code = @module)
            from public.pos_devices d
            join public.pos_counters c on c.id = d.counter_id and c.organization_id = d.organization_id
            join public.organizations o on o.id = d.organization_id
            where d.token_hash = @hash and d.switched_off_at is null and c.archived_at is null and o.status = 'active'
            """;
        cmd.Parameters.AddWithValue("hash", NpgsqlDbType.Text, PosDevices.Hash(token));
        cmd.Parameters.AddWithValue("module", NpgsqlDbType.Text, Modules.Pos);
        Guid deviceId, organizationId, counterId;
        bool touch, switchedOn;
        await using (var reader = await cmd.ExecuteReaderAsync(Context.RequestAborted))
        {
            if (!await reader.ReadAsync(Context.RequestAborted))
            {
                return AuthenticateResult.Fail("This device isn't set up, or was switched off.");
            }

            (deviceId, organizationId, counterId, touch, switchedOn) =
                (reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetBoolean(3), reader.GetBoolean(4));
        }

        if (touch)
        {
            await using var update = conn.CreateCommand();
            update.CommandText = "update public.pos_devices set last_seen_at = now() where id = @id and organization_id = @org_id";
            update.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, deviceId);
            update.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, organizationId);
            await update.ExecuteNonQueryAsync(Context.RequestAborted);
        }

        var identity = new ClaimsIdentity(
            [
                new Claim("farm_id", organizationId.ToString()),
                new Claim(PosDevices.DeviceIdClaim, deviceId.ToString()),
                new Claim(PosDevices.CounterIdClaim, counterId.ToString()),
            ],
            Scheme.Name,
            PosDevices.DeviceIdClaim,
            "role");
        if (switchedOn)
        {
            identity.AddClaim(PosDevices.SwitchedOn());
        }

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer realm=\"POS\"";
        return Task.CompletedTask;
    }
}
