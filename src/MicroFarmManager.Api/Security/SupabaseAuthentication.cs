using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// Validates Supabase-issued access tokens. The API trusts Supabase Auth as the
/// identity provider; every business rule still lives here, not in PostgREST/RLS.
/// </summary>
public static class SupabaseAuthentication
{
    public const string RealtimeStreamPath = "/api/v1/realtime/stream";

    /// <summary>
    /// Where the apps sign in. Access tokens carry this host as <c>iss</c> even
    /// when <c>Supabase:Url</c> is the project URL used for JWKS and admin calls.
    /// </summary>
    public const string DefaultAuthUrl = "https://auth.microfarmmanager.com";

    public static IServiceCollection AddSupabaseAuthentication(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var supabaseUrl = configuration["Supabase:Url"];
        if (string.IsNullOrWhiteSpace(supabaseUrl))
        {
            throw new InvalidOperationException(
                "Supabase:Url is not configured. Set the Supabase__Url environment variable.");
        }

        var projectIssuer = AuthIssuer(supabaseUrl);
        var issuers = Issuers(supabaseUrl, configuration["Supabase:AuthUrl"]);
        var jwtSecret = JwtSecretPolicy.Resolve(configuration["Supabase:JwtSecret"], environment.IsDevelopment());

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<RealtimeTicketStore>();

        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.RequireHttpsMetadata = true;
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuers = issuers,
                    IssuerValidator = (issuer, _, _) => ValidateIssuer(issuer, issuers),
                    ValidateAudience = true,
                    ValidAudience = "authenticated",
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ClockSkew = TimeSpan.FromMinutes(2),
                    NameClaimType = "sub",
                    RoleClaimType = "role",
                };

