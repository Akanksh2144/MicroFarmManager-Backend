using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Reference data the grow loop depends on: facilities, crops, varieties and
/// recipes. Every write stamps the tenant from the token; reads are already
/// filtered by the DbContext.
/// </summary>
public static class CatalogEndpoints
{
    public static IEndpointRouteBuilder MapCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        MapFacilities(app);
        MapCrops(app);
        MapVarieties(app);
        MapRecipes(app);

        app.MapGet("/api/v1/reference/enums", () => Results.Ok(new
        {
            traySizes = PgEnum.Labels<TraySize>(),
            growingMedia = PgEnum.Labels<GrowingMedium>(),
            cropCategories = PgEnum.Labels<CropCategory>(),
            batchStatuses = PgEnum.Labels<BatchStatus>(),
            recipeTypes = PgEnum.Labels<RecipeType>(),
            customerTypes = PgEnum.Labels<CustomerType>(),
            paymentTerms = PgEnum.Labels<PaymentTermsType>(),
            orderStatuses = PgEnum.Labels<SalesOrderStatus>(),
            fulfillmentStatuses = PgEnum.Labels<OrderFulfillmentStatus>(),
            paymentStatuses = PgEnum.Labels<OrderPaymentStatus>(),
        }))
        .WithName("ListReferenceEnums")
        .RequireAuthorization();

