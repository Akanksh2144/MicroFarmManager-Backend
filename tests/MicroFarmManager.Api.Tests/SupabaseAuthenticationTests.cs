using System.Text;
using MicroFarmManager.Api.Security;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class SupabaseAuthenticationTests
{
    private const string ProjectUrl = "https://example.supabase.co";
    private const string SigningSecret = "unit-test-signing-secret-0123456789ab";

    [Fact]
    public void AppsCustomAuthHostIsAcceptedAlongsideTheProjectUrl()
    {
        var issuers = SupabaseAuthentication.Issuers(ProjectUrl);

        Assert.Equal(
            [
                "https://example.supabase.co/auth/v1",
                "https://auth.microfarmmanager.com/auth/v1",
            ],
            issuers);
    }

    [Fact]
    public void MatchingAuthUrlDoesNotDuplicateTheIssuer()
    {
        var issuers = SupabaseAuthentication.Issuers(
            "https://auth.microfarmmanager.com",
            "https://auth.microfarmmanager.com/");

        Assert.Equal(["https://auth.microfarmmanager.com/auth/v1"], issuers);
    }

    [Fact]
    public async Task ATokenFromTheCustomAuthHostValidatesAgainstTheProjectUrl()
    {
        var token = AccessToken($"{SupabaseAuthentication.DefaultAuthUrl}/auth/v1");
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(
            token,
            SupabaseAuthentication.TokenParameters(ProjectUrl, SigningSecret));

        Assert.True(result.IsValid, result.Exception?.Message);
        Assert.Equal("https://auth.microfarmmanager.com/auth/v1", result.SecurityToken.Issuer);
    }

    [Fact]
    public async Task ATokenFromTheProjectHostStillValidates()
    {
        var token = AccessToken($"{ProjectUrl}/auth/v1");
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(
            token,
            SupabaseAuthentication.TokenParameters(ProjectUrl, SigningSecret));

        Assert.True(result.IsValid, result.Exception?.Message);
    }

    [Fact]
    public async Task AnUnknownIssuerIsRejected()
    {
        var token = AccessToken("https://other.example/auth/v1");
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(
            token,
            SupabaseAuthentication.TokenParameters(ProjectUrl, SigningSecret));

        Assert.False(result.IsValid);
        Assert.IsType<SecurityTokenInvalidIssuerException>(result.Exception);
    }

    private static string AccessToken(string issuer)
    {
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = "authenticated",
            Claims = new Dictionary<string, object> { ["sub"] = Guid.NewGuid().ToString() },
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningSecret)),
                SecurityAlgorithms.HmacSha256),
        });
    }
}