                if (jwtSecret is not null)
                {
                    // Local development and tests only; JwtSecretPolicy rejects weak secrets elsewhere.
                    options.TokenValidationParameters.IssuerSigningKey =
                        new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret));
                    options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.HmacSha256];
                }
                else
                {
                    // Current Supabase projects publish asymmetric signing keys (JWKS).
                    options.ConfigurationManager = new SupabaseJwksConfigurationManager(
                        $"{projectIssuer}/.well-known/jwks.json", projectIssuer);
                    options.TokenValidationParameters.ValidAlgorithms =
                        [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.EcdsaSha256];
                }

                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        if (!HttpMethods.IsGet(context.Request.Method)
                            || !context.Request.Path.Equals(RealtimeStreamPath, StringComparison.OrdinalIgnoreCase))
                        {
                            return Task.CompletedTask;
                        }

                        var ticket = context.Request.Query["ticket"].ToString();
                        if (!string.IsNullOrEmpty(ticket))
                        {
                            var principal = context.HttpContext.RequestServices
                                .GetRequiredService<RealtimeTicketStore>()
                                .Redeem(ticket);
                            if (principal is null)
                            {
                                context.Fail("Invalid or expired realtime ticket.");
                            }
                            else
                            {
                                context.Principal = principal;
                                context.Success();
                            }

                            return Task.CompletedTask;
                        }

                        return Task.CompletedTask;
                    },
                    OnAuthenticationFailed = context =>
                    {
                        // Never log the token itself.
                        var logger = context.HttpContext.RequestServices
                            .GetRequiredService<ILoggerFactory>()
                            .CreateLogger(typeof(SupabaseAuthentication));
                        logger.LogWarning(
                            "Rejected access token on {Method} {Path}: {FailureType} {FailureMessage}. Token issuer {TokenIssuer}, expected {ExpectedIssuers}.",
                            context.Request.Method,
                            context.Request.Path.Value,
                            context.Exception.GetType().Name,
                            context.Exception.Message,
                            ReadUnverifiedIssuer(context.Request.Headers.Authorization.ToString()),
                            string.Join(", ", issuers));
                        return Task.CompletedTask;
                    }
                };
            });

        services.AddAuthorization();

        return services;
    }

    /// <summary>
    /// Project Auth URL plus the custom host the apps actually sign in at, when they differ.
    /// </summary>
    internal static IReadOnlyList<string> Issuers(string supabaseUrl, string? authUrl = null)
    {
        var project = AuthIssuer(supabaseUrl);
        var auth = AuthIssuer(string.IsNullOrWhiteSpace(authUrl) ? DefaultAuthUrl : authUrl);
        return string.Equals(project, auth, StringComparison.OrdinalIgnoreCase)
            ? [project]
            : [project, auth];
    }

    internal static string AuthIssuer(string url) => $"{url.TrimEnd('/')}/auth/v1";

    internal static TokenValidationParameters TokenParameters(
        string supabaseUrl,
        string signingSecret,
        string? authUrl = null)
    {
        var issuers = Issuers(supabaseUrl, authUrl);
        return new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = issuers,
            IssuerValidator = (issuer, _, _) => ValidateIssuer(issuer, issuers),
            ValidateAudience = true,
            ValidAudience = "authenticated",
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ClockSkew = TimeSpan.FromMinutes(2),
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingSecret)),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            NameClaimType = "sub",
            RoleClaimType = "role",
        };
    }

    private static string ValidateIssuer(string issuer, IReadOnlyList<string> allowed)
    {
        foreach (var candidate in allowed)
        {
            if (string.Equals(candidate, issuer, StringComparison.Ordinal))
            {
                return issuer;
            }
        }

        throw new SecurityTokenInvalidIssuerException(
            $"IDX10205: Issuer '{issuer}' is invalid. Allowed: {string.Join(", ", allowed)}.");
    }

    /// <summary>
    /// Reads the <c>iss</c> claim of a rejected token for diagnostics only. IdentityModel
    /// redacts claim values in its exception messages, which hides issuer mismatches.
    /// </summary>
    private static string ReadUnverifiedIssuer(string authorizationHeader)
    {
        const string prefix = "Bearer ";
        if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return "(none)";
        }

        try
        {
            return new JsonWebToken(authorizationHeader[prefix.Length..].Trim()).Issuer ?? "(none)";
        }
        catch (ArgumentException)
        {
            return "(unreadable)";
        }
    }

    /// <summary>
    /// Feeds JwtBearer with signing keys from Supabase's JWKS endpoint. Needed
    /// because Supabase Auth does not publish a full OIDC discovery document.
    /// </summary>
    private sealed class SupabaseJwksConfigurationManager : IConfigurationManager<OpenIdConnectConfiguration>
    {
        private readonly ConfigurationManager<JsonWebKeySet> _keys;
        private readonly string _issuer;

        public SupabaseJwksConfigurationManager(string jwksAddress, string issuer)
        {
            _issuer = issuer;
            _keys = new ConfigurationManager<JsonWebKeySet>(
                jwksAddress,
                new JsonWebKeySetRetriever(),
                new HttpDocumentRetriever { RequireHttps = !IsLoopback(jwksAddress) });
        }

        // A local `supabase start` stack serves its JWKS over plain http on loopback.
        private static bool IsLoopback(string address) =>
            Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.IsLoopback;

        public async Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel)
        {
            var keySet = await _keys.GetConfigurationAsync(cancel);
            var configuration = new OpenIdConnectConfiguration { Issuer = _issuer };
            foreach (var key in keySet.GetSigningKeys())
            {
                configuration.SigningKeys.Add(key);
            }

            return configuration;
        }

        public void RequestRefresh() => _keys.RequestRefresh();
    }

    private sealed class JsonWebKeySetRetriever : IConfigurationRetriever<JsonWebKeySet>
    {
        public async Task<JsonWebKeySet> GetConfigurationAsync(
            string address,
            IDocumentRetriever retriever,
            CancellationToken cancel)
        {
            var document = await retriever.GetDocumentAsync(address, cancel);
            return new JsonWebKeySet(document);
        }
    }
}
