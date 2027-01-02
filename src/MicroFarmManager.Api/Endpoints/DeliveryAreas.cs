using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Which of a brand's delivery areas a pincode falls in.</summary>
public static partial class DeliveryAreas
{
    /// <summary>Pincodes compared the way people type them: no spaces, upper case.</summary>
    public static string? NormalizePostalCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var compact = Whitespace().Replace(value, string.Empty).ToUpperInvariant();
        return compact.Length == 0 ? null : compact;
    }

    /// <summary>The farm's active delivery area for a pincode, if any.</summary>
    public static async Task<Guid?> MatchZoneAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid orgId, string? postalCode, CancellationToken cancellationToken)
    {
        if (NormalizePostalCode(postalCode) is not { } postal)
        {
            return null;
        }

        await using var cmd = new NpgsqlCommand("select private.delivery_zone_for(@org_id, @postal)", conn, tx);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("postal", postal);
        return await cmd.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    public static NpgsqlParameterCollection AddText(this NpgsqlParameterCollection parameters, string name, string? value) =>
        parameters.AddTyped(name, NpgsqlDbType.Text, value);

    [GeneratedRegex("\\s+")]
    private static partial Regex Whitespace();
}
