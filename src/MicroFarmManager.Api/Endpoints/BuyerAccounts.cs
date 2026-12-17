using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Security;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Who a signed-in buyer is inside their business.</summary>
public sealed record BuyerMembership(Guid MemberId, Guid BusinessId, string BusinessName, string Role, Guid[] LocationIds, string SupplierChoice)
{
    public bool IsAdmin => Role == BuyerAccess.Roles.Admin;
}

/// <summary>
/// What each buyer role may do. Admins run everything; outlet managers order, pay and approve
/// for their outlets, and pick farms for them when the business lets outlets choose; staff
/// order; accounts pay. An empty outlet list means every outlet.
/// </summary>
public static partial class BuyerAccess
{
    public static class Roles
    {
        public const string Admin = "admin";
        public const string OutletManager = "outlet_manager";
        public const string Staff = "staff";
        public const string Accounts = "accounts";

        public static readonly string[] All = [Admin, OutletManager, Staff, Accounts];
    }

    public static class SupplierChoices
    {
        public const string Hq = "hq";
        public const string Outlets = "outlets";

        public static readonly string[] All = [Hq, Outlets];
    }

    public static bool Covers(IReadOnlyCollection<Guid> memberLocations, Guid locationId) =>
        memberLocations.Count == 0 || memberLocations.Contains(locationId);

    public static bool CanChooseFarms(string role, string supplierChoice) =>
        role == Roles.Admin || (role == Roles.OutletManager && supplierChoice == SupplierChoices.Outlets);

    public static bool CanRequestFor(string role, string supplierChoice, IReadOnlyCollection<Guid> memberLocations, IEnumerable<Guid> requested) =>
        role == Roles.Admin
        || (CanChooseFarms(role, supplierChoice) && requested.All(id => Covers(memberLocations, id)));

    public static bool CanEditLocation(string role, IReadOnlyCollection<Guid> memberLocations, Guid locationId) =>
        role == Roles.Admin || (role == Roles.OutletManager && Covers(memberLocations, locationId));

    /// <summary>Outlet managers and staff work at specific outlets; admins and accounts see all of them.</summary>
    public static bool NeedsOutlets(string role) => role is Roles.OutletManager or Roles.Staff;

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

    public static async Task<BuyerMembership?> LoadAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return null;
        }

        if (await LoadActiveAsync(conn, tx, userId, cancellationToken) is { } member)
        {
            return member;
        }

        // Invites match the caller's confirmed email in auth.users, never a token claim.
        await using var accept = new NpgsqlCommand($"""
            with accepted as (
                update public.buyer_business_members set user_id = @user_id, status = 'active'
                where id = (
                    select i.id from public.buyer_business_members i
                    join auth.users u on u.id = @user_id
                    where i.status = 'invited' and u.email_confirmed_at is not null
                      and lower(i.invited_email) = lower(u.email)
                    order by i.created_at
                    limit 1
                )
                returning *
            )
            {MemberSelect.Replace("public.buyer_business_members m", "accepted m", StringComparison.Ordinal)}
            """, conn, tx);
        accept.Parameters.AddWithValue("user_id", userId);
        try
        {
            return await ReadAsync(accept, cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return null;
        }
    }

    private const string MemberSelect = """
        select m.id, m.business_id, b.name, m.role, m.location_ids, b.supplier_choice
        from public.buyer_business_members m
        join public.buyer_businesses b on b.id = m.business_id
        """;

    /// <summary>The user's active membership, without accepting invites: for work done on a member's behalf.</summary>
    public static async Task<BuyerMembership?> LoadActiveAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"{MemberSelect} where m.user_id = @user_id and m.status = 'active'", conn, tx);
        cmd.Parameters.AddWithValue("user_id", userId);
        return await ReadAsync(cmd, cancellationToken);
    }

    private static async Task<BuyerMembership?> ReadAsync(NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new BuyerMembership(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetFieldValue<Guid[]>(4),
            reader.GetString(5));
    }

    public static IResult NoBusiness() => Results.Problem(
        "Set up your business first.",
        statusCode: StatusCodes.Status404NotFound,
        title: "No business yet");

    public static IResult NotAllowed(string detail) => Results.Problem(detail, statusCode: StatusCodes.Status403Forbidden, title: "Not allowed");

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