        return app;
    }

    private static void MapFacilities(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/facilities").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            var allFacilities = scope.AllFacilities;
            var allowed = scope.FacilityIds;
            var facilities = await db.Facilities
                .AsNoTracking()
                .Where(facility => allFacilities || allowed.Contains(facility.Id))
                .OrderByDescending(facility => facility.IsPrimary)
                .ThenBy(facility => facility.Name)
                .Select(facility => FacilityResponse.From(facility))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(facilities);
        })
        .WithName("ListFacilities")
        .RequirePermission(FacilityViewPermissions);

        group.MapPost("/", async (
            CreateFacilityRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Name is required.");
            }

            if (string.IsNullOrWhiteSpace(request.Code))
            {
                return EndpointHelpers.Invalid(nameof(request.Code), "Code is required.");
            }

            if (request.Country is not { Length: 2 })
            {
                return EndpointHelpers.Invalid(nameof(request.Country), "Country must be a 2-letter ISO code.");
            }

            var timezone = string.IsNullOrWhiteSpace(request.Timezone) ? "UTC" : request.Timezone.Trim();
            if (!FarmCalendar.IsKnownTimeZone(timezone))
            {
                return EndpointHelpers.Invalid(nameof(request.Timezone), "Timezone must be a valid IANA timezone.");
            }

            var facility = new FacilityRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                Name = request.Name.Trim(),
                Code = request.Code.Trim(),
                AddressLine1 = request.AddressLine1,
                AddressLine2 = request.AddressLine2,
                City = request.City,
                StateProvince = request.StateProvince,
                PostalCode = request.PostalCode,
                Country = request.Country.ToUpperInvariant(),
                Timezone = timezone,
                IsPrimary = request.IsPrimary,
            };

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            if (facility.IsPrimary)
            {
                await DemotePrimaryFacilitiesAsync(db, facility.OrganizationId, cancellationToken);
            }

            db.Facilities.Add(facility);

            var result = await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/facilities/{facility.Id}", FacilityResponse.From(facility)),
                cancellationToken).ConfigureAwait(false);
            if (result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status201Created })
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return result;
        })
        .WithName("CreateFacility")
        .RequirePermission("facilities:manage");

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateFacilityRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            CancellationToken cancellationToken) =>
        {
            var facility = await db.Facilities
                .FirstOrDefaultAsync(f => f.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (facility is null)
            {
                return EndpointHelpers.NotFound("Facility not found.");
            }

            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            if (!scope.Allows(facility.Id))
            {
                return EndpointHelpers.FacilityForbidden();
            }

            if (request.Name is not null) facility.Name = request.Name.Trim();
            if (request.Code is not null) facility.Code = request.Code.Trim();
            if (request.Country is not null && request.Country.Length == 2) facility.Country = request.Country.ToUpperInvariant();
            if (request.Timezone is not null)
            {
                if (!FarmCalendar.IsKnownTimeZone(request.Timezone.Trim()))
                {
                    return EndpointHelpers.Invalid(nameof(request.Timezone), "Timezone must be a valid IANA timezone.");
                }

                facility.Timezone = request.Timezone.Trim();
            }
            var addressChanged = AddressChanged(facility.AddressLine1, request.AddressLine1)
                || AddressChanged(facility.AddressLine2, request.AddressLine2)
                || AddressChanged(facility.City, request.City)
                || AddressChanged(facility.StateProvince, request.StateProvince)
                || AddressChanged(facility.PostalCode, request.PostalCode);
            if (request.AddressLine1 is not null) facility.AddressLine1 = request.AddressLine1.Trim();
            if (request.AddressLine2 is not null) facility.AddressLine2 = request.AddressLine2.Trim();
            if (request.City is not null) facility.City = request.City.Trim();
            if (request.StateProvince is not null) facility.StateProvince = request.StateProvince.Trim();
            if (request.PostalCode is not null) facility.PostalCode = request.PostalCode.Trim();
            if (addressChanged && !facility.PickupIsOverride)
            {
                facility.PickupLatitude = null;
                facility.PickupLongitude = null;
                facility.PickupLabel = null;
            }
            if (request.IsPrimary == false && facility.IsPrimary)
            {
                return EndpointHelpers.Invalid(nameof(request.IsPrimary), "Mark another facility as primary instead.");
            }

            var makePrimary = request.IsPrimary == true && !facility.IsPrimary;
            if (request.IsActive.HasValue) facility.IsActive = request.IsActive.Value;
            if (!facility.IsActive && (facility.IsPrimary || makePrimary))
            {
                return EndpointHelpers.Invalid(nameof(request.IsActive), "The primary facility cannot be deactivated.");
            }

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            if (makePrimary)
            {
                await DemotePrimaryFacilitiesAsync(db, facility.OrganizationId, cancellationToken);
                facility.IsPrimary = true;
            }

            var result = await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(FacilityResponse.From(facility)),
                cancellationToken).ConfigureAwait(false);
            if (result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK })
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return result;
        })
        .WithName("UpdateFacility")
        .RequirePermission("facilities:manage");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            CancellationToken cancellationToken) =>
        {
            var facility = await db.Facilities
                .FirstOrDefaultAsync(f => f.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (facility is null)
            {
                return EndpointHelpers.NotFound("Facility not found.");
            }

            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            if (!scope.Allows(facility.Id))
            {
                return EndpointHelpers.FacilityForbidden();
            }

            if (facility.IsPrimary)
            {
                return Results.Problem(
                    title: "Primary facility",
                    detail: "Cannot delete the primary facility. Mark another facility as primary first.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            db.Facilities.Remove(facility);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.NoContent(),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("DeleteFacility")
        .RequirePermission("facilities:manage");

        group.MapGet("/zones", async (
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            Guid? facilityId,
            CancellationToken cancellationToken) =>
        {
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                select
                    z.id,
                    z.facility_id,
                    f.name as facility_name,
                    z.name,
                    z.code,
                    z.zone_type::text,
                    z.environment_type::text,
                    z.target_temp_celsius,
                    z.target_humidity_percent,
                    z.target_co2_ppm,
                    z.target_dli,
                    z.display_order,
                    z.is_active,
                    (select count(*) from public.racks r where r.zone_id = z.id and r.is_active) as racks_count,
                    coalesce((select sum(s.tray_capacity) from public.shelves s where s.zone_id = z.id and s.is_active), 0)::bigint as total_tray_capacity
                from public.facility_zones z
                join public.facilities f on f.id = z.facility_id
                where z.organization_id = @org_id
                  and (@facility_id is null or z.facility_id = @facility_id)
                  and (@all_facilities or z.facility_id = any(@allowed))
                order by z.display_order, z.name;
            """;
            cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
            cmd.Parameters.AddWithValue("facility_id", NpgsqlDbType.Uuid, (object?)facilityId ?? DBNull.Value);
            cmd.Parameters.AddTyped("all_facilities", NpgsqlDbType.Boolean, scope.AllFacilities)
                .AddTyped("allowed", NpgsqlDbType.Array | NpgsqlDbType.Uuid, scope.FacilityIds);

            var zones = new List<ZoneResponse>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                zones.Add(new ZoneResponse(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetDecimal(7),
                    reader.IsDBNull(8) ? null : reader.GetDecimal(8),
                    reader.IsDBNull(9) ? null : reader.GetInt32(9),
                    reader.IsDBNull(10) ? null : reader.GetDecimal(10),
                    reader.GetInt32(11),
                    reader.GetBoolean(12),
                    reader.GetInt64(13),
                    reader.GetInt64(14)));
            }
            return Results.Ok(zones);
        })
        .WithName("ListFacilityZones")
        .RequirePermission(FacilityViewPermissions);

        group.MapPost("/zones", async (
            CreateZoneRequest request,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] ITenantContext tenant,
            ClaimsPrincipal user,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
                return EndpointHelpers.Invalid(nameof(request.Name), "Zone name is required.");
            if (request.FacilityId == Guid.Empty)
                return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility is required.");

            var zoneId = Guid.NewGuid();
            var code = EndpointHelpers.ToCode(string.IsNullOrWhiteSpace(request.Code) ? request.Name : request.Code);
            if (!EndpointHelpers.IsValidCode(code))
            {
                return EndpointHelpers.Invalid(nameof(request.Code), "Code must be 2-50 lowercase letters, numbers, hyphens or underscores.");
            }

            var rackCount = request.RacksCount ?? 1;
            if (rackCount is < 1 or > 100)
            {
                return EndpointHelpers.Invalid(nameof(request.RacksCount), "Racks must be between 1 and 100.");
            }

            if (request.TotalTraySlots is < 1)
            {
                return EndpointHelpers.Invalid(nameof(request.TotalTraySlots), "Tray slots must be greater than zero.");
            }

            if (!TryZoneType(request.ZoneType, out var zoneType))
            {
                return EndpointHelpers.Invalid(nameof(request.ZoneType), $"Zone type must be one of: {string.Join(", ", ZoneTypes)}.");
            }

            if (!TryEnvironmentType(request.EnvironmentType, out var envType))
            {
                return EndpointHelpers.Invalid(nameof(request.EnvironmentType), $"Environment type must be one of: {string.Join(", ", EnvironmentTypes)}.");
            }

            var totalSlots = request.TotalTraySlots ?? rackCount * 16;
            if (totalSlots < rackCount)
            {
                return EndpointHelpers.Invalid(nameof(request.TotalTraySlots), "Each rack needs at least one tray slot.");
            }

            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            if (!scope.Allows(request.FacilityId))
            {
                return EndpointHelpers.FacilityForbidden();
            }

            var userId = OrganizationAuthorization.CallerId(user);
            return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, transaction) =>
            {
                await using (var facilityCheck = conn.CreateCommand())
                {
                    facilityCheck.Transaction = transaction;
                    facilityCheck.CommandText = "select exists (select 1 from public.facilities where id = @id and organization_id = @org_id)";
                    facilityCheck.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, request.FacilityId);
                    facilityCheck.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
                    if (await facilityCheck.ExecuteScalarAsync(cancellationToken) is not true)
                    {
                        return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility not found.");
                    }
                }

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    insert into public.facility_zones (
                        id, organization_id, facility_id, name, code, zone_type, environment_type,
                        target_temp_celsius, target_humidity_percent, target_co2_ppm, target_dli,
                        display_order, is_active, created_at, updated_at, updated_by_user_id
                    ) values (
                        @id, @org_id, @facility_id, @name, @code, @zone_type::zone_type, @env_type::environment_type,
                        @target_temp, @target_rh, @co2, @dli,
                        0, true, now(), now(), @user_id
                    );
                """;
                cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, zoneId);
                cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
                cmd.Parameters.AddWithValue("facility_id", NpgsqlDbType.Uuid, request.FacilityId);
                cmd.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, request.Name.Trim());
                cmd.Parameters.AddWithValue("code", NpgsqlDbType.Varchar, code);
                cmd.Parameters.AddWithValue("zone_type", NpgsqlDbType.Text, zoneType);
                cmd.Parameters.AddWithValue("env_type", NpgsqlDbType.Text, envType);
                cmd.Parameters.AddWithValue("target_temp", NpgsqlDbType.Numeric, (object?)request.TargetTempCelsius ?? DBNull.Value);
                cmd.Parameters.AddWithValue("target_rh", NpgsqlDbType.Numeric, (object?)request.TargetHumidityPercent ?? DBNull.Value);
                cmd.Parameters.AddWithValue("co2", NpgsqlDbType.Integer, (object?)request.TargetCo2Ppm ?? DBNull.Value);
                cmd.Parameters.AddWithValue("dli", NpgsqlDbType.Numeric, (object?)request.TargetDli ?? DBNull.Value);
                cmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, (object?)userId ?? DBNull.Value);

                await cmd.ExecuteNonQueryAsync(cancellationToken);

                // Split the requested slots exactly across racks; the first racks take the remainder.
                for (int r = 1; r <= rackCount; r++)
                {
                    var traySlotsPerRack = totalSlots / rackCount + (r <= totalSlots % rackCount ? 1 : 0);
                    var rackId = Guid.NewGuid();
                    var rackCode = $"{code}-r{r}";
                    await using var rackCmd = conn.CreateCommand();
                    rackCmd.Transaction = transaction;
                    rackCmd.CommandText = """
                        insert into public.racks (id, organization_id, facility_id, zone_id, name, code, rack_type, display_order, is_active, created_at, updated_at)
                        values (@id, @org_id, @facility_id, @zone_id, @name, @code, 'vertical_rack', @display_order, true, now(), now());
                    """;
                    rackCmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, rackId);
                    rackCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
                    rackCmd.Parameters.AddWithValue("facility_id", NpgsqlDbType.Uuid, request.FacilityId);
                    rackCmd.Parameters.AddWithValue("zone_id", NpgsqlDbType.Uuid, zoneId);
                    rackCmd.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, $"Rack {r}");
                    rackCmd.Parameters.AddWithValue("code", NpgsqlDbType.Varchar, rackCode);
                    rackCmd.Parameters.AddWithValue("display_order", NpgsqlDbType.Integer, r);
                    await rackCmd.ExecuteNonQueryAsync(cancellationToken);

                    await using var shelfCmd = conn.CreateCommand();
                    shelfCmd.Transaction = transaction;
                    shelfCmd.CommandText = """
                        insert into public.shelves (id, organization_id, facility_id, zone_id, rack_id, tier_number, name, code, tray_capacity, has_lights, display_order, is_active, created_at, updated_at)
                        values (@id, @org_id, @facility_id, @zone_id, @rack_id, 1, 'Level 1', @code, @cap, true, 1, true, now(), now());
                    """;
                    shelfCmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, Guid.NewGuid());
                    shelfCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
                    shelfCmd.Parameters.AddWithValue("facility_id", NpgsqlDbType.Uuid, request.FacilityId);
                    shelfCmd.Parameters.AddWithValue("zone_id", NpgsqlDbType.Uuid, zoneId);
                    shelfCmd.Parameters.AddWithValue("rack_id", NpgsqlDbType.Uuid, rackId);
                    shelfCmd.Parameters.AddWithValue("code", NpgsqlDbType.Varchar, $"{rackCode}-s1");
                    shelfCmd.Parameters.AddWithValue("cap", NpgsqlDbType.Integer, traySlotsPerRack);
                    await shelfCmd.ExecuteNonQueryAsync(cancellationToken);
                }

                return Results.Created($"/api/v1/facilities/zones/{zoneId}", new { id = zoneId, name = request.Name });
            }, cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateFacilityZone")
        .RequirePermission("facilities:manage");

        group.MapPatch("/zones/{id:guid}", async (
            Guid id,
            [FromBody] JsonElement body,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (body.ValueKind != JsonValueKind.Object)
            {
                return EndpointHelpers.Invalid("body", "Expected a JSON object.");
            }

            UpdateZoneRequest request;
            try
            {
                request = body.Deserialize<UpdateZoneRequest>(JsonSerializerOptions.Web)!;
            }
            catch (JsonException)
            {
                return EndpointHelpers.Invalid("body", "One or more fields have the wrong type.");
            }

            // An explicit null clears an environment target; an omitted field keeps it.
            bool Sent(string field) => body.TryGetProperty(field, out _);

            if (request.Name is not null && string.IsNullOrWhiteSpace(request.Name))
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Zone name cannot be blank.");
            }

            if (request.RacksCount is < 1 or > 100)
            {
                return EndpointHelpers.Invalid(nameof(request.RacksCount), "Racks must be between 1 and 100.");
            }

            if (request.TotalTraySlots is < 1)
            {
                return EndpointHelpers.Invalid(nameof(request.TotalTraySlots), "Tray slots must be greater than zero.");
            }

            string? code = null;
            if (!string.IsNullOrWhiteSpace(request.Code))
            {
                code = EndpointHelpers.ToCode(request.Code);
                if (!EndpointHelpers.IsValidCode(code))
                {
                    return EndpointHelpers.Invalid(nameof(request.Code), "Code must be 2-50 lowercase letters, numbers, hyphens or underscores.");
                }
            }

            string? zoneType = null;
            if (!string.IsNullOrWhiteSpace(request.ZoneType) && !TryZoneType(request.ZoneType, out zoneType))
            {
                return EndpointHelpers.Invalid(nameof(request.ZoneType), $"Zone type must be one of: {string.Join(", ", ZoneTypes)}.");
            }

            string? envType = null;
            if (!string.IsNullOrWhiteSpace(request.EnvironmentType) && !TryEnvironmentType(request.EnvironmentType, out envType))
            {
                return EndpointHelpers.Invalid(nameof(request.EnvironmentType), $"Environment type must be one of: {string.Join(", ", EnvironmentTypes)}.");
            }

            var orgId = tenant.FarmId.Value;
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (conn, transaction) =>
            {
                Guid facilityId;
                await using (var lookup = EndpointHelpers.Sql(conn, transaction,
                    "select facility_id from public.facility_zones where id = @id and organization_id = @org_id for update"))
                {
                    lookup.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    if (await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not Guid existing)
                    {
                        return EndpointHelpers.NotFound("Zone not found.");
                    }

                    facilityId = existing;
                }

                if (!scope.Allows(facilityId))
                {
                    return EndpointHelpers.FacilityForbidden();
                }

                if (request.FacilityId is { } requested && requested != Guid.Empty && requested != facilityId)
                {
                    return EndpointHelpers.Invalid(nameof(request.FacilityId), "A zone cannot move to another facility; create a new zone there instead.");
                }

                await using var update = EndpointHelpers.Sql(conn, transaction, """
                    update public.facility_zones
                    set name = coalesce(@name, name),
                        code = coalesce(@code, code),
                        zone_type = coalesce(@zone_type::zone_type, zone_type),
                        environment_type = coalesce(@env_type::environment_type, environment_type),
                        target_temp_celsius = case when @set_temp then @target_temp else target_temp_celsius end,
                        target_humidity_percent = case when @set_rh then @target_rh else target_humidity_percent end,
                        target_co2_ppm = case when @set_co2 then @co2 else target_co2_ppm end,
                        target_dli = case when @set_dli then @dli else target_dli end,
                        is_active = coalesce(@is_active, is_active)
                    where id = @id and organization_id = @org_id
                    returning name, code
                    """);
                update.Parameters
                    .AddTyped("name", NpgsqlDbType.Varchar, EndpointHelpers.TrimOrNull(request.Name))
                    .AddTyped("code", NpgsqlDbType.Varchar, code)
                    .AddTyped("zone_type", NpgsqlDbType.Text, zoneType)
                    .AddTyped("env_type", NpgsqlDbType.Text, envType)
                    .AddTyped("set_temp", NpgsqlDbType.Boolean, Sent("targetTempCelsius"))
                    .AddTyped("target_temp", NpgsqlDbType.Numeric, request.TargetTempCelsius)
                    .AddTyped("set_rh", NpgsqlDbType.Boolean, Sent("targetHumidityPercent"))
                    .AddTyped("target_rh", NpgsqlDbType.Numeric, request.TargetHumidityPercent)
                    .AddTyped("set_co2", NpgsqlDbType.Boolean, Sent("targetCo2Ppm"))
                    .AddTyped("co2", NpgsqlDbType.Integer, request.TargetCo2Ppm)
                    .AddTyped("set_dli", NpgsqlDbType.Boolean, Sent("targetDli"))
                    .AddTyped("dli", NpgsqlDbType.Numeric, request.TargetDli)
                    .AddTyped("is_active", NpgsqlDbType.Boolean, request.IsActive)
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                string name, zoneCode;
                await using (var reader = await update.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    name = reader.GetString(0);
                    zoneCode = reader.GetString(1);
                }

                if (request.RacksCount is not null || request.TotalTraySlots is not null)
                {
                    await ZoneRacks.SyncAsync(
                        conn, transaction, orgId, facilityId, id, zoneCode,
                        request.RacksCount, request.TotalTraySlots, cancellationToken).ConfigureAwait(false);
                }

                return Results.Ok(new { id, name });
            }, cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateFacilityZone")
        .RequirePermission("facilities:manage");

        group.MapDelete("/zones/{id:guid}", async (
            Guid id,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ICallerContext caller,
            [FromServices] IPermissionChecker permissions,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var scope = await FacilityAccess.GetScopeAsync(permissions, cancellationToken).ConfigureAwait(false);
            return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (conn, transaction) =>
            {
                await using (var lookup = EndpointHelpers.Sql(conn, transaction,
                    "select facility_id from public.facility_zones where id = @id and organization_id = @org_id for update"))
                {
                    lookup.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    var facilityId = await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    if (facilityId is not Guid zoneFacility)
                    {
                        return EndpointHelpers.NotFound("Zone not found.");
                    }

                    if (!scope.Allows(zoneFacility))
                    {
                        return EndpointHelpers.FacilityForbidden();
                    }
                }

                await using var delete = EndpointHelpers.Sql(conn, transaction,
                    "delete from public.facility_zones where id = @id and organization_id = @org_id");
                delete.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return Results.NoContent();
            }, cancellationToken).ConfigureAwait(false);
        })
        .WithName("DeleteFacilityZone")
        .RequirePermission("facilities:manage");
    }

    public static readonly string[] ZoneTypes = ["germination", "propagation", "grow", "harvest_pack", "cold_storage", "dry_storage", "general"];

    public static readonly string[] EnvironmentTypes = ["indoor_controlled", "greenhouse", "ambient_indoor", "outdoor"];

    private static readonly string[] FacilityViewPermissions =
        ["facilities:view", "facilities:manage", "production:batch_view", "inventory:view", "orders:view", "tasks:view", "deliveries:view"];

    private static readonly string[] CropViewPermissions =
        ["crops:view", "crops:manage", "recipes:view", "production:batch_view", "inventory:view", "orders:view"];

    private static readonly string[] RecipeViewPermissions =
        ["recipes:view", "recipes:edit", "production:batch_create", "production:batch_view"];

    public static bool TryZoneType(string? input, out string zoneType)
    {
        zoneType = string.IsNullOrWhiteSpace(input) ? "grow" : input.Trim().ToLowerInvariant();
        return ZoneTypes.Contains(zoneType);
    }

    public static bool TryEnvironmentType(string? input, out string environmentType)
    {
        environmentType = string.IsNullOrWhiteSpace(input) ? "indoor_controlled" : input.Trim().ToLowerInvariant();
        return EnvironmentTypes.Contains(environmentType);
    }

    private static bool AddressChanged(string? current, string? incoming) =>
        incoming is not null && !string.Equals(current?.Trim(), incoming.Trim(), StringComparison.Ordinal);

    private static async Task DemotePrimaryFacilitiesAsync(MicroFarmDbContext db, Guid organizationId, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"select pg_advisory_xact_lock(hashtextextended('primary-facility:' || {organizationId}::text, 0))",
            cancellationToken);
        await db.Facilities
            .Where(f => f.OrganizationId == organizationId && f.IsPrimary)
            .ExecuteUpdateAsync(setters => setters.SetProperty(f => f.IsPrimary, false), cancellationToken);
    }

    private static void MapCrops(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/crops").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            bool? includeInactive,
            CancellationToken cancellationToken) =>
        {
            var query = db.Crops.AsNoTracking();

            if (includeInactive != true)
            {
                query = query.Where(crop => crop.IsActive);
            }

            var crops = await query
                .OrderBy(crop => crop.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(crops.Select(CropResponse.From).ToList());
        })
        .WithName("ListCrops")
        .RequirePermission(CropViewPermissions);

        group.MapPost("/", async (
            CreateCropRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Name is required.");
            }

            if (request.Category is not null && !PgEnum.TryParse<CropCategory>(request.Category, out _))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Category),
                    $"Unknown category. Expected one of: {string.Join(", ", PgEnum.Labels<CropCategory>())}.");
            }

            var crop = new CropRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                Name = request.Name.Trim(),
                BotanicalName = request.BotanicalName,
                CropCategory = PgEnum.ParseOrDefault(request.Category, CropCategory.Microgreens),
                ColorHex = request.ColorHex,
                Description = request.Description,
            };

            db.Crops.Add(crop);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/crops/{crop.Id}", CropResponse.From(crop)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateCrop")
        .RequirePermission("crops:manage");

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateCropRequest request,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var crop = await db.Crops
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (crop is null)
            {
                return EndpointHelpers.NotFound("Crop not found.");
            }

            if (request.Name is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Name))
                {
                    return EndpointHelpers.Invalid(nameof(request.Name), "Name cannot be blank.");
                }

                crop.Name = request.Name.Trim();
            }

            if (request.Category is not null)
            {
                if (!PgEnum.TryParse<CropCategory>(request.Category, out var category))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.Category),
                        $"Unknown category. Expected one of: {string.Join(", ", PgEnum.Labels<CropCategory>())}.");
                }

                crop.CropCategory = category;
            }

            if (request.ColorHex is not null)
            {
                var color = EndpointHelpers.TrimOrNull(request.ColorHex);
                if (color is not null && !System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9A-Fa-f]{6}$"))
                {
                    return EndpointHelpers.Invalid(nameof(request.ColorHex), "Color must be a hex value like #4CAF50.");
                }

                crop.ColorHex = color;
            }

            if (request.BotanicalName is not null) crop.BotanicalName = EndpointHelpers.TrimOrNull(request.BotanicalName);
            if (request.Description is not null) crop.Description = EndpointHelpers.TrimOrNull(request.Description);
            if (request.IsActive.HasValue) crop.IsActive = request.IsActive.Value;

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(CropResponse.From(crop)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateCrop")
        .RequirePermission("crops:manage");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var crop = await db.Crops
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (crop is null)
            {
                return EndpointHelpers.NotFound("Crop not found.");
            }

            var varieties = await db.CropVarieties
                .Where(variety => variety.CropId == id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (varieties.Count > 0)
            {
                crop.IsActive = false;
                varieties.ForEach(variety => variety.IsActive = false);

                var varietyIds = varieties.Select(variety => (Guid?)variety.Id).ToList();
                var recipes = await db.GrowingRecipes
                    .Where(recipe => varietyIds.Contains(recipe.CropVarietyId))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                recipes.ForEach(recipe =>
                {
                    recipe.IsActive = false;
                    recipe.IsDefault = false;
                });

                return await EndpointHelpers.SaveAsync(
                    db,
                    () => Results.Ok(new CatalogDeleteResponse(id, "deactivated")),
                    cancellationToken).ConfigureAwait(false);
            }

            db.Crops.Remove(crop);
            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(new CatalogDeleteResponse(id, "deleted")),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("DeleteCrop")
        .RequirePermission("crops:manage");
    }

    private static void MapVarieties(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/varieties").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            Guid? cropId,
            bool? includeInactive,
            CancellationToken cancellationToken) =>
        {
            var query = db.CropVarieties.AsNoTracking();

            if (cropId is { } crop)
            {
                query = query.Where(variety => variety.CropId == crop);
            }

            if (includeInactive != true)
            {
                query = query.Where(variety => variety.IsActive);
            }

            var varieties = await query
                .OrderBy(variety => variety.Name)
                .Select(variety => VarietyResponse.From(variety))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(varieties);
        })
        .WithName("ListVarieties")
        .RequirePermission(CropViewPermissions);

        group.MapGet("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var variety = await db.CropVarieties
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            return variety is null
                ? EndpointHelpers.NotFound("Variety not found.")
                : Results.Ok(VarietyResponse.From(variety));
        })
        .WithName("GetVariety")
        .RequirePermission(CropViewPermissions);

        group.MapPost("/", async (
            CreateVarietyRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Name is required.");
            }

            if (request.CropId == Guid.Empty)
            {
                return EndpointHelpers.Invalid(nameof(request.CropId), "CropId is required. Create a crop first.");
            }

            var variety = new CropVarietyRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                CropId = request.CropId,
                Name = request.Name.Trim(),
                SkuCode = string.IsNullOrWhiteSpace(request.SkuCode) ? null : request.SkuCode.Trim(),
                FlavorNotes = request.FlavorNotes,
                VisualDescription = request.VisualDescription,
                AverageSeedCountPerGram = request.AverageSeedCountPerGram,
            };

            db.CropVarieties.Add(variety);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/varieties/{variety.Id}", VarietyResponse.From(variety)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateVariety")
        .RequirePermission("crops:manage");

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateVarietyRequest request,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var variety = await db.CropVarieties
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (variety is null)
            {
                return EndpointHelpers.NotFound("Variety not found.");
            }

            variety.Name = string.IsNullOrWhiteSpace(request.Name) ? variety.Name : request.Name.Trim();
            variety.SkuCode = request.SkuCode ?? variety.SkuCode;
            variety.FlavorNotes = request.FlavorNotes ?? variety.FlavorNotes;
            variety.VisualDescription = request.VisualDescription ?? variety.VisualDescription;
            variety.AverageSeedCountPerGram = request.AverageSeedCountPerGram ?? variety.AverageSeedCountPerGram;
            variety.IsActive = request.IsActive ?? variety.IsActive;

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(VarietyResponse.From(variety)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateVariety")
        .RequirePermission("crops:manage");
    }

    private static void MapRecipes(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/recipes").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
            Guid? varietyId,
            bool? includeInactive,
            CancellationToken cancellationToken) =>
        {
            var query = db.GrowingRecipes.AsNoTracking();

            if (varietyId is { } variety)
            {
                query = query.Where(recipe => recipe.CropVarietyId == variety);
            }

            if (includeInactive != true)
            {
                query = query.Where(recipe => recipe.IsActive);
            }

            var recipes = await query
                .OrderBy(recipe => recipe.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var stages = recipes.Count == 0
                ? new Dictionary<Guid, List<GrowStageDto>>()
                : await GrowStages.ReadForRecipesAsync(db, recipes[0].OrganizationId, cancellationToken).ConfigureAwait(false);

            return Results.Ok(recipes.Select(recipe => RecipeResponse.From(recipe) with
            {
                Stages = stages.TryGetValue(recipe.Id, out var list) ? list : [],
            }).ToList());
        })
        .WithName("ListRecipes")
        .RequirePermission(RecipeViewPermissions);

        group.MapGet("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var recipe = await db.GrowingRecipes
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (recipe is null)
            {
                return EndpointHelpers.NotFound("Recipe not found.");
            }

            var seedMix = await ReadSeedMixAsync(db, recipe.OrganizationId, id, cancellationToken).ConfigureAwait(false);
            var stages = await GrowStages.ReadForRecipeAsync(db, recipe.OrganizationId, id, cancellationToken).ConfigureAwait(false);
            return Results.Ok(RecipeResponse.From(recipe) with { SeedMix = seedMix, Stages = stages });
        })
        .WithName("GetRecipe")
        .RequirePermission(RecipeViewPermissions);

        group.MapPost("/", async (
            CreateRecipeRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Name is required.");
            }

            if (request.SeedDensityGrams <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.SeedDensityGrams), "Seed density must be greater than zero.");
            }

            if (request.ExpectedYieldGrams <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.ExpectedYieldGrams), "Expected yield must be greater than zero.");
            }

            if (request.SoakHours is < 0 or > 168)
            {
                return EndpointHelpers.Invalid(nameof(request.SoakHours), "Soak hours must be between 0 and 168.");
            }

            if (GrowStages.Validate(request.Stages) is { } stageError)
            {
                return EndpointHelpers.Invalid(nameof(request.Stages), stageError);
            }

            if (!PgEnum.TryParse<TraySize>(request.TraySize ?? "1020_shallow", out var traySize))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.TraySize),
                    $"Unknown tray size. Expected one of: {string.Join(", ", PgEnum.Labels<TraySize>())}.");
            }

            if (!PgEnum.TryParse<GrowingMedium>(request.Medium ?? "soil", out var medium))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.Medium),
                    $"Unknown medium. Expected one of: {string.Join(", ", PgEnum.Labels<GrowingMedium>())}.");
            }

            // The schema enforces the pairing: a single-variety recipe must name
            // a variety, a blend must not. Deriving the type from the payload
            // keeps callers from having to know that rule.
            var recipeType = request.CropVarietyId is null
                ? RecipeType.PreHarvestBlend
                : RecipeType.SingleVariety;

            var recipe = new GrowingRecipeRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                CropVarietyId = request.CropVarietyId,
                Name = request.Name.Trim(),
                Description = request.Description,
                TraySize = traySize,
                Medium = medium,
                SeedDensityGrams = request.SeedDensityGrams,
                SoakHours = request.SoakHours,
                GerminationDays = request.GerminationDays,
                LightDays = request.LightDays,
                ExpectedYieldGrams = request.ExpectedYieldGrams,
                TargetTempCelsius = request.TargetTempCelsius,
                TargetHumidityPercent = request.TargetHumidityPercent,
                TargetCo2Ppm = request.TargetCo2Ppm,
                LightHoursPerDay = request.LightHoursPerDay,
                Instructions = request.Instructions,
                IsDefault = request.IsDefault,
                RecipeType = recipeType,
            };

            if (request.Stages is { } createStages)
            {
                GrowStages.ApplyLegacyColumns(recipe, createStages);
            }

            db.GrowingRecipes.Add(recipe);

            var saved = await EndpointHelpers.SaveAsync(db, () => Results.Ok(), cancellationToken).ConfigureAwait(false);
            if (!EndpointHelpers.IsSuccess(saved))
            {
                return saved;
            }

            if (request.Stages is { } stagesToSave)
            {
                await GrowStages.ReplaceRecipeAsync(db, recipe.OrganizationId, recipe.Id, stagesToSave, cancellationToken)
                    .ConfigureAwait(false);
            }

            var createdStages = request.Stages is null
                ? []
                : await GrowStages.ReadForRecipeAsync(db, recipe.OrganizationId, recipe.Id, cancellationToken).ConfigureAwait(false);
            return Results.Created(
                $"/api/v1/recipes/{recipe.Id}",
                RecipeResponse.From(recipe) with { Stages = createdStages });
        })
        .WithName("CreateRecipe")
        .RequirePermission("recipes:create");

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateRecipeRequest request,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var recipe = await db.GrowingRecipes
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (recipe is null)
            {
                return EndpointHelpers.NotFound("Recipe not found.");
            }

            if (GrowStages.Validate(request.Stages) is { } stageError)
            {
                return EndpointHelpers.Invalid(nameof(request.Stages), stageError);
            }

            var errors = ApplyRecipeUpdate(recipe, request);
            if (request.Stages is { } incomingStages)
            {
                GrowStages.ApplyLegacyColumns(recipe, incomingStages);
            }
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var saved = await EndpointHelpers.SaveAsync(db, () => Results.Ok(), cancellationToken).ConfigureAwait(false);
            if (!EndpointHelpers.IsSuccess(saved))
            {
                return saved;
            }

            var orgId = tenant.FarmId.Value;
            try
            {
                if (request.SeedMix is not null || recipe.RecipeType == RecipeType.SingleVariety)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"delete from public.recipe_seed_mix_components where growing_recipe_id = {id} and organization_id = {orgId}",
                        cancellationToken).ConfigureAwait(false);
                }

                if (request.SeedMix is null && request.SeedDensityGrams.HasValue && recipe.RecipeType == RecipeType.PreHarvestBlend)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                        update public.recipe_seed_mix_components
                        set seed_density_grams_per_tray = round({recipe.SeedDensityGrams} * ratio_percentage / 100, 2)
                        where growing_recipe_id = {id} and organization_id = {orgId}
                        """,
                        cancellationToken).ConfigureAwait(false);
                }

                if (request.Stages is { } stagesToSave)
                {
                    await GrowStages.ReplaceRecipeAsync(db, orgId, id, stagesToSave, cancellationToken).ConfigureAwait(false);
                }

                foreach (var component in request.SeedMix ?? [])
                {
                    var density = Math.Round(recipe.SeedDensityGrams * component.Percentage / 100m, 2);
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                        insert into public.recipe_seed_mix_components
                            (organization_id, growing_recipe_id, crop_variety_id, seed_density_grams_per_tray, ratio_percentage)
                        values ({orgId}, {id}, {component.CropVarietyId}, {density}, {component.Percentage})
                        """,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (PostgresException postgres)
            {
                return EndpointHelpers.DatabaseProblem(postgres);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            var seedMix = await ReadSeedMixAsync(db, orgId, id, cancellationToken).ConfigureAwait(false);
            var stages = await GrowStages.ReadForRecipeAsync(db, orgId, id, cancellationToken).ConfigureAwait(false);
            return Results.Ok(RecipeResponse.From(recipe) with { SeedMix = seedMix, Stages = stages });
        })
        .WithName("UpdateRecipe")
        .RequirePermission("recipes:edit");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            ClaimsPrincipal user,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (conn, transaction) =>
            {
                await using (var lookup = EndpointHelpers.Sql(conn, transaction,
                    "select 1 from public.growing_recipes where id = @id and organization_id = @org_id for update"))
                {
                    lookup.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    if (await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                    {
                        return EndpointHelpers.NotFound("Recipe not found.");
                    }
                }

                // Batches and plans keep a reference to the recipe they were
                // grown from, so a referenced recipe is deactivated instead.
                await transaction.SaveAsync("delete_recipe", cancellationToken).ConfigureAwait(false);
                try
                {
                    await using var delete = EndpointHelpers.Sql(conn, transaction, """
                        delete from public.recipe_seed_mix_components where growing_recipe_id = @id and organization_id = @org_id;
                        delete from public.growing_recipes where id = @id and organization_id = @org_id;
                        """);
                    delete.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    return Results.Ok(new CatalogDeleteResponse(id, "deleted"));
                }
                // The composite batch key is ON DELETE SET NULL, which nulls the
                // not-null organization_id too, so a used recipe raises 23502.
                catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.NotNullViolation)
                {
                    await transaction.RollbackAsync("delete_recipe", cancellationToken).ConfigureAwait(false);
                }

                await using var deactivate = EndpointHelpers.Sql(conn, transaction,
                    "update public.growing_recipes set is_active = false, is_default = false where id = @id and organization_id = @org_id");
                deactivate.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await deactivate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return Results.Ok(new CatalogDeleteResponse(id, "deactivated"));
            }, cancellationToken).ConfigureAwait(false);
        })
        .WithName("DeleteRecipe")
        .RequirePermission("recipes:delete");
    }

    /// <summary>
    /// A pre-harvest blend sows two or more distinct varieties whose shares of
    /// the recipe's seed density total exactly 100%.
    /// </summary>
    public static string? ValidateSeedMix(IReadOnlyList<RecipeSeedMixItem>? items)
    {
        if (items is null || items.Count < 2)
        {
            return "A seed mix needs at least two varieties.";
        }

        if (items.Any(i => i.CropVarietyId == Guid.Empty))
        {
            return "Every seed mix entry needs a crop variety.";
        }

        if (items.Select(i => i.CropVarietyId).Distinct().Count() != items.Count)
        {
            return "Each variety can appear only once in a seed mix.";
        }

        if (items.Any(i => i.Percentage is <= 0 or > 100))
        {
            return "Each seed mix percentage must be greater than 0 and at most 100.";
        }

        var total = items.Sum(i => i.Percentage);
        return total == 100m ? null : $"Seed mix percentages must total 100 (currently {total}).";
    }

    private static Dictionary<string, string[]> ApplyRecipeUpdate(GrowingRecipeRecord recipe, UpdateRecipeRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (request.Name is not null)
        {
            if (string.IsNullOrWhiteSpace(request.Name)) errors[nameof(request.Name)] = ["Name cannot be blank."];
            else recipe.Name = request.Name.Trim();
        }

        if (request.Description is not null) recipe.Description = EndpointHelpers.TrimOrNull(request.Description);
        if (request.Instructions is not null) recipe.Instructions = EndpointHelpers.TrimOrNull(request.Instructions);

        if (request.SeedDensityGrams is { } density)
        {
            if (density <= 0) errors[nameof(request.SeedDensityGrams)] = ["Seed density must be greater than zero."];
            else recipe.SeedDensityGrams = density;
        }

        if (request.ExpectedYieldGrams is { } yield)
        {
            if (yield <= 0) errors[nameof(request.ExpectedYieldGrams)] = ["Expected yield must be greater than zero."];
            else recipe.ExpectedYieldGrams = yield;
        }

        if (request.SoakHours is { } soak)
        {
            if (soak is < 0 or > 168) errors[nameof(request.SoakHours)] = ["Soak hours must be between 0 and 168."];
            else recipe.SoakHours = soak;
        }

        if (request.GerminationDays is { } germination)
        {
            if (germination < 0) errors[nameof(request.GerminationDays)] = ["Germination days cannot be negative."];
            else recipe.GerminationDays = germination;
        }

        if (request.LightDays is { } light)
        {
            if (light < 0) errors[nameof(request.LightDays)] = ["Light days cannot be negative."];
            else recipe.LightDays = light;
        }

        if (request.TraySize is not null)
        {
            if (PgEnum.TryParse<TraySize>(request.TraySize, out var traySize)) recipe.TraySize = traySize;
            else errors[nameof(request.TraySize)] = [$"Unknown tray size. Expected one of: {string.Join(", ", PgEnum.Labels<TraySize>())}."];
        }

        if (request.Medium is not null)
        {
            if (PgEnum.TryParse<GrowingMedium>(request.Medium, out var medium)) recipe.Medium = medium;
            else errors[nameof(request.Medium)] = [$"Unknown medium. Expected one of: {string.Join(", ", PgEnum.Labels<GrowingMedium>())}."];
        }

        if (request.TargetTempCelsius.HasValue) recipe.TargetTempCelsius = request.TargetTempCelsius;
        if (request.TargetHumidityPercent.HasValue) recipe.TargetHumidityPercent = request.TargetHumidityPercent;
        if (request.TargetCo2Ppm.HasValue) recipe.TargetCo2Ppm = request.TargetCo2Ppm;
        if (request.LightHoursPerDay.HasValue) recipe.LightHoursPerDay = request.LightHoursPerDay;
        if (request.IsDefault.HasValue) recipe.IsDefault = request.IsDefault.Value;
        if (request.IsActive.HasValue) recipe.IsActive = request.IsActive.Value;

        var recipeType = recipe.RecipeType;
        if (request.RecipeType is not null && !PgEnum.TryParse(request.RecipeType, out recipeType))
        {
            errors[nameof(request.RecipeType)] = [$"Unknown recipe type. Expected one of: {string.Join(", ", PgEnum.Labels<RecipeType>())}."];
            return errors;
        }

        if (request.SeedMix is not null && request.RecipeType is null)
        {
            recipeType = RecipeType.PreHarvestBlend;
        }

        if (recipeType == RecipeType.SingleVariety)
        {
            var varietyId = request.CropVarietyId ?? recipe.CropVarietyId;
            if (varietyId is null)
            {
                errors[nameof(request.CropVarietyId)] = ["A single-variety recipe needs a crop variety."];
            }
            else if (request.SeedMix is not null)
            {
                errors[nameof(request.SeedMix)] = ["Only pre-harvest blend recipes have a seed mix."];
            }

            recipe.CropVarietyId = varietyId;
        }
        else
        {
            if (request.CropVarietyId is not null)
            {
                errors[nameof(request.CropVarietyId)] = ["A blend recipe takes its varieties from seedMix, not cropVarietyId."];
            }
            else if (recipe.RecipeType != RecipeType.PreHarvestBlend && request.SeedMix is null)
            {
                errors[nameof(request.SeedMix)] = ["Give the seed mix when turning a recipe into a pre-harvest blend."];
            }

            recipe.CropVarietyId = null;
        }

        if (request.SeedMix is not null && ValidateSeedMix(request.SeedMix) is { } seedMixError)
        {
            errors[nameof(request.SeedMix)] = [seedMixError];
        }

        recipe.RecipeType = recipeType;
        return errors;
    }

    private static async Task<IReadOnlyList<RecipeSeedMixItem>> ReadSeedMixAsync(MicroFarmDbContext db, Guid organizationId, Guid recipeId, CancellationToken cancellationToken) =>
        await db.Database
            .SqlQuery<RecipeSeedMixItem>($"""
                select crop_variety_id as "CropVarietyId", ratio_percentage as "Percentage"
                from public.recipe_seed_mix_components
                where growing_recipe_id = {recipeId} and organization_id = {organizationId}
                order by ratio_percentage desc
                """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}

