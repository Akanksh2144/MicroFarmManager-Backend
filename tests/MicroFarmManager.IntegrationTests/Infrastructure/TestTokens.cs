using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>
/// Issues access tokens shaped like Supabase's: sub, email, role and the
/// authenticated audience, plus farm_id and membership_id once the user
/// belongs to a farm.
/// </summary>
public static class TestTokens
{
    public static string Issue(
        Guid userId,
        string email,
        Guid? farmId = null,
        Guid? membershipId = null,
        string? issuer = null)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = userId.ToString(),
            ["email"] = email,
            ["role"] = "authenticated",
        };

        if (farmId is { } farm)
        {
            claims["farm_id"] = farm.ToString();
        }

        if (membershipId is { } membership)
        {
            claims["membership_id"] = membership.ToString();
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer ?? $"{ApiFactory.SupabaseUrl}/auth/v1",
            Audience = "authenticated",
            Claims = claims,
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ApiFactory.JwtSecret)),
                SecurityAlgorithms.HmacSha256),
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }
}
