using System.Globalization;
using MicroFarmManager.Application.Abstractions;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>A farm delivery area that holds a pincode, with the days and cutoff it delivers on.</summary>
/// <param name="DeliveryDays">0 (Sunday) to 6. Empty means any day.</param>
internal sealed record CoveringZone(
    Guid Id,
    string Name,
    short[] DeliveryDays,
    short CutoffDaysBefore,
    TimeOnly CutoffTime)
{
    public string CutoffText => CutoffTime.ToString("HH:mm", CultureInfo.InvariantCulture);
}

/// <summary>
/// Whether a farm delivers to a pincode, shared by the Shiso and farm app serviceability check, quote,
/// checkout, the prepaid card flows and the farm directory. A farm delivers where it has an active
/// delivery area holding the pincode; this is the same match the farm dashboard edits.
/// </summary>
internal static class AppDeliveryCoverage
{
    public const string PincodeNotCovered = "pincode_not_covered";
    public const string FarmNotInShiso = "farm_not_in_shiso";
    public const string NoDeliveryAreas = "no_delivery_areas";
    public const string DeliveryDayNotAvailable = "delivery_day_not_available";

    /// <summary>A true or false expression: @org_id has an active delivery area that covers somewhere.</summary>
    public const string HasAreaSql = """
        exists (
            select 1
            from public.delivery_zones z
            where z.organization_id = @org_id and z.is_active
              and (exists (select 1 from public.delivery_zone_postal_codes p
                           where p.zone_id = z.id and p.organization_id = z.organization_id)
                or exists (select 1 from public.delivery_zone_cities c
                           where c.zone_id = z.id and c.organization_id = z.organization_id)))
        """;

    /// <param name="Zone">The covering area; null when the farm does not deliver there.</param>
    /// <param name="Reason">Why not, when <paramref name="Zone"/> is null.</param>
    public sealed record Result(CoveringZone? Zone, string? Reason);

    /// <summary>
    /// Looks up the active delivery area for a pincode. With <paramref name="requireShisoListing"/>, a farm
    /// with no active product published to Shiso reads as <see cref="FarmNotInShiso"/>.
    /// </summary>
    public static async Task<Result> CheckAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        string? pincode,
        bool requireShisoListing,
        CancellationToken cancellationToken)
    {
        if (requireShisoListing && !await HasShisoProductAsync(conn, tx, organizationId, cancellationToken))
        {
            return new Result(null, FarmNotInShiso);
        }

        if (DeliveryAreas.NormalizePostalCode(pincode) is { } postal)
        {
            await using var match = new NpgsqlCommand("""
                select id, name, delivery_days, cutoff_days_before, cutoff_time from (
                    select z.id, z.name, z.delivery_days, z.cutoff_days_before, z.cutoff_time, 1 as priority
                    from public.delivery_zone_postal_codes p
                    join public.delivery_zones z on z.id = p.zone_id and z.organization_id = p.organization_id
                    where p.organization_id = @org_id and p.postal_code = @postal and z.is_active
                    union all
                    select z.id, z.name, z.delivery_days, z.cutoff_days_before, z.cutoff_time, 2
                    from public.service_city_pincodes sp
                    join public.delivery_zone_cities c on c.city_id = sp.city_id and c.organization_id = @org_id
                    join public.delivery_zones z on z.id = c.zone_id and z.organization_id = c.organization_id
                    where sp.postal_code = @postal and z.is_active
                ) m
                order by priority
                limit 1
                """, conn, tx);
            match.Parameters.AddWithValue("org_id", organizationId);
            match.Parameters.AddWithValue("postal", postal);
            await using var reader = await match.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                return new Result(
                    new CoveringZone(
                        reader.GetGuid(0),
                        reader.GetString(1),
                        reader.GetFieldValue<short[]>(2),
                        reader.GetInt16(3),
                        reader.GetFieldValue<TimeOnly>(4)),
                    null);
            }
        }

        await using var any = new NpgsqlCommand($"select {HasAreaSql}", conn, tx);
        any.Parameters.AddWithValue("org_id", organizationId);
        return new Result(null, await any.ExecuteScalarAsync(cancellationToken) is true ? PincodeNotCovered : NoDeliveryAreas);
    }

    /// <summary>
    /// Null when the area delivers on <paramref name="delivery"/> and its order cutoff has not passed
    /// at <paramref name="farmNow"/> (farm local time); otherwise a sentence to show the customer.
    /// </summary>
    public static string? DeliveryProblem(CoveringZone zone, DateOnly delivery, DateTime farmNow)
    {
        if (!DeliversOnWeekday(zone, (int)delivery.DayOfWeek))
        {
            return "This farm does not deliver to your area on that day.";
        }

        var cutoff = delivery.AddDays(-zone.CutoffDaysBefore).ToDateTime(zone.CutoffTime);
        return cutoff > farmNow ? null : "Orders for that delivery day have closed.";
    }

    public static bool DeliversOnWeekday(CoveringZone zone, int weekday) =>
        zone.DeliveryDays.Length == 0 || zone.DeliveryDays.Contains((short)weekday);

    /// <summary>
    /// The 409 to return when a saved address cannot be served, or null when it can. Pass a delivery date
    /// to also check the day and cutoff, or a weekday for a prepaid card that repeats on one.
    /// </summary>
    public static async Task<IResult?> RequireAsync(
        NpgsqlConnection conn,
        Guid organizationId,
        string farmName,
        string? pincode,
        DateOnly? deliveryDate,
        int? deliveryWeekday,
        CancellationToken cancellationToken)
    {
        var result = await CheckAsync(conn, null, organizationId, pincode, requireShisoListing: false, cancellationToken);
        if (result.Zone is not { } zone)
        {
            return NotDelivered(farmName, pincode?.Trim() ?? string.Empty, result.Reason ?? PincodeNotCovered);
        }

        if (deliveryDate is { } day)
        {
            var farmNow = await FarmLocalNowAsync(conn, organizationId, cancellationToken);
            return DeliveryProblem(zone, day, farmNow) is { } problem ? DayNotAvailable(problem) : null;
        }

        return deliveryWeekday is { } weekday && !DeliversOnWeekday(zone, weekday)
            ? DayNotAvailable("This farm does not deliver to your area on that day.")
            : null;
    }

    public static async Task<DateTime> FarmLocalNowAsync(
        NpgsqlConnection conn, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("select timezone from public.organizations where id = @id", conn);
        cmd.Parameters.AddWithValue("id", organizationId);
        var zone = await cmd.ExecuteScalarAsync(cancellationToken) as string;
        return FarmClock.LocalTimeInZone(DateTimeOffset.UtcNow, zone);
    }

    public static IResult NotDelivered(string farmName, string pincode, string code) =>
        Results.Problem(
            detail: $"{farmName} does not deliver to {pincode} yet.",
            statusCode: StatusCodes.Status409Conflict,
            title: "Not delivered here",
            extensions: new Dictionary<string, object?> { ["code"] = code });

    public static IResult DayNotAvailable(string detail) =>
        Results.Problem(
            detail: detail,
            statusCode: StatusCodes.Status409Conflict,
            title: "Not delivered on that day",
            extensions: new Dictionary<string, object?> { ["code"] = DeliveryDayNotAvailable });

    private static async Task<bool> HasShisoProductAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select exists (
                select 1 from public.products
                where organization_id = @org_id and is_active and publish_shiso)
            """, conn, tx);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is true;
    }
}