public sealed record RecipeSeedMixItem
{
    public Guid CropVarietyId { get; init; }

    public decimal Percentage { get; init; }
}

public sealed record CatalogDeleteResponse(Guid Id, string Outcome);

public sealed record UpdateZoneRequest
{
    public Guid? FacilityId { get; init; }
    public string? Name { get; init; }
    public string? Code { get; init; }
    public string? ZoneType { get; init; }
    public string? EnvironmentType { get; init; }
    public decimal? TargetTempCelsius { get; init; }
    public decimal? TargetHumidityPercent { get; init; }
    public int? TargetCo2Ppm { get; init; }
    public decimal? TargetDli { get; init; }
    public bool? IsActive { get; init; }
    public int? RacksCount { get; init; }
    public int? TotalTraySlots { get; init; }
}

public sealed record UpdateCropRequest
{
    public string? Name { get; init; }
    public string? BotanicalName { get; init; }
    public string? Category { get; init; }
    public string? ColorHex { get; init; }
    public string? Description { get; init; }
    public bool? IsActive { get; init; }
}

public sealed record UpdateRecipeRequest
{
    public string? Name { get; init; }
    public string? Description { get; init; }
    public Guid? CropVarietyId { get; init; }
    public string? RecipeType { get; init; }
    public string? TraySize { get; init; }
    public string? Medium { get; init; }
    public decimal? SeedDensityGrams { get; init; }
    public decimal? SoakHours { get; init; }
    public decimal? GerminationDays { get; init; }
    public decimal? LightDays { get; init; }
    public decimal? ExpectedYieldGrams { get; init; }
    public decimal? TargetTempCelsius { get; init; }
    public decimal? TargetHumidityPercent { get; init; }
    public int? TargetCo2Ppm { get; init; }
    public decimal? LightHoursPerDay { get; init; }
    public string? Instructions { get; init; }
    public bool? IsDefault { get; init; }
    public bool? IsActive { get; init; }
    public IReadOnlyList<RecipeSeedMixItem>? SeedMix { get; init; }
    public IReadOnlyList<GrowStageDto>? Stages { get; init; }
}

