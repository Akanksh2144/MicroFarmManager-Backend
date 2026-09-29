using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Reference data the grow loop depends on: facilities, crops, varieties and
/// recipes. Every write stamps the tenant from the token; reads are already
/// filtered by the DbContext.
/// </summary>
public static class CatalogEndpoints
{
    private const int MaxRacksPerZone = 200;
    private const int MaxTraySlotsPerZone = 100_000;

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
            CancellationToken cancellationToken) =>
        {
            var facilities = await db.Facilities
                .AsNoTracking()
                .OrderByDescending(facility => facility.IsPrimary)
                .ThenBy(facility => facility.Name)
                .Select(facility => FacilityResponse.From(facility))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(facilities);
        })
        .WithName("ListFacilities");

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
                Timezone = string.IsNullOrWhiteSpace(request.Timezone) ? "UTC" : request.Timezone,
                IsPrimary = request.IsPrimary,
            };

            db.Facilities.Add(facility);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/facilities/{facility.Id}", FacilityResponse.From(facility)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateFacility")
        .RequirePermission("facilities:manage");

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateFacilityRequest request,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var facility = await db.Facilities
                .FirstOrDefaultAsync(f => f.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (facility is null)
            {
                return Results.NotFound();
            }

            if (request.Name is not null) facility.Name = request.Name.Trim();
            if (request.Code is not null) facility.Code = request.Code.Trim();
            if (request.Country is not null && request.Country.Length == 2) facility.Country = request.Country.ToUpperInvariant();
            if (request.Timezone is not null) facility.Timezone = request.Timezone.Trim();
            if (request.AddressLine1 is not null) facility.AddressLine1 = request.AddressLine1.Trim();
            if (request.AddressLine2 is not null) facility.AddressLine2 = request.AddressLine2.Trim();
            if (request.City is not null) facility.City = request.City.Trim();
            if (request.StateProvince is not null) facility.StateProvince = request.StateProvince.Trim();
            if (request.PostalCode is not null) facility.PostalCode = request.PostalCode.Trim();
            if (request.IsActive.HasValue) facility.IsActive = request.IsActive.Value;
            if (request.IsPrimary.HasValue && request.IsPrimary.Value)
            {
                var others = await db.Facilities.Where(f => f.Id != id && f.IsPrimary).ToListAsync(cancellationToken);
                foreach (var other in others)
                {
                    other.IsPrimary = false;
                }
                facility.IsPrimary = true;
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(FacilityResponse.From(facility)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateFacility")
        .RequirePermission("facilities:manage");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var facility = await db.Facilities
                .FirstOrDefaultAsync(f => f.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (facility is null)
            {
                return Results.NotFound();
            }

            if (facility.IsPrimary)
            {
                return Results.BadRequest(new { error = "Cannot delete the primary facility." });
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
            Guid? facilityId,
            CancellationToken cancellationToken) =>
        {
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
                    (select coalesce(sum(s.tray_capacity), 0)
                       from public.shelves s
                       join public.racks r on r.id = s.rack_id and r.is_active
                      where s.zone_id = z.id and s.is_active) as total_tray_capacity
                from public.facility_zones z
                join public.facilities f on f.id = z.facility_id
                where z.organization_id = @org_id
                  and (@facility_id is null or z.facility_id = @facility_id)
                order by z.display_order, z.name;
            """;
            cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
            cmd.Parameters.AddWithValue("facility_id", NpgsqlDbType.Uuid, (object?)facilityId ?? DBNull.Value);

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
        .WithName("ListFacilityZones");

        group.MapPost("/zones", async (
            CreateZoneRequest request,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            ClaimsPrincipal user,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
                return EndpointHelpers.Invalid(nameof(request.Name), "Zone name is required.");
            if (request.FacilityId == Guid.Empty)
                return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility is required.");
            if (request.Name.Trim().Length > 120)
                return EndpointHelpers.Invalid(nameof(request.Name), "Zone name is too long.");
            if (request.RacksCount is < 1 or > MaxRacksPerZone)
                return EndpointHelpers.Invalid(nameof(request.RacksCount), $"A grow room needs between 1 and {MaxRacksPerZone} racks.");
            if (request.TotalTraySlots is < 1 or > MaxTraySlotsPerZone)
                return EndpointHelpers.Invalid(nameof(request.TotalTraySlots), $"Tray slots must be between 1 and {MaxTraySlotsPerZone:N0}.");

            var zoneId = Guid.NewGuid();
            var code = string.IsNullOrWhiteSpace(request.Code)
                ? request.Name.ToLowerInvariant().Replace(" ", "-")
                : request.Code.Trim();

            var zoneType = string.IsNullOrWhiteSpace(request.ZoneType) ? "grow" : request.ZoneType.ToLowerInvariant();
            var envType = string.IsNullOrWhiteSpace(request.EnvironmentType) ? "indoor_controlled" : request.EnvironmentType.ToLowerInvariant();

            Guid.TryParse(user.FindFirstValue("sub"), out var userId);

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);

            // Cross-tenant guard: the zone row carries our organization id, but an
            // unchecked facility_id could point at another organization's facility
            // and leak its name through the zones listing join.
            await using (var facilityCheck = conn.CreateCommand())
            {
                facilityCheck.CommandText =
                    "select 1 from public.facilities where id = @facility_id and organization_id = @org_id";
                facilityCheck.Parameters.AddWithValue("facility_id", NpgsqlDbType.Uuid, request.FacilityId);
                facilityCheck.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
                if (await facilityCheck.ExecuteScalarAsync(cancellationToken) is null)
                {
                    return EndpointHelpers.Invalid(nameof(request.FacilityId), "Facility not found.");
                }
            }

            await using var tx = await conn.BeginTransactionAsync(cancellationToken);

            await using var cmd = conn.CreateCommand();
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
            cmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId == Guid.Empty ? DBNull.Value : (object)userId);

            await cmd.ExecuteNonQueryAsync(cancellationToken);

            var rackCount = request.RacksCount ?? 1;
            var traySlotsPerRack = request.TotalTraySlots.HasValue && rackCount > 0 ? (int)Math.Ceiling((double)request.TotalTraySlots.Value / rackCount) : 16;

            for (int r = 1; r <= rackCount; r++)
            {
                var rackId = Guid.NewGuid();
                var rackCode = $"{code}-r{r}";
                await using var rackCmd = conn.CreateCommand();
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

            await tx.CommitAsync(cancellationToken);

            return Results.Created($"/api/v1/facilities/zones/{zoneId}", new { id = zoneId, name = request.Name });
        })
        .WithName("CreateFacilityZone")
        .RequirePermission("facilities:manage");

        // Read as raw JSON because an explicit null clears an environment target
        // while a missing field leaves it alone.
        group.MapPatch("/zones/{id:guid}", async (
            Guid id,
            [FromBody] JsonElement body,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            ClaimsPrincipal user,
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

            bool Sent(string field) => body.TryGetProperty(field, out _);

            if (request.Name is not null && string.IsNullOrWhiteSpace(request.Name))
                return EndpointHelpers.Invalid(nameof(request.Name), "Zone name cannot be blank.");
            if (request.RacksCount is < 1 or > MaxRacksPerZone)
                return EndpointHelpers.Invalid(nameof(request.RacksCount), $"A grow room needs between 1 and {MaxRacksPerZone} racks.");
            if (request.TotalTraySlots is < 1 or > MaxTraySlotsPerZone)
                return EndpointHelpers.Invalid(nameof(request.TotalTraySlots), $"Tray slots must be between 1 and {MaxTraySlotsPerZone:N0}.");

            Guid.TryParse(user.FindFirstValue("sub"), out var userId);

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);

            Guid facilityId;
            string code;
            await using (var load = new NpgsqlCommand(
                "select facility_id, code from public.facility_zones where id = @id and organization_id = @org_id for update;",
                conn,
                tx))
            {
                load.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
                load.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
                await using var reader = await load.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return Results.NotFound();
                }

                facilityId = reader.GetGuid(0);
                code = reader.GetString(1);
            }

            // Racks and shelves carry the facility in their keys, so a room
            // cannot be carried over to another site.
            if (request.FacilityId is { } requestedFacility && requestedFacility != facilityId)
            {
                return EndpointHelpers.InUse("A grow room cannot move to another facility. Create it there instead.");
            }

            try
            {
                await using (var update = new NpgsqlCommand("""
                    update public.facility_zones set
                        name = coalesce(@name, name),
                        code = coalesce(@code, code),
                        zone_type = coalesce(@zone_type::zone_type, zone_type),
                        environment_type = coalesce(@env_type::environment_type, environment_type),
                        target_temp_celsius = case when @set_temp then @target_temp else target_temp_celsius end,
                        target_humidity_percent = case when @set_rh then @target_rh else target_humidity_percent end,
                        target_co2_ppm = case when @set_co2 then @co2 else target_co2_ppm end,
                        target_dli = case when @set_dli then @dli else target_dli end,
                        updated_at = now(),
                        updated_by_user_id = @user_id
                    where id = @id
                    returning code;
                    """, conn, tx))
                {
                    update.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
                    update.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, (object?)request.Name?.Trim() ?? DBNull.Value);
                    update.Parameters.AddWithValue("code", NpgsqlDbType.Varchar, (object?)EndpointHelpers.NullIfBlank(request.Code) ?? DBNull.Value);
                    update.Parameters.AddWithValue("zone_type", NpgsqlDbType.Text, (object?)EndpointHelpers.NullIfBlank(request.ZoneType)?.ToLowerInvariant() ?? DBNull.Value);
                    update.Parameters.AddWithValue("env_type", NpgsqlDbType.Text, (object?)EndpointHelpers.NullIfBlank(request.EnvironmentType)?.ToLowerInvariant() ?? DBNull.Value);
                    update.Parameters.AddWithValue("set_temp", NpgsqlDbType.Boolean, Sent("targetTempCelsius"));
                    update.Parameters.AddWithValue("target_temp", NpgsqlDbType.Numeric, (object?)request.TargetTempCelsius ?? DBNull.Value);
                    update.Parameters.AddWithValue("set_rh", NpgsqlDbType.Boolean, Sent("targetHumidityPercent"));
                    update.Parameters.AddWithValue("target_rh", NpgsqlDbType.Numeric, (object?)request.TargetHumidityPercent ?? DBNull.Value);
                    update.Parameters.AddWithValue("set_co2", NpgsqlDbType.Boolean, Sent("targetCo2Ppm"));
                    update.Parameters.AddWithValue("co2", NpgsqlDbType.Integer, (object?)request.TargetCo2Ppm ?? DBNull.Value);
                    update.Parameters.AddWithValue("set_dli", NpgsqlDbType.Boolean, Sent("targetDli"));
                    update.Parameters.AddWithValue("dli", NpgsqlDbType.Numeric, (object?)request.TargetDli ?? DBNull.Value);
                    update.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId == Guid.Empty ? DBNull.Value : (object)userId);
                    code = (string)(await update.ExecuteScalarAsync(cancellationToken))!;
                }

                if (request.RacksCount.HasValue || request.TotalTraySlots.HasValue)
                {
                    await ZoneRacks.SyncAsync(
                        conn,
                        tx,
                        tenant.FarmId.Value,
                        facilityId,
                        id,
                        code,
                        request.RacksCount,
                        request.TotalTraySlots,
                        cancellationToken);
                }

                await tx.CommitAsync(cancellationToken);
            }
            catch (PostgresException postgres) when (postgres.SqlState == PostgresErrorCodes.InvalidTextRepresentation)
            {
                return Results.Problem(
                    title: "Invalid value",
                    detail: postgres.MessageText,
                    statusCode: StatusCodes.Status400BadRequest);
            }
            catch (PostgresException postgres) when (postgres.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return Results.Problem(
                    title: "Duplicate value",
                    detail: "Another grow room at this facility already uses that code.",
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (PostgresException postgres) when (postgres.SqlState == PostgresErrorCodes.CheckViolation)
            {
                return Results.Problem(
                    title: "Constraint violated",
                    detail: $"{postgres.MessageText} (constraint: {postgres.ConstraintName})",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            return Results.NoContent();
        })
        .WithName("UpdateFacilityZone")
        .RequirePermission("facilities:manage");

        group.MapDelete("/zones/{id:guid}", async (
            Guid id,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "delete from public.facility_zones where id = @id and organization_id = @org_id;";
            cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
            cmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
            int affected;
            try
            {
                affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (PostgresException postgres) when (postgres.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RaiseException)
            {
                return EndpointHelpers.InUse("This grow room still has trays, batches or history attached. Archive it instead.");
            }

            return affected > 0 ? Results.NoContent() : Results.NotFound();
        })
        .WithName("DeleteFacilityZone")
        .RequirePermission("facilities:manage");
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
        .WithName("ListCrops");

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
                return Results.NotFound();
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

            if (request.BotanicalName is not null) crop.BotanicalName = EndpointHelpers.NullIfBlank(request.BotanicalName);
            if (request.ColorHex is not null) crop.ColorHex = EndpointHelpers.NullIfBlank(request.ColorHex);
            if (request.Description is not null) crop.Description = EndpointHelpers.NullIfBlank(request.Description);
            if (request.IsActive is { } isActive) crop.IsActive = isActive;

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(CropResponse.From(crop)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateCrop")
        .RequirePermission("crops:manage");

        // An unused crop is removed along with its varieties and recipes. Once
        // anything was grown, stocked or sold from it, it is archived instead so
        // that history keeps pointing at a real record.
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
                return Results.NotFound();
            }

            db.Crops.Remove(crop);
            if (await EndpointHelpers.TryDeleteAsync(db, cancellationToken).ConfigureAwait(false))
            {
                return Results.NoContent();
            }

            var archived = await db.Crops.FirstAsync(record => record.Id == id, cancellationToken).ConfigureAwait(false);
            archived.IsActive = false;

            var varieties = await db.CropVarieties
                .Where(variety => variety.CropId == id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var varietyIds = varieties.Select(variety => (Guid?)variety.Id).ToList();
            varieties.ForEach(variety => variety.IsActive = false);

            var recipes = await db.GrowingRecipes
                .Where(recipe => varietyIds.Contains(recipe.CropVarietyId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            recipes.ForEach(recipe => recipe.IsActive = false);

            return await EndpointHelpers.SaveAsync(db, () => Results.NoContent(), cancellationToken).ConfigureAwait(false);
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
        .WithName("ListVarieties");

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
                ? Results.NotFound()
                : Results.Ok(VarietyResponse.From(variety));
        })
        .WithName("GetVariety");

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
                return Results.NotFound();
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

            return Results.Ok(recipes.Select(RecipeResponse.From).ToList());
        })
        .WithName("ListRecipes");

        group.MapGet("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var recipe = await db.GrowingRecipes
                .AsNoTracking()
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            return recipe is null
                ? Results.NotFound()
                : Results.Ok(RecipeResponse.From(recipe));
        })
        .WithName("GetRecipe");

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

            db.GrowingRecipes.Add(recipe);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/recipes/{recipe.Id}", RecipeResponse.From(recipe)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateRecipe")
        .RequirePermission("recipes:create");

        // Batches snapshot the recipe when they are planned, so edits here only
        // shape future batches.
        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateRecipeRequest request,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var recipe = await db.GrowingRecipes
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (recipe is null)
            {
                return Results.NotFound();
            }

            if (request.RecipeType is not null
                && (!PgEnum.TryParse<RecipeType>(request.RecipeType, out var recipeType) || recipeType != recipe.RecipeType))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.RecipeType),
                    "A recipe's type cannot change. Create a new recipe instead.");
            }

            if (request.Name is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Name))
                {
                    return EndpointHelpers.Invalid(nameof(request.Name), "Name cannot be blank.");
                }

                recipe.Name = request.Name.Trim();
            }

            if (request.SeedDensityGrams is { } density)
            {
                if (density <= 0)
                {
                    return EndpointHelpers.Invalid(nameof(request.SeedDensityGrams), "Seed density must be greater than zero.");
                }

                recipe.SeedDensityGrams = density;
            }

            if (request.ExpectedYieldGrams is { } yield)
            {
                if (yield <= 0)
                {
                    return EndpointHelpers.Invalid(nameof(request.ExpectedYieldGrams), "Expected yield must be greater than zero.");
                }

                recipe.ExpectedYieldGrams = yield;
            }

            if (request.SoakHours is { } soak)
            {
                if (soak is < 0 or > 168)
                {
                    return EndpointHelpers.Invalid(nameof(request.SoakHours), "Soak hours must be between 0 and 168.");
                }

                recipe.SoakHours = soak;
            }

            if (request.GerminationDays is < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.GerminationDays), "Germination days cannot be negative.");
            }

            if (request.LightDays is < 0)
            {
                return EndpointHelpers.Invalid(nameof(request.LightDays), "Light days cannot be negative.");
            }

            recipe.GerminationDays = request.GerminationDays ?? recipe.GerminationDays;
            recipe.LightDays = request.LightDays ?? recipe.LightDays;
            if (recipe.GerminationDays + recipe.LightDays <= 0)
            {
                return EndpointHelpers.Invalid(nameof(request.LightDays), "The grow cycle must be at least part of a day.");
            }

            if (request.TraySize is not null)
            {
                if (!PgEnum.TryParse<TraySize>(request.TraySize, out var traySize))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.TraySize),
                        $"Unknown tray size. Expected one of: {string.Join(", ", PgEnum.Labels<TraySize>())}.");
                }

                recipe.TraySize = traySize;
            }

            if (request.Medium is not null)
            {
                if (!PgEnum.TryParse<GrowingMedium>(request.Medium, out var medium))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.Medium),
                        $"Unknown medium. Expected one of: {string.Join(", ", PgEnum.Labels<GrowingMedium>())}.");
                }

                recipe.Medium = medium;
            }

            if (request.Description is not null) recipe.Description = EndpointHelpers.NullIfBlank(request.Description);
            if (request.IsActive is { } isActive) recipe.IsActive = isActive;

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(RecipeResponse.From(recipe)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateRecipe")
        .RequirePermission("recipes:edit");

        // Deleting would null out growing_recipe_id on past batches, so a recipe
        // that has been used is archived instead.
        group.MapDelete("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var recipe = await db.GrowingRecipes
                .FirstOrDefaultAsync(record => record.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (recipe is null)
            {
                return Results.NotFound();
            }

            var used = await db.Batches
                .AnyAsync(batch => batch.GrowingRecipeId == id, cancellationToken)
                .ConfigureAwait(false);

            if (!used)
            {
                db.GrowingRecipes.Remove(recipe);
                if (await EndpointHelpers.TryDeleteAsync(db, cancellationToken).ConfigureAwait(false))
                {
                    return Results.NoContent();
                }

                recipe = await db.GrowingRecipes.FirstAsync(record => record.Id == id, cancellationToken).ConfigureAwait(false);
            }

            recipe.IsActive = false;
            recipe.IsDefault = false;

            return await EndpointHelpers.SaveAsync(db, () => Results.NoContent(), cancellationToken).ConfigureAwait(false);
        })
        .WithName("DeleteRecipe")
        .RequirePermission("recipes:delete");
    }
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
    string? PostalCode = null)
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
        record.PostalCode);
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
    public int? RacksCount { get; init; }
    public int? TotalTraySlots { get; init; }
}

public sealed record CreateCropRequest
{
    public string Name { get; init; } = string.Empty;

    public string? BotanicalName { get; init; }

    public string? Category { get; init; }

    public string? ColorHex { get; init; }

    public string? Description { get; init; }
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

public sealed record CropResponse(
    Guid Id,
    string Name,
    string? BotanicalName,
    string Category,
    string? ColorHex,
    bool IsActive)
{
    public static CropResponse From(CropRecord record) => new(
        record.Id,
        record.Name,
        record.BotanicalName,
        PgEnum.Label(record.CropCategory),
        record.ColorHex,
        record.IsActive);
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
}

public sealed record UpdateRecipeRequest
{
    public string? Name { get; init; }

    public string? Description { get; init; }

    public string? RecipeType { get; init; }

    public string? TraySize { get; init; }

    public string? Medium { get; init; }

    public decimal? SeedDensityGrams { get; init; }

    public decimal? SoakHours { get; init; }

    public decimal? GerminationDays { get; init; }

    public decimal? LightDays { get; init; }

    public decimal? ExpectedYieldGrams { get; init; }

    public bool? IsActive { get; init; }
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
    bool IsActive)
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
        record.IsActive);
}
