using System.Text;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Turns a dispatcher-parsed spreadsheet into packed farm orders for one day.
/// A stop attaches to a customer only when that phone or email is already on
/// the farm, and that customer is left unchanged. Anyone else shares one
/// inactive holder, because an order needs a customer. Inventory is skipped.
/// Re-upload replaces that day's still-open imported stops and leaves
/// out-for-delivery and delivered alone.
/// </summary>
public static partial class DeliveryImport
{
    public const int MaxStops = 300;
    public const string NotesPrefix = "spreadsheet:";
    /// <summary>Account number of the inactive customer spreadsheet stops share when they match nobody.</summary>
    public const string RouteHolderAccount = "spreadsheet-stops";
    const string RouteHolderName = "Delivery stops";
    const int MaxOrderNumberAttempts = 8;
    const int StopLineNameLength = 150;
    const string StopLineFallback = "Delivery stop";

    public static bool IsSpreadsheetNotes(string? notes) =>
        !string.IsNullOrEmpty(notes) && notes.StartsWith(NotesPrefix, StringComparison.Ordinal);

    public static async Task<IResult> ImportAsync(
        HttpContext http,
        [FromBody] ImportRequest? request,
        [FromServices] MicroFarmDbContext db,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IRealtimeEventService realtime,
        [FromServices] IGoogleRoutes google,
        CancellationToken cancellationToken)
    {
        if (caller.UserId is not { } userId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        var body = request ?? new ImportRequest(null, null, null, null);
        var stops = body.Stops ?? [];
        if (stops.Count > MaxStops)
        {
            return EndpointHelpers.Invalid(nameof(ImportRequest.Stops), $"Keep the file to {MaxStops} stops.");
        }

        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
        var (facilityId, facilityError) = await DefaultFacility.ResolveAsync(
            db, scope, body.FacilityId, "facilityId", cancellationToken).ConfigureAwait(false);
        if (facilityError is not null)
        {
            return facilityError;
        }

        var pickupError = ValidatePickup(body.Pickup);
        if (pickupError is not null)
        {
            return pickupError;
        }

        var day = body.Date ?? await FarmCalendar.TodayAsync(db, facilityId, cancellationToken).ConfigureAwait(false);
        var parsed = ParseStops(stops, day);
        if (parsed.Error is not null)
        {
            return parsed.Error;
        }

        var routeDrivers = new HashSet<Guid>();
        var result = await EndpointHelpers.ExecuteAsCallerAsync(
            dataSource,
            userId,
            async (connection, transaction) =>
            {
                await LockDayAsync(connection, transaction, orgId, day, cancellationToken).ConfigureAwait(false);
                var facility = await LoadFacilityAsync(connection, transaction, orgId, facilityId, cancellationToken)
                    .ConfigureAwait(false);
                if (facility is null)
                {
                    return EndpointHelpers.Invalid("facilityId", "Facility not found.");
                }

                var pickupUpdated = await SavePickupAsync(
                    connection, transaction, orgId, facilityId, body.Pickup, cancellationToken).ConfigureAwait(false);

                var created = 0;
                var updated = 0;
                var skipped = 0;
                var resolved = await ResolveDriversAsync(connection, transaction, orgId, parsed.Rows, cancellationToken)
                    .ConfigureAwait(false);
                if (resolved.Error is not null)
                {
                    return resolved.Error;
                }

                var keep = new List<string>(resolved.Rows.Count);
                foreach (var row in resolved.Rows)
                {
                    keep.Add(row.Notes);
                    var applied = await UpsertStopAsync(
                        connection, transaction, orgId, facility, day, row, cancellationToken)
                        .ConfigureAwait(false);
                    if (row.DriverId is Guid driverId && applied is StopApply.Created or StopApply.Updated)
                    {
                        routeDrivers.Add(driverId);
                    }

                    if (applied == StopApply.Created)
                    {
                        created++;
                    }
                    else if (applied == StopApply.Updated)
                    {
                        updated++;
                    }
                    else
                    {
                        skipped++;
                    }
                }

                var cancelled = await CancelLeftoversAsync(
                    connection, transaction, orgId, day, keep, cancellationToken).ConfigureAwait(false);
                return Results.Ok(new ImportResponse(day, created, updated, cancelled, skipped, pickupUpdated));
            },
            cancellationToken).ConfigureAwait(false);

        if (result is IStatusCodeHttpResult { StatusCode: 200 })
        {
            realtime.Publish(orgId, "delivery.updated", new { date = day, source = "spreadsheet" });
            foreach (var driverId in routeDrivers)
            {
                await DeliveryRouting.TryOptimizeAssignedDriverAsync(
                    http, dataSource, google, realtime, orgId, userId, driverId, day, facilityId, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return result;
    }

    static IResult? ValidatePickup(ImportPickup? pickup)
    {
        if (pickup?.Latitude is not double latitude || pickup.Longitude is not double longitude)
        {
            return null;
        }

        if (latitude is < -90 or > 90 || longitude is < -180 or > 180)
        {
            return EndpointHelpers.Invalid("pickup", "Pickup location is out of range.");
        }

        return null;
    }

    static ParsedStops ParseStops(IReadOnlyList<ImportStop> stops, DateOnly day)
    {
        var rows = new List<ParsedStop>(stops.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var phones = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < stops.Count; i++)
        {
            var stop = stops[i];
            var orderId = Clip(stop.OrderId, 80);
            var digits = PhoneDigits(stop.Phone);
            if (orderId is null && digits is null)
            {
                return new ParsedStops([], EndpointHelpers.Invalid($"stops[{i}]", "Each stop needs a phone number or an order id."));
            }

            if (stop.Latitude is not double latitude || stop.Longitude is not double longitude)
            {
                return new ParsedStops([], EndpointHelpers.Invalid($"stops[{i}]", "Each stop needs a map pin."));
            }

            if (latitude is < -90 or > 90 || longitude is < -180 or > 180)
            {
                return new ParsedStops([], EndpointHelpers.Invalid($"stops[{i}]", "Stop location is out of range."));
            }

            string key;
            if (orderId is not null)
            {
                key = $"id:{orderId}";
                if (!seen.Add(key))
                {
                    return new ParsedStops([], EndpointHelpers.Invalid($"stops[{i}]", "This file lists the same stop twice."));
                }
            }
            else
            {
                phones[digits!] = phones.GetValueOrDefault(digits!) + 1;
                var n = phones[digits!];
                key = n == 1 ? $"phone:{digits}" : $"phone:{digits}:{n}";
            }

            var notes = $"{NotesPrefix}{day:yyyy-MM-dd}:{key}";

            rows.Add(new ParsedStop(
                Clip(stop.Name, 150) ?? "Customer",
                Clip(stop.Phone, 50),
                digits,
                NormalizeEmail(stop.Email),
                Clip(stop.Address, 255),
                Clip(stop.PackDetails, 500),
                latitude,
                longitude,
                notes,
                Clip(stop.AssignedTo, 100),
                null));
        }

        return new ParsedStops(rows, null);
    }

    static async Task<ParsedStops> ResolveDriversAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        IReadOnlyList<ParsedStop> rows,
        CancellationToken cancellationToken)
    {
        if (!rows.Any(row => !string.IsNullOrEmpty(row.AssignedTo)))
        {
            return new ParsedStops(rows, null);
        }

        var people = new List<FarmPerson>();
        await using (var cmd = EndpointHelpers.Sql(connection, transaction, """
            select m.user_id,
                   coalesce(nullif(btrim(m.display_name), ''), split_part(u.email, '@', 1), 'Driver'),
                   'deliveries:complete' in (select private.membership_permission_codes(m.id))
            from public.organization_memberships m
            join auth.users u on u.id = m.user_id
            where m.organization_id = @org_id and m.status = 'active' and m.user_id is not null
            """))
        {
            cmd.Parameters.AddWithValue("org_id", orgId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                people.Add(new FarmPerson(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2)));
            }
        }

        var assigned = new List<ParsedStop>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (string.IsNullOrEmpty(row.AssignedTo))
            {
                assigned.Add(row);
                continue;
            }

            var key = PersonKey(row.AssignedTo);
            var matches = people.Where(person => PersonKey(person.Name) == key).ToList();
            if (matches.Count == 0)
            {
                return new ParsedStops([], EndpointHelpers.Invalid(
                    $"stops[{i}].assignedTo",
                    $"{row.Name}: \"{row.AssignedTo}\" is not on this farm."));
            }

            var drivers = matches.Where(person => person.CanDeliver).ToList();
            if (drivers.Count == 1)
            {
                assigned.Add(row with { DriverId = drivers[0].Id });
                continue;
            }

            if (drivers.Count == 0)
            {
                return new ParsedStops([], EndpointHelpers.Invalid(
                    $"stops[{i}].assignedTo",
                    $"{row.Name}: \"{row.AssignedTo}\" is on this farm but can't take deliveries."));
            }

            return new ParsedStops([], EndpointHelpers.Invalid(
                $"stops[{i}].assignedTo",
                $"{row.Name}: more than one driver is named \"{row.AssignedTo}\"."));
        }

        return new ParsedStops(assigned, null);
    }

    static string PersonKey(string value)
    {
        var parts = value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts).ToLowerInvariant();
    }