public sealed record CreateFacilityRequest
{
    public string Name { get; init; } = string.Empty;

    public string Code { get; init; } = string.Empty;

    public string Country { get; init; } = string.Empty;

    public string? Timezone { get; init; }

    public string? AddressLine1 { get; init; }

    public string? AddressLine2 { get; init; }

    public string? City { get; init; }

    public string? StateProvince { get; init; }

    public string? PostalCode { get; init; }

    public bool IsPrimary { get; init; }
}

public sealed record FacilityResponse(
    Guid Id,
    string Name,
    string Code,
    string Country,
    string Timezone,
    bool IsPrimary,
    bool IsActive,
    string? AddressLine1 = null,
    string? AddressLine2 = null,
    string? City = null,
    string? StateProvince = null,
    string? PostalCode = null,
    double? PickupLatitude = null,
    double? PickupLongitude = null,
    string? PickupLabel = null,
    bool PickupIsOverride = false)
{
    public static FacilityResponse From(FacilityRecord record) => new(
        record.Id,
        record.Name,
        record.Code,
        record.Country,
        record.Timezone,
        record.IsPrimary,
        record.IsActive,
        record.AddressLine1,
        record.AddressLine2,
        record.City,
        record.StateProvince,
        record.PostalCode,
        record.PickupLatitude,
        record.PickupLongitude,
        record.PickupLabel,
        record.PickupIsOverride);
}

