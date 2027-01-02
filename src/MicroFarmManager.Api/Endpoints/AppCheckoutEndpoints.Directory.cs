using System.Globalization;
using System.Security.Claims;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Shiso's farm directory: the farms that deliver to a pincode. Public farm data only; nothing about
/// customers, and no phone, email, tax id, UPI id, street address or exact location.
/// </summary>
public static partial class AppCheckoutEndpoints
{
    private const int DirectoryDefaultLimit = 20;
    private const int DirectoryMaxLimit = 50;
    private const int DirectoryLookaheadDays = 42;
    private const int DirectoryMaxCategories = 5;
    private const string DirectoryCacheControl = "private, max-age=60";

    private static readonly MemoryCache DirectoryCache = new(new MemoryCacheOptions { SizeLimit = 2000 });

    private static async Task<IResult> ListFarmsAsync(
        [FromQuery] string? scope,
        [FromQuery] string? pincode,
        [FromQuery] int? limit,
        [FromQuery] string? cursor,
        ClaimsPrincipal user,
        HttpResponse response,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        [FromServices] IConfiguration configuration,
        [FromServices] ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (NormalizeScope(scope) != "shiso")
        {
            return EndpointHelpers.Invalid("scope", "Scope must be shiso.");
        }

        var postalCode = pincode?.Trim();
        if (postalCode is not { Length: 6 } || !postalCode.All(char.IsAsciiDigit))
        {
            return EndpointHelpers.Invalid("pincode", "Enter a six-digit pincode.");
        }

        if (limit is < 1 or > DirectoryMaxLimit)
        {
            return EndpointHelpers.Invalid("limit", $"Limit is 1 to {DirectoryMaxLimit}.");
        }

        var offset = 0;
        if (!string.IsNullOrEmpty(cursor)
            && (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset) || offset > 10_000))
        {
            return EndpointHelpers.Invalid("cursor", "That cursor is not valid.");
        }

        var pageSize = limit ?? DirectoryDefaultLimit;
        response.Headers.CacheControl = DirectoryCacheControl;

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (!await HasAppAccountAsync(conn, userId, "shiso", cancellationToken))
        {
            response.Headers.CacheControl = "no-store";
            return await PersonErrorAsync(conn, userId, cancellationToken, "finding farms");
        }

