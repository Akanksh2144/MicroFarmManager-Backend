using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Facility and storage-location resolution shared by the inventory and
/// packaging endpoints. Each helper runs on the caller's transaction and
/// returns either the resolved id or the ProblemDetails to send back.
/// </summary>
internal static class InventoryLedger
{
    public const string DefaultLocationCode = "main-01";

    public static async Task<(Guid FacilityId, IResult? Error)> ResolveFacilityAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        FacilityAccessScope scope,
        Guid? requested,
        CancellationToken cancellationToken)
    {
        if (requested is { } facilityId && facilityId != Guid.Empty)
        {
            await using var check = EndpointHelpers.Sql(connection, transaction,
                "select is_active from public.facilities where id = @id and organization_id = @org_id");
            check.Parameters.AddTyped("id", NpgsqlDbType.Uuid, facilityId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            var active = await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (active is not bool isActive)
            {
                return (Guid.Empty, EndpointHelpers.Invalid("FacilityId", "Facility not found."));
            }

            if (!scope.Allows(facilityId))
            {
                return (Guid.Empty, EndpointHelpers.FacilityForbidden());
            }

            return isActive
                ? (facilityId, null)
                : (Guid.Empty, EndpointHelpers.Invalid("FacilityId", "Facility is inactive."));
        }

        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select id from public.facilities
            where organization_id = @org_id and is_active and (@all or id = any(@ids))
            order by is_primary desc, created_at
            limit 1
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("all", NpgsqlDbType.Boolean, scope.AllFacilities)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, scope.FacilityIds);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is Guid id
            ? (id, null)
            : (Guid.Empty, Results.Problem(
                title: "No active facility",
                detail: "An active facility you can access is required to record inventory.",
                statusCode: StatusCodes.Status409Conflict));
    }

    /// <summary>
    /// The requested location, or the facility's first active location. A
    /// facility without one gets the default <c>main-01</c> location, reusing
    /// (and reactivating) an existing row with that code.
    /// </summary>
    public static async Task<(Guid LocationId, IResult? Error)> ResolveLocationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid facilityId,
        Guid? requested,
        CancellationToken cancellationToken)
    {
        if (requested is { } locationId && locationId != Guid.Empty)
        {
            await using var check = EndpointHelpers.Sql(connection, transaction,
                "select facility_id, is_active from public.inventory_locations where id = @id and organization_id = @org_id");
            check.Parameters.AddTyped("id", NpgsqlDbType.Uuid, locationId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await check.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (Guid.Empty, EndpointHelpers.Invalid("LocationId", "Location not found."));
            }

            if (reader.GetGuid(0) != facilityId)
            {
                return (Guid.Empty, EndpointHelpers.Invalid("LocationId", "The location belongs to a different facility."));
            }

            return reader.GetBoolean(1)
                ? (locationId, null)
                : (Guid.Empty, EndpointHelpers.Invalid("LocationId", "Location is inactive."));
        }

        await using (var first = EndpointHelpers.Sql(connection, transaction, """
            select id from public.inventory_locations
            where organization_id = @org_id and facility_id = @facility_id and is_active
            order by display_order, created_at
            limit 1
            """))
        {
            first.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId);
            if (await first.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is Guid existing)
            {
                return (existing, null);
            }
        }

        await using var upsert = EndpointHelpers.Sql(connection, transaction, """
            insert into public.inventory_locations (organization_id, facility_id, name, code, location_type)
            values (@org_id, @facility_id, 'Main Storage', @code, 'shelf')
            on conflict (facility_id, code) do update set is_active = true
            returning id
            """);
        upsert.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId)
            .AddTyped("code", NpgsqlDbType.Varchar, DefaultLocationCode);
        return ((Guid)(await upsert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!, null);
    }
}