public sealed record UpdateFacilityRequest
{
    public string? Name { get; init; }
    public string? Code { get; init; }
    public string? Country { get; init; }
    public string? Timezone { get; init; }
    public string? AddressLine1 { get; init; }
    public string? AddressLine2 { get; init; }
    public string? City { get; init; }
    public string? StateProvince { get; init; }
    public string? PostalCode { get; init; }
    public bool? IsPrimary { get; init; }
    public bool? IsActive { get; init; }
}

public sealed record ZoneResponse(
    Guid Id,
    Guid FacilityId,
    string FacilityName,
    string Name,
    string Code,
    string ZoneType,
    string EnvironmentType,
    decimal? TargetTempCelsius,
    decimal? TargetHumidityPercent,
    int? TargetCo2Ppm,
    decimal? TargetDli,
    int DisplayOrder,
    bool IsActive,
    long RacksCount,
    long TotalTrayCapacity);

public sealed record CreateZoneRequest(
    Guid FacilityId,
    string Name,
    string? Code,
    string? ZoneType,
    string? EnvironmentType,
    decimal? TargetTempCelsius,
    decimal? TargetHumidityPercent,
    int? TargetCo2Ppm,
    decimal? TargetDli,
    int? RacksCount,
    int? TotalTraySlots);

public sealed record CreateCropRequest
{
    public string Name { get; init; } = string.Empty;

