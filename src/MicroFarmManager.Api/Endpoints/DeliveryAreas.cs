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

        await using var cmd = new NpgsqlCommand("""
            select id from (
                select z.id, 1 as priority from public.delivery_zone_postal_codes p
                join public.delivery_zones z on z.id = p.zone_id
                where p.organization_id = @org_id and p.postal_code = @postal and z.is_active
                union all
                select z.id, 2 from public.service_city_pincodes sp
                join public.delivery_zone_cities c on c.city_id = sp.city_id and c.organization_id = @org_id
                join public.delivery_zones z on z.id = c.zone_id and z.organization_id = c.organization_id
                where sp.postal_code = @postal and z.is_active
            ) m
            order by priority
            limit 1
            """, conn, tx);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("postal", postal);
        return await cmd.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    public static NpgsqlParameterCollection AddText(this NpgsqlParameterCollection parameters, string name, string? value) =>
        parameters.AddTyped(name, NpgsqlDbType.Text, value);

    [GeneratedRegex("\\s+")]
    private static partial Regex Whitespace();
}