    static async Task LockDayAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        DateOnly day,
        CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(connection, transaction, "select pg_advisory_xact_lock(hashtextextended(@key, 0))");
        cmd.Parameters.AddWithValue("key", $"delivery-import:{orgId:D}:{day:yyyy-MM-dd}");
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    static async Task<FacilityRow?> LoadFacilityAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid facilityId,
        CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(connection, transaction, """
            select f.address_line1, f.city, f.postal_code, f.country::text, o.currency
            from public.facilities f
            join public.organizations o on o.id = f.organization_id
            where f.id = @facility_id and f.organization_id = @org_id
            """);
        cmd.Parameters.AddWithValue("facility_id", facilityId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        return new FacilityRow(
            facilityId,
            Clip(Text(0), 255) ?? "Delivery",
            Clip(Text(1), 100) ?? "Hyderabad",
            Clip(Text(2), 20) ?? "",
            (Text(3) ?? "IN").Trim(),
            (Text(4) ?? "INR").Trim());
    }

    static async Task<bool> SavePickupAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid facilityId,
        ImportPickup? pickup,
        CancellationToken cancellationToken)
    {
        if (pickup?.Latitude is not double latitude || pickup.Longitude is not double longitude)
        {
            return false;
        }

        var label = Clip(pickup.Address, 500) ?? Clip(pickup.Name, 120);
        await using var cmd = EndpointHelpers.Sql(connection, transaction, """
            update public.facilities
            set pickup_latitude = @lat,
                pickup_longitude = @lng,
                pickup_label = @label,
                pickup_is_override = false,
                updated_at = now()
            where id = @facility_id and organization_id = @org_id
            """);
        cmd.Parameters.AddWithValue("lat", latitude);
        cmd.Parameters.AddWithValue("lng", longitude);
        cmd.Parameters.AddTyped("label", NpgsqlDbType.Text, label);
        cmd.Parameters.AddWithValue("facility_id", facilityId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    static async Task<StopApply> UpsertStopAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        FacilityRow facility,
        DateOnly day,
        ParsedStop row,
        CancellationToken cancellationToken)
    {
        var lineName = Clip(row.PackDetails, StopLineNameLength) ?? StopLineFallback;
        var existing = await FindImportedAsync(connection, transaction, orgId, day, row.Notes, cancellationToken)
            .ConfigureAwait(false);
        var customerId = await ResolveCustomerAsync(connection, transaction, orgId, facility, row, cancellationToken)
            .ConfigureAwait(false);
        var line1 = row.Address ?? facility.Line1;
        var city = facility.City;
        var postal = facility.PostalCode;
        var country = facility.Country.Length == 2 ? facility.Country : "IN";
        var composed = DeliveryRouting.AddressOf(line1, null, city, null, postal, country);

        if (existing is { } found)
        {
            if (found.Status is not "packed")
            {
                return StopApply.Skipped;
            }

            await using var update = EndpointHelpers.Sql(connection, transaction, """
                update public.sales_orders
                set customer_id = @customer_id,
                    delivery_recipient_name = @name,
                    delivery_phone = @phone,
                    delivery_email = @email,
                    delivery_address_line1 = @line1,
                    delivery_city = @city,
                    delivery_postal_code = @postal,
                    delivery_country = @country,
                    delivery_instructions = @pack,
                    delivery_latitude = @lat,
                    delivery_longitude = @lng,
                    delivery_geocoded_address = @geocoded,
                    delivery_geocode_partial = false,
                    assigned_driver_user_id = case when @set_driver then @driver else assigned_driver_user_id end,
                    delivery_handback_reason = case when @set_driver then null else delivery_handback_reason end,
                    delivery_handback_at = case when @set_driver then null else delivery_handback_at end,
                    updated_at = now()
                where id = @id and organization_id = @org_id and status = 'packed'::public.sales_order_status
                """);
            update.Parameters.AddWithValue("customer_id", customerId);
            update.Parameters.AddWithValue("name", row.Name);
            update.Parameters.AddTyped("phone", NpgsqlDbType.Varchar, row.Phone);
            update.Parameters.AddTyped("email", NpgsqlDbType.Varchar, row.Email);
            update.Parameters.AddWithValue("line1", line1);
            update.Parameters.AddWithValue("city", city);
            update.Parameters.AddWithValue("postal", postal);
            update.Parameters.AddWithValue("country", country);
            update.Parameters.AddTyped("pack", NpgsqlDbType.Text, row.PackDetails);
            update.Parameters.AddWithValue("lat", row.Latitude);
            update.Parameters.AddWithValue("lng", row.Longitude);
            update.Parameters.AddWithValue("geocoded", composed);
            update.Parameters.AddWithValue("set_driver", row.DriverId is not null);
            update.Parameters.AddTyped("driver", NpgsqlDbType.Uuid, row.DriverId);
            update.Parameters.AddWithValue("id", found.Id);
            update.Parameters.AddWithValue("org_id", orgId);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await RenameNoteLineAsync(connection, transaction, orgId, found.Id, lineName, cancellationToken)
                .ConfigureAwait(false);
            return StopApply.Updated;
        }

        var orderId = Guid.NewGuid();
        for (var attempt = 1; ; attempt++)
        {
            await transaction.SaveAsync("order_number", cancellationToken).ConfigureAwait(false);
            var orderNumber = await OrderNumbers.NextAsync(connection, transaction, orgId, OrderNumbers.Farm, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                await using var insert = EndpointHelpers.Sql(connection, transaction, """
                    insert into public.sales_orders (
                        id, organization_id, facility_id, customer_id, order_number, status,
                        order_date, target_delivery_date, currency,
                        subtotal_amount, discount_amount, tax_amount, total_amount,
                        delivery_recipient_name, delivery_phone, delivery_email,
                        delivery_address_line1, delivery_city, delivery_postal_code, delivery_country,
                        delivery_instructions, delivery_latitude, delivery_longitude,
                        delivery_geocoded_address, delivery_geocode_partial, internal_notes,
                        assigned_driver_user_id)
                    values (
                        @id, @org_id, @facility_id, @customer_id, @order_number,
                        'packed'::public.sales_order_status,
                        @day, @day, @currency,
                        0, 0, 0, 0,
                        @name, @phone, @email,
                        @line1, @city, @postal, @country,
                        @pack, @lat, @lng, @geocoded, false, @notes, @driver)
                    """);
                insert.Parameters.AddWithValue("id", orderId);
                insert.Parameters.AddWithValue("org_id", orgId);
                insert.Parameters.AddWithValue("facility_id", facility.Id);
                insert.Parameters.AddWithValue("customer_id", customerId);
                insert.Parameters.AddWithValue("order_number", orderNumber);
                insert.Parameters.AddWithValue("day", day);
                insert.Parameters.AddWithValue("currency", facility.Currency);
                insert.Parameters.AddWithValue("name", row.Name);
                insert.Parameters.AddTyped("phone", NpgsqlDbType.Varchar, row.Phone);
                insert.Parameters.AddTyped("email", NpgsqlDbType.Varchar, row.Email);
                insert.Parameters.AddWithValue("line1", line1);
                insert.Parameters.AddWithValue("city", city);
                insert.Parameters.AddWithValue("postal", postal);
                insert.Parameters.AddWithValue("country", country);
                insert.Parameters.AddTyped("pack", NpgsqlDbType.Text, row.PackDetails);
                insert.Parameters.AddWithValue("lat", row.Latitude);
                insert.Parameters.AddWithValue("lng", row.Longitude);
                insert.Parameters.AddWithValue("geocoded", composed);
                insert.Parameters.AddWithValue("notes", row.Notes);
                insert.Parameters.AddTyped("driver", NpgsqlDbType.Uuid, row.DriverId);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (PostgresException exception) when (
                exception.SqlState == PostgresErrorCodes.UniqueViolation
                && exception.ConstraintName == "uq_sales_orders_org_number"
                && attempt < MaxOrderNumberAttempts)
            {
                await transaction.RollbackAsync("order_number", cancellationToken).ConfigureAwait(false);
            }
        }

        await using var line = EndpointHelpers.Sql(connection, transaction, """
            insert into public.sales_order_lines (
                organization_id, sales_order_id, line_number, product_name, product_sku,
                quantity_ordered, unit_price)
            values (@org_id, @order_id, 1, @name, '', 1, 0)
            """);
        line.Parameters.AddWithValue("org_id", orgId);
        line.Parameters.AddWithValue("order_id", orderId);
        line.Parameters.AddWithValue("name", lineName);
        await line.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return StopApply.Created;
    }

    /// <summary>
    /// A spreadsheet stop's line is the pack note, not a catalog product.
    /// A line that already points at a real product is left alone.
    /// </summary>
    static async Task RenameNoteLineAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid orderId,
        string lineName,
        CancellationToken cancellationToken)
    {
        await using var note = EndpointHelpers.Sql(connection, transaction, """
            update public.sales_order_lines
            set product_name = @name,
                product_sku = '',
                updated_at = now()
            where sales_order_id = @id
              and organization_id = @org_id
              and line_number = 1
              and product_id is null
            """);
        note.Parameters.AddWithValue("name", lineName);
        note.Parameters.AddWithValue("id", orderId);
        note.Parameters.AddWithValue("org_id", orgId);
        await note.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    static async Task<(Guid Id, string Status)?> FindImportedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        DateOnly day,
        string notes,
        CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(connection, transaction, """
            select id, status::text
            from public.sales_orders
            where organization_id = @org_id
              and target_delivery_date = @day
              and internal_notes = @notes
              and status <> 'cancelled'::public.sales_order_status
            order by created_at desc
            limit 1
            """);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("day", day);
        cmd.Parameters.AddWithValue("notes", notes);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return (reader.GetGuid(0), reader.GetString(1));
    }

    /// <summary>
    /// A spreadsheet row is not a customer. Link a person who is already on the farm, and leave them as they are.
    /// Otherwise use the one inactive holder this farm keeps for route stops.
    /// </summary>
    static async Task<Guid> ResolveCustomerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        FacilityRow facility,
        ParsedStop row,
        CancellationToken cancellationToken)
    {
        if (await FindCustomerAsync(connection, transaction, orgId, row, cancellationToken).ConfigureAwait(false) is { } id)
        {
            return id;
        }

        return await RouteHolderAsync(connection, transaction, orgId, facility, cancellationToken).ConfigureAwait(false);
    }

    static async Task<Guid?> FindCustomerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        ParsedStop row,
        CancellationToken cancellationToken)
    {
        if (row.PhoneDigits is null && row.Email is null)
        {
            return null;
        }

        await using var find = EndpointHelpers.Sql(connection, transaction, """
            select id
            from public.customers
            where organization_id = @org_id
              and account_number is distinct from @holder
              and (
                (@digits::text is not null
                 and right(regexp_replace(coalesce(phone, ''), '\D', '', 'g'), 10) = @digits)
                or (@email::text is not null and lower(email) = @email)
              )
            order by
              case
                when @digits::text is not null
                     and right(regexp_replace(coalesce(phone, ''), '\D', '', 'g'), 10) = @digits then 0
                else 1
              end,
              is_active desc,
              created_at
            limit 1
            """);
        find.Parameters.AddWithValue("org_id", orgId);
        find.Parameters.AddWithValue("holder", RouteHolderAccount);
        find.Parameters.AddTyped("digits", NpgsqlDbType.Text, row.PhoneDigits);
        find.Parameters.AddTyped("email", NpgsqlDbType.Text, row.Email);
        await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? reader.GetGuid(0) : null;
    }

    static async Task<Guid> RouteHolderAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        FacilityRow facility,
        CancellationToken cancellationToken)
    {
        if (await FindHolderAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return existing;
        }

        await transaction.SaveAsync("route_holder", cancellationToken).ConfigureAwait(false);
        try
        {
            await using var insert = EndpointHelpers.Sql(connection, transaction, """
                insert into public.customers (
                    organization_id, name, account_number, customer_type, currency,
                    delivery_address_line1, delivery_city, delivery_postal_code, delivery_country,
                    is_active)
                values (
                    @org_id, @name, @account, 'direct_consumer'::public.customer_type, @currency,
                    @line1, @city, @postal, @country,
                    false)
                returning id
                """);
            insert.Parameters.AddWithValue("org_id", orgId);
            insert.Parameters.AddWithValue("name", RouteHolderName);
            insert.Parameters.AddWithValue("account", RouteHolderAccount);
            insert.Parameters.AddWithValue("currency", facility.Currency);
            insert.Parameters.AddWithValue("line1", facility.Line1);
            insert.Parameters.AddWithValue("city", facility.City);
            insert.Parameters.AddWithValue("postal", facility.PostalCode);
            insert.Parameters.AddWithValue("country", facility.Country.Length == 2 ? facility.Country : "IN");
            return (Guid)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }
        catch (PostgresException exception) when (
            exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName == "uq_customers_org_account")
        {
            await transaction.RollbackAsync("route_holder", cancellationToken).ConfigureAwait(false);
            if (await FindHolderAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false) is { } id)
            {
                return id;
            }

            throw;
        }
    }

    static async Task<Guid?> FindHolderAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        await using var find = EndpointHelpers.Sql(connection, transaction, """
            select id
            from public.customers
            where organization_id = @org_id and account_number = @account
            limit 1
            """);
        find.Parameters.AddWithValue("org_id", orgId);
        find.Parameters.AddWithValue("account", RouteHolderAccount);
        await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? reader.GetGuid(0) : null;
    }

    static async Task<int> CancelLeftoversAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        DateOnly day,
        IReadOnlyList<string> keep,
        CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(connection, transaction, """
            update public.sales_orders
            set status = 'cancelled'::public.sales_order_status,
                updated_at = now()
            where organization_id = @org_id
              and target_delivery_date = @day
              and status = 'packed'::public.sales_order_status
              and internal_notes like @prefix || '%'
              and not (internal_notes = any (@keep))
            """);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("day", day);
        cmd.Parameters.AddWithValue("prefix", $"{NotesPrefix}{day:yyyy-MM-dd}:");
        cmd.Parameters.Add(new NpgsqlParameter("keep", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = keep.Count == 0 ? Array.Empty<string>() : keep.ToArray(),
        });
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    static string? Clip(string? value, int max)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    static string? PhoneDigits(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
        {
            return null;
        }

        var digits = new StringBuilder(phone.Length);
        foreach (var ch in phone)
        {
            if (char.IsAsciiDigit(ch))
            {
                digits.Append(ch);
            }
        }

        if (digits.Length == 0)
        {
            return null;
        }

        var value = digits.ToString();
        return value.Length <= 10 ? value : value[^10..];
    }

    static string? NormalizeEmail(string? email)
    {
        var clipped = Clip(email, 255)?.ToLowerInvariant();
        return clipped is not null && EmailPattern().IsMatch(clipped) ? clipped : null;
    }

    [GeneratedRegex(@"^[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    public sealed record ImportRequest(
        DateOnly? Date,
        Guid? FacilityId,
        ImportPickup? Pickup,
        IReadOnlyList<ImportStop>? Stops);

    public sealed record ImportPickup(string? Name, string? Address, double? Latitude, double? Longitude);

    public sealed record ImportStop(
        string? Name,
        string? Phone,
        string? Email,
        string? Address,
        string? PackDetails,
        string? OrderId,
        double? Latitude,
        double? Longitude,
        string? AssignedTo = null);

    public sealed record ImportResponse(
        DateOnly Date,
        int Created,
        int Updated,
        int Cancelled,
        int Skipped,
        bool PickupUpdated);

    sealed record ParsedStops(IReadOnlyList<ParsedStop> Rows, IResult? Error);

    sealed record ParsedStop(
        string Name,
        string? Phone,
        string? PhoneDigits,
        string? Email,
        string? Address,
        string? PackDetails,
        double Latitude,
        double Longitude,
        string Notes,
        string? AssignedTo,
        Guid? DriverId);

    sealed record FacilityRow(Guid Id, string Line1, string City, string PostalCode, string Country, string Currency);

    sealed record FarmPerson(Guid Id, string Name, bool CanDeliver);

    enum StopApply
    {
        Created,
        Updated,
        Skipped,
    }
}