    public string? BotanicalName { get; init; }

    public string? Category { get; init; }

    public string? ColorHex { get; init; }

    public string? Description { get; init; }
}

public sealed record CropResponse(
    Guid Id,
    string Name,
    string? BotanicalName,
    string Category,
    string? ColorHex,
    bool IsActive,
    string? Description = null)
{
    public static CropResponse From(CropRecord record) => new(
        record.Id,
        record.Name,
        record.BotanicalName,
        PgEnum.Label(record.CropCategory),
        record.ColorHex,
        record.IsActive,
        record.Description);
}

public sealed record CreateVarietyRequest
{
    public Guid CropId { get; init; }

    public string Name { get; init; } = string.Empty;

    public string? SkuCode { get; init; }

    public string? FlavorNotes { get; init; }

    public string? VisualDescription { get; init; }

    public decimal? AverageSeedCountPerGram { get; init; }
}

public sealed record UpdateVarietyRequest
{
    public string? Name { get; init; }

    public string? SkuCode { get; init; }

    public string? FlavorNotes { get; init; }

    public string? VisualDescription { get; init; }

    public decimal? AverageSeedCountPerGram { get; init; }

    public bool? IsActive { get; init; }
}

public sealed record VarietyResponse(
    Guid Id,
    Guid CropId,
    string Name,
    string? SkuCode,
    string? FlavorNotes,
    decimal? AverageSeedCountPerGram,
    bool IsActive)
{
    public static VarietyResponse From(CropVarietyRecord record) => new(
        record.Id,
        record.CropId,
        record.Name,
        record.SkuCode,
        record.FlavorNotes,
        record.AverageSeedCountPerGram,
        record.IsActive);
}