        var cacheSeconds = Math.Max(0, configuration.GetValue("AppDirectory:CacheSeconds", 60));
        var cacheKey = $"{postalCode}|{offset}|{pageSize}";
        if (cacheSeconds == 0 || !DirectoryCache.TryGetValue(cacheKey, out DirectoryPage? page) || page is null)
        {
            page = await BuildDirectoryPageAsync(
                conn, dataSource, secrets, postalCode, offset, pageSize, cancellationToken);
            if (cacheSeconds > 0)
            {
                DirectoryCache.Set(
                    cacheKey,
                    page,
                    new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(cacheSeconds) });
            }
        }

        // One row per user, pincode and day. Best effort: a failed note must not fail the search.
        if (offset == 0)
        {
            await RecordPincodeSearchAsync(conn, userId, postalCode, page.TotalFarms, loggers, cancellationToken);
        }

        return Results.Ok(new
        {
            pincode = postalCode,
            farms = page.Farms,
            nextCursor = page.NextCursor,
        });
    }

    private static async Task RecordPincodeSearchAsync(
        NpgsqlConnection conn,
        Guid userId,
        string pincode,
        int farmCount,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var cmd = new NpgsqlCommand("""
                insert into public.shiso_pincode_searches (user_id, pincode, farm_count)
                values (@user_id, @pincode, @farm_count)
                on conflict (user_id, pincode, search_day) do update set farm_count = excluded.farm_count
                """, conn);
            cmd.Parameters.AddWithValue("user_id", userId);
            cmd.Parameters.AddWithValue("pincode", pincode);
            cmd.Parameters.AddWithValue("farm_count", farmCount);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException ex)
        {
            loggers.CreateLogger("AppFarmDirectory").LogWarning(ex, "Could not record a pincode search.");
        }
    }

    private static async Task<DirectoryPage> BuildDirectoryPageAsync(
        NpgsqlConnection conn,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        string pincode,
        int offset,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var candidates = new List<DirectoryCandidate>();
        await using (var cmd = new NpgsqlCommand($"""
            select o.id, o.name, o.logo_url, o.hero_image_url, btrim(o.currency), o.timezone,
                   f.city,
                   z.delivery_days, z.cutoff_days_before, z.cutoff_time,
                   coalesce(s.online_payments_enabled, true), coalesce(s.cod_enabled, true),
                   (select count(*) from public.products pr
                    where pr.organization_id = o.id and pr.is_active and pr.publish_shiso),
                   array(select c.name::text from public.storefront_categories c
                         where c.organization_id = o.id and c.publish_shiso
                           and (c.rule is null or exists (
                               select 1 from private.category_products(o.id, c.id) cp
                               join public.products pr on pr.group_id = cp.group_id and pr.organization_id = o.id
                               where pr.is_active and pr.publish_shiso))
                         order by c.sort_order
                         limit @max_categories),
                   {BrandPauses.IsPausedSql("o.id")}
            from (
                select distinct on (organization_id) organization_id, zone_id from (
                    select p.organization_id, p.zone_id, 1 as priority
                    from public.delivery_zone_postal_codes p
                    where p.postal_code = @postal
                    union all
                    select c.organization_id, c.zone_id, 2
                    from public.service_city_pincodes sp
                    join public.delivery_zone_cities c on c.city_id = sp.city_id
                    where sp.postal_code = @postal
                ) hits
                order by organization_id, priority
            ) p
            join public.delivery_zones z
              on z.id = p.zone_id and z.organization_id = p.organization_id and z.is_active
            join public.organizations o on o.id = p.organization_id and o.status = 'active'
            join lateral (
                select city from public.facilities
                where organization_id = o.id
                order by created_at
                limit 1
            ) f on true
            left join public.branded_app_settings s on s.organization_id = o.id
            where exists (
                  select 1 from public.products pr
                  where pr.organization_id = o.id and pr.is_active and pr.publish_shiso)
            """, conn))
        {
            cmd.Parameters.AddWithValue("postal", pincode);
            cmd.Parameters.AddWithValue("max_categories", DirectoryMaxCategories);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                candidates.Add(new DirectoryCandidate(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    new CoveringZone(
                        Guid.Empty,
                        string.Empty,
                        reader.GetFieldValue<short[]>(7),
                        reader.GetInt16(8),
                        reader.GetFieldValue<TimeOnly>(9)),
                    reader.GetBoolean(10),
                    reader.GetBoolean(11),
                    (int)reader.GetInt64(12),
                    reader.GetFieldValue<string[]>(13),
                    !reader.GetBoolean(14)));
            }
        }

        var utcNow = DateTimeOffset.UtcNow;
        var ready = new List<(DirectoryCandidate Farm, bool Online, DateOnly? Next)>();
        foreach (var farm in candidates)
        {
            // A farm can take an order only with cash on delivery, or online pay that is connected.
            var online = farm.OnlineFlag && await GatewayReadyAsync(conn, secrets, farm.Id, cancellationToken);
            if (!farm.CodFlag && !online)
            {
                continue;
            }

            var farmNow = FarmClock.LocalTimeInZone(utcNow, farm.Timezone);
            ready.Add((farm, online, NextDeliveryDate(farm.Zone, farmNow)));
        }

        var ordered = ready
            .OrderBy(r => r.Farm.TakesOrders ? 0 : 1)
            .ThenBy(r => r.Next is null ? 1 : 0)
            .ThenBy(r => r.Next)
            .ThenBy(r => r.Farm.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Farm.Id)
            .ToList();

        var slice = ordered.Skip(offset).Take(pageSize).ToList();
        var farms = new List<DirectoryFarm>(slice.Count);
        foreach (var (farm, online, next) in slice)
        {
            var profile = await HouseholdDeliveryEndpoints.LoadPricingProfileAsync(
                conn, farm.Id, HouseholdDeliveryPricing.ChannelOneTime, cancellationToken);
            var from = await DeliveryChoices.FromAsync(conn, farm.Id, cancellationToken);
            var feeFrom = from is null && profile is { Rates.Count: > 0 }
                && profile.Rates.All(r => r.PricingMode != "flat")
                && profile.Rates.Any(r => r.PricingMode == "distance_bands" && r.Bands.Count > 0);
            farms.Add(new DirectoryFarm(
                farm.Id,
                farm.Name,
                farm.LogoUrl,
                farm.HeroUrl,
                farm.City,
                farm.Currency,
                from?.Charge ?? HouseholdDeliveryPricing.DisplayCharge(profile),
                feeFrom,
                from is null ? profile?.FreeDeliveryLimit : from.FreeAbove,
                from is null ? profile?.MinimumOrderAmount : from.MinimumOrder,
                farm.Zone.DeliveryDays,
                next?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                farm.Zone.CutoffText,
                online,
                farm.CodFlag,
                farm.ProductCount,
                farm.Categories,
                farm.TakesOrders));
        }

        var nextOffset = offset + slice.Count;
        return new DirectoryPage(
            farms,
            nextOffset < ordered.Count ? nextOffset.ToString(CultureInfo.InvariantCulture) : null,
            ordered.Count);
    }

    /// <summary>The first day an order can still be placed for, or null when none opens within six weeks.</summary>
    internal static DateOnly? NextDeliveryDate(CoveringZone zone, DateTime farmNow)
    {
        var today = DateOnly.FromDateTime(farmNow);
        for (var i = 0; i <= DirectoryLookaheadDays; i++)
        {
            var day = today.AddDays(i);
            if (AppDeliveryCoverage.DeliveryProblem(zone, day, farmNow) is null)
            {
                return day;
            }
        }

        return null;
    }

    private sealed record DirectoryCandidate(
        Guid Id,
        string Name,
        string? LogoUrl,
        string? HeroUrl,
        string Currency,
        string? Timezone,
        string? City,
        CoveringZone Zone,
        bool OnlineFlag,
        bool CodFlag,
        int ProductCount,
        string[] Categories,
        bool TakesOrders);

    private sealed record DirectoryFarm(
        Guid OrganizationId,
        string Name,
        string? LogoUrl,
        string? HeroUrl,
        string? City,
        string Currency,
        decimal DeliveryFee,
        bool DeliveryFeeFrom,
        decimal? FreeDeliveryAbove,
        decimal? MinimumOrder,
        short[] DeliveryDays,
        string? NextDeliveryDate,
        string CutoffTime,
        bool Online,
        bool Cod,
        int ProductCount,
        string[] Categories,
        bool TakesOrders);

    private sealed record DirectoryPage(IReadOnlyList<DirectoryFarm> Farms, string? NextCursor, int TotalFarms);
}
