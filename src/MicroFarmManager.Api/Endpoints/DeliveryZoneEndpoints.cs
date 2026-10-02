using System.Globalization;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Where a farm delivers: delivery areas made of pincodes, each with its own days, order cutoff,
/// minimum order and fee, served from one facility. A pincode belongs to at most one area.
/// </summary>
public static class DeliveryZoneEndpoints
{
    private const int MaxPostalCodes = 2000;

    public sealed record ZoneRequest(
        string? Name,
        Guid? FacilityId,
        List<short>? DeliveryDays,
        short? CutoffDaysBefore,
        string? CutoffTime,
        decimal? MinimumOrderAmount,
        decimal? DeliveryFee,
        decimal? FreeDeliveryAbove,
        bool? ClearFreeDeliveryAbove,
        List<string>? PostalCodes,
        bool? IsActive);

    public static IEndpointRouteBuilder MapDeliveryZoneEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/delivery-zones").RequireAuthorization().RequireActiveMember();
        group.MapGet("/", ListAsync).WithName("ListDeliveryZones").RequirePermission("customers:view", "customers:manage", "orders:view");
        group.MapGet("/match", MatchAsync).WithName("MatchDeliveryZone").RequirePermission("customers:view", "customers:manage", "orders:view");
        group.MapPost("/", CreateAsync).WithName("CreateDeliveryZone").RequirePermission("customers:manage");
        group.MapPatch("/{id:guid}", UpdateAsync).WithName("UpdateDeliveryZone").RequirePermission("customers:manage");
        group.MapDelete("/{id:guid}", DeleteAsync).WithName("DeleteDeliveryZone").RequirePermission("customers:manage");
        return app;
    }

    private static async Task<IResult> ListAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        return Results.Ok(await LoadAsync(conn, null, tenant.FarmId.Value, null, cancellationToken));
    }

    private static async Task<IResult> MatchAsync(
        string? postalCode,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (BuyerAccess.NormalizePostalCode(postalCode) is null)
        {
            return EndpointHelpers.Invalid(nameof(postalCode), "Enter a pincode.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var zoneId = await BuyerAccess.MatchZoneAsync(conn, null, tenant.FarmId.Value, postalCode, cancellationToken);
        if (zoneId is null)
        {
            return Results.Ok(new { zoneId = (Guid?)null, name = (string?)null });
        }

        var zone = (await LoadAsync(conn, null, tenant.FarmId.Value, zoneId, cancellationToken)).Single();
        return Results.Ok(new { zoneId, name = zone.Name });
    }

    private static async Task<IResult> CreateAsync(
        [FromBody] ZoneRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (EndpointHelpers.TrimOrNull(request.Name) is null)
        {
            return EndpointHelpers.Invalid("name", "Name the area, e.g. West Hyderabad.");
        }

        return await SaveAsync(null, request, tenant.FarmId.Value, dataSource, cancellationToken);
    }

    private static Task<IResult> UpdateAsync(
        Guid id,
        [FromBody] ZoneRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        SaveAsync(id, request, tenant.FarmId.Value, dataSource, cancellationToken);

    private static async Task<IResult> SaveAsync(Guid? id, ZoneRequest request, Guid orgId, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var (error, values) = Validate(request);
        if (error is not null)
        {
            return error;
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        if (request.FacilityId is { } facilityId)
        {
            await using var facility = EndpointHelpers.Sql(conn, tx, "select 1 from public.facilities where id = @id and organization_id = @org_id and is_active");
            facility.Parameters.AddWithValue("id", facilityId);
            facility.Parameters.AddWithValue("org_id", orgId);
            if (await facility.ExecuteScalarAsync(cancellationToken) is null)
            {
                return EndpointHelpers.Invalid("facilityId", "Pick one of your active facilities.");
            }
        }

        if (values!.PostalCodes is { } codes)
        {
            await using var taken = EndpointHelpers.Sql(conn, tx, """
                select p.postal_code, z.name from public.delivery_zone_postal_codes p
                join public.delivery_zones z on z.id = p.zone_id
                where p.organization_id = @org_id and p.postal_code = any(@codes) and (@id::uuid is null or p.zone_id <> @id)
                order by p.postal_code
                limit 5
                """);
            taken.Parameters.AddWithValue("org_id", orgId);
            taken.Parameters.AddWithValue("codes", codes);
            taken.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id);
            var clashes = new List<string>();
            await using (var reader = await taken.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    clashes.Add($"{reader.GetString(0)} is in {reader.GetString(1)}");
                }
            }

            if (clashes.Count > 0)
            {
                return EndpointHelpers.Invalid("postalCodes", $"A pincode can be in one area only: {string.Join("; ", clashes)}.");
            }
        }

        Guid zoneId;
        try
        {
            if (id is null)
            {
                await using var insert = EndpointHelpers.Sql(conn, tx, """
                    insert into public.delivery_zones
                        (organization_id, facility_id, name, delivery_days, cutoff_days_before, cutoff_time,
                         minimum_order_amount, delivery_fee, free_delivery_above, is_active)
                    select @org_id,
                           coalesce(@facility_id, (select f.id from public.facilities f
                                                   where f.organization_id = @org_id and f.is_active
                                                   order by f.is_primary desc, f.created_at limit 1)),
                           @name, coalesce(@days, '{}'), coalesce(@cutoff_days, 1), coalesce(@cutoff_time, '18:00'),
                           coalesce(@minimum, 0), coalesce(@fee, 0), @free_above, coalesce(@active, true)
                    returning id
                    """);
                Bind(insert.Parameters, orgId, request, values);
                zoneId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
            }
            else
            {
                await using var update = EndpointHelpers.Sql(conn, tx, """
                    update public.delivery_zones
                    set facility_id = coalesce(@facility_id, facility_id),
                        name = coalesce(@name, name),
                        delivery_days = coalesce(@days, delivery_days),
                        cutoff_days_before = coalesce(@cutoff_days, cutoff_days_before),
                        cutoff_time = coalesce(@cutoff_time, cutoff_time),
                        minimum_order_amount = coalesce(@minimum, minimum_order_amount),
                        delivery_fee = coalesce(@fee, delivery_fee),
                        free_delivery_above = case when @clear_free then null else coalesce(@free_above, free_delivery_above) end,
                        is_active = coalesce(@active, is_active)
                    where id = @id and organization_id = @org_id
                    returning id
                    """);
                Bind(update.Parameters, orgId, request, values);
                update.Parameters.AddWithValue("id", id.Value);
                update.Parameters.AddWithValue("clear_free", request.ClearFreeDeliveryAbove == true);
                if (await update.ExecuteScalarAsync(cancellationToken) is not Guid found)
                {
                    return EndpointHelpers.NotFound("No delivery area with that id.");
                }

                zoneId = found;
            }

            if (values.PostalCodes is { } replace)
            {
                await using var replaceCodes = EndpointHelpers.Sql(conn, tx, """
                    with removed as (
                        delete from public.delivery_zone_postal_codes where zone_id = @zone_id and not (postal_code = any(@codes))
                    )
                    insert into public.delivery_zone_postal_codes (zone_id, organization_id, postal_code)
                    select @zone_id, @org_id, code from unnest(@codes) as code
                    on conflict (organization_id, postal_code) do nothing
                    """);
                replaceCodes.Parameters.AddWithValue("zone_id", zoneId);
                replaceCodes.Parameters.AddWithValue("org_id", orgId);
                replaceCodes.Parameters.AddWithValue("codes", replace);
                await replaceCodes.ExecuteNonQueryAsync(cancellationToken);

                await using var join = EndpointHelpers.Sql(conn, tx, """
                    update public.customer_locations
                    set delivery_zone_id = @zone_id, updated_at = now()
                    where organization_id = @org_id
                      and status = 'active'
                      and delivery_zone_id is distinct from @zone_id
                      and upper(regexp_replace(postal_code, '\s', '', 'g')) = any(@codes)
                    """);
                join.Parameters.AddWithValue("zone_id", zoneId);
                join.Parameters.AddWithValue("org_id", orgId);
                join.Parameters.AddWithValue("codes", replace);
                await join.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return exception.ConstraintName == "uq_zone_postal_codes_org"
                ? EndpointHelpers.Invalid("postalCodes", "One of these pincodes is already in another area.")
                : EndpointHelpers.Invalid("name", "You already have an area with that name.");
        }
        catch (PostgresException exception)
        {
            return EndpointHelpers.DatabaseProblem(exception);
        }

        var zone = (await LoadAsync(conn, tx, orgId, zoneId, cancellationToken)).Single();
        await tx.CommitAsync(cancellationToken);
        return id is null ? Results.Created($"/api/v1/delivery-zones/{zoneId}", zone) : Results.Ok(zone);
    }

    private static async Task<IResult> DeleteAsync(
        Guid id,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "delete from public.delivery_zones where id = @id and organization_id = @org_id";
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 0
            ? EndpointHelpers.NotFound("No delivery area with that id.")
            : Results.NoContent();
    }

    private sealed record ZoneValues(short[]? Days, TimeOnly? CutoffTime, string[]? PostalCodes);

    private static (IResult? Error, ZoneValues? Values) Validate(ZoneRequest request)
    {
        if (request.Name is not null && (EndpointHelpers.TrimOrNull(request.Name) is not { } name || name.Length > 100))
        {
            return (EndpointHelpers.Invalid("name", "Name the area in under 100 characters."), null);
        }

        short[]? days = null;
        if (request.DeliveryDays is { } given)
        {
            days = given.Distinct().Order().ToArray();
            if (days.Any(d => d is < 0 or > 6))
            {
                return (EndpointHelpers.Invalid("deliveryDays", "Delivery days are 0 (Sunday) to 6 (Saturday)."), null);
            }
        }

        if (request.CutoffDaysBefore is < 0 or > 7)
        {
            return (EndpointHelpers.Invalid("cutoffDaysBefore", "Order cutoff is 0 to 7 days before delivery."), null);
        }

        TimeOnly? cutoff = null;
        if (EndpointHelpers.TrimOrNull(request.CutoffTime) is { } time)
        {
            if (!TimeOnly.TryParseExact(time, ["HH:mm", "H:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                return (EndpointHelpers.Invalid("cutoffTime", "Cutoff time is HH:mm, e.g. 18:00."), null);
            }

            cutoff = parsed;
        }

        if (request.MinimumOrderAmount is < 0 || request.DeliveryFee is < 0 || request.FreeDeliveryAbove is < 0)
        {
            return (EndpointHelpers.Invalid("minimumOrderAmount", "Amounts cannot be negative."), null);
        }

        string[]? codes = null;
        if (request.PostalCodes is { } rawCodes)
        {
            codes = rawCodes.Select(BuyerAccess.NormalizePostalCode).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToArray();
            if (codes.Length > MaxPostalCodes)
            {
                return (EndpointHelpers.Invalid("postalCodes", $"An area can have up to {MaxPostalCodes} pincodes."), null);
            }

            if (codes.FirstOrDefault(c => c.Length > 20) is { } tooLong)
            {
                return (EndpointHelpers.Invalid("postalCodes", $"{tooLong} is not a pincode."), null);
            }
        }

        return (null, new ZoneValues(days, cutoff, codes));
    }

    private static void Bind(NpgsqlParameterCollection parameters, Guid orgId, ZoneRequest request, ZoneValues values)
    {
        parameters.AddWithValue("org_id", orgId);
        parameters.AddTyped("facility_id", NpgsqlDbType.Uuid, request.FacilityId);
        parameters.AddText("name", EndpointHelpers.TrimOrNull(request.Name));
        parameters.AddTyped("days", NpgsqlDbType.Array | NpgsqlDbType.Smallint, values.Days);
        parameters.AddTyped("cutoff_days", NpgsqlDbType.Smallint, request.CutoffDaysBefore);
        parameters.AddTyped("cutoff_time", NpgsqlDbType.Time, values.CutoffTime);
        parameters.AddTyped("minimum", NpgsqlDbType.Numeric, request.MinimumOrderAmount);
        parameters.AddTyped("fee", NpgsqlDbType.Numeric, request.DeliveryFee);
        parameters.AddTyped("free_above", NpgsqlDbType.Numeric, request.FreeDeliveryAbove);
        parameters.AddTyped("active", NpgsqlDbType.Boolean, request.IsActive);
    }

    public static async Task<List<DeliveryZoneResponse>> LoadAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid orgId, Guid? zoneId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select z.id, z.name, z.facility_id, f.name, z.delivery_days, z.cutoff_days_before, to_char(z.cutoff_time, 'HH24:MI'),
                   z.minimum_order_amount, z.delivery_fee, z.free_delivery_above, z.is_active,
                   coalesce((select array_agg(p.postal_code order by p.postal_code) from public.delivery_zone_postal_codes p where p.zone_id = z.id), '{}'),
                   (select count(*) from public.customer_locations l where l.delivery_zone_id = z.id and l.status = 'active'),
                   (select count(*) from public.customer_locations l
                    where l.delivery_zone_id = z.id and l.status = 'active'
                      and not exists (select 1 from public.delivery_zone_postal_codes p
                                      where p.zone_id = z.id and p.postal_code = upper(regexp_replace(l.postal_code, '\s', '', 'g'))))
            from public.delivery_zones z
            join public.facilities f on f.id = z.facility_id
            where z.organization_id = @org_id and (@zone_id::uuid is null or z.id = @zone_id)
            order by z.is_active desc, z.name
            """, conn, tx);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddTyped("zone_id", NpgsqlDbType.Uuid, zoneId);
        var zones = new List<DeliveryZoneResponse>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            zones.Add(new DeliveryZoneResponse(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetGuid(2),
                reader.GetString(3),
                reader.GetFieldValue<short[]>(4),
                reader.GetInt16(5),
                reader.GetString(6),
                reader.GetDecimal(7),
                reader.GetDecimal(8),
                reader.IsDBNull(9) ? null : reader.GetDecimal(9),
                reader.GetBoolean(10),
                reader.GetFieldValue<string[]>(11),
                reader.GetInt64(12),
                reader.GetInt64(13)));
        }

        return zones;
    }
}

/// <param name="OutletsOutsideArea">Outlets served in this area whose pincode the area no longer covers.</param>
public sealed record DeliveryZoneResponse(
    Guid Id,
    string Name,
    Guid FacilityId,
    string FacilityName,
    short[] DeliveryDays,
    short CutoffDaysBefore,
    string CutoffTime,
    decimal MinimumOrderAmount,
    decimal DeliveryFee,
    decimal? FreeDeliveryAbove,
    bool IsActive,
    string[] PostalCodes,
    long OutletCount,
    long OutletsOutsideArea);