public sealed record CreateRecipeRequest
{
    public Guid? CropVarietyId { get; init; }

    public string Name { get; init; } = string.Empty;

    public string? Description { get; init; }

    public string? TraySize { get; init; }

    public string? Medium { get; init; }

    public decimal SeedDensityGrams { get; init; }

    public decimal SoakHours { get; init; }

    public decimal GerminationDays { get; init; } = 3m;

    public decimal LightDays { get; init; } = 7m;

    public decimal ExpectedYieldGrams { get; init; }

    public decimal? TargetTempCelsius { get; init; }

    public decimal? TargetHumidityPercent { get; init; }

    public int? TargetCo2Ppm { get; init; }

    public decimal? LightHoursPerDay { get; init; }

    public string? Instructions { get; init; }

    public bool IsDefault { get; init; }

    public IReadOnlyList<GrowStageDto>? Stages { get; init; }
}

public sealed record RecipeResponse(
    Guid Id,
    Guid? CropVarietyId,
    string Name,
    string RecipeType,
    string TraySize,
    string Medium,
    decimal SeedDensityGrams,
    decimal SoakHours,
    decimal GerminationDays,
    decimal LightDays,
    decimal TotalCycleDays,
    decimal ExpectedYieldGrams,
    bool IsDefault,
    bool IsActive,
    string? Description = null,
    IReadOnlyList<RecipeSeedMixItem>? SeedMix = null,
    IReadOnlyList<GrowStageDto>? Stages = null)
{
    public static RecipeResponse From(GrowingRecipeRecord record) => new(
        record.Id,
        record.CropVarietyId,
        record.Name,
        PgEnum.Label(record.RecipeType),
        PgEnum.Label(record.TraySize),
        PgEnum.Label(record.Medium),
        record.SeedDensityGrams,
        record.SoakHours,
        record.GerminationDays,
        record.LightDays,
        record.GerminationDays + record.LightDays,
        record.ExpectedYieldGrams,
        record.IsDefault,
        record.IsActive,
        record.Description);
}
