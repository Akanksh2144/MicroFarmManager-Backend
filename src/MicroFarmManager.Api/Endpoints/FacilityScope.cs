using MicroFarmManager.Infrastructure.Tenancy;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The facilities the caller may see, mirroring <c>has_facility_access</c>:
/// a membership with <c>all_facilities_access</c> sees every facility,
/// otherwise only those listed in <c>facility_access</c>. The API bypasses RLS,
/// so facility-bound reads and writes must filter through this.
/// </summary>
public sealed record FacilityScope(bool AllFacilities, Guid[] Ids)
{
    public static readonly FacilityScope None = new(false, []);

    public bool Allows(Guid facilityId) => AllFacilities || Ids.Contains(facilityId);

    public static async Task<FacilityScope> LoadAsync(
        NpgsqlDataSource dataSource,
        CallerAccess caller,
        CancellationToken cancellationToken)
    {
        if (caller.Membership is not { } membership)
        {
            return None;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select m.all_facilities_access,
                   coalesce(array_agg(fa.facility_id) filter (where fa.facility_id is not null), '{}')
            from public.organization_memberships m
            left join public.facility_access fa
              on fa.membership_id = m.id and fa.organization_id = m.organization_id
            where m.id = @membership_id and m.status = 'active'
            group by m.id, m.all_facilities_access;
            """;
        command.Parameters.AddWithValue("membership_id", NpgsqlDbType.Uuid, membership.MembershipId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new FacilityScope(reader.GetBoolean(0), reader.GetFieldValue<Guid[]>(1))
            : None;
    }
}
