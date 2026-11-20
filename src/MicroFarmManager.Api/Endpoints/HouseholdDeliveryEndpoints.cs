using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Per-channel household delivery profiles (one_time / subscription) with named
/// flat or distance-band rates. Apply-to-both copies the saved profile to both channels.
/// </summary>
public static class HouseholdDeliveryEndpoints
{
    public sealed record BandDto(decimal FromKm, decimal? ToKm, decimal Fee);

    public sealed record RateDto(
        Guid? Id,
        string Name,
        string PricingMode,
        decimal? FlatFee,
        bool Active,
        int SortOrder,
        List<BandDto>? Bands);

    public sealed record HouseholdDeliveryRequest(
        bool ApplyToBoth,
        decimal? FreeDeliveryLimit,
        decimal? MinimumOrderAmount,
        List<RateDto>? Rates);

    public sealed record HouseholdDeliveryResponse(
        string Channel,
        bool ApplyToBoth,
        decimal? FreeDeliveryLimit,
        decimal? MinimumOrderAmount,
        IReadOnlyList<RateDto> Rates);

    public static IEndpointRouteBuilder MapHouseholdDeliveryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/storefront/household-delivery").RequireAuthorization().RequireActiveMember();
        group.MapGet("/", GetAsync).WithName("GetHouseholdDelivery").RequirePermission("crops:view", "crops:manage");
        group.MapPut("/", PutAsync).WithName("PutHouseholdDelivery").RequirePermission("crops:manage");
        return app;
    }

    public static Dictionary<string, string[]> Validate(HouseholdDeliveryRequest request, string? channel)
    {
        var errors = new Dictionary<string, string[]>();
        if (NormalizeChannel(channel) is null)
        {
            errors["channel"] = ["Choose one_time or subscription."];
        }

        Money(errors, "freeDeliveryLimit", request.FreeDeliveryLimit,
            "Enter a free delivery limit of zero or more, with at most two decimal places.");
        Money(errors, "minimumOrderAmount", request.MinimumOrderAmount,
            "Enter a minimum order of zero or more, with at most two decimal places.");

        var rates = request.Rates ?? [];
        if (rates.Count > 40)
        {
            errors["rates"] = ["Add at most 40 delivery rates."];
            return errors;
        }

        for (var i = 0; i < rates.Count; i++)
        {
            var rate = rates[i];
            var prefix = $"rates[{i}]";
            var name = rate.Name?.Trim() ?? "";
            if (name.Length is < 1 or > 80)
            {
                errors[$"{prefix}.name"] = ["Enter a rate name up to 80 characters."];
            }

            var mode = rate.PricingMode?.Trim().ToLowerInvariant();
            if (mode is not ("flat" or "distance_bands"))
            {
                errors[$"{prefix}.pricingMode"] = ["Choose flat or distance_bands."];
                continue;
            }

            if (mode == "flat")
            {
                if (rate.FlatFee is null)
                {
                    errors[$"{prefix}.flatFee"] = ["Enter a flat delivery fee."];
                }
                else
                {
                    Money(errors, $"{prefix}.flatFee", rate.FlatFee,
                        "Enter a flat fee of zero or more, with at most two decimal places.");
                }

                if (rate.Bands is { Count: > 0 })
                {
                    errors[$"{prefix}.bands"] = ["Flat rates cannot include distance bands."];
                }
            }
            else
            {
                if (rate.FlatFee is not null)
                {
                    errors[$"{prefix}.flatFee"] = ["Distance-band rates cannot include a flat fee."];
                }

                var bands = rate.Bands ?? [];
                if (bands.Count == 0)
                {
                    errors[$"{prefix}.bands"] = ["Add at least one distance band."];
                }
                else if (bands.Count > 30)
                {
                    errors[$"{prefix}.bands"] = ["Add at most 30 distance bands."];
                }
                else
                {
                    ValidateBands(errors, prefix, bands);
                }
            }
        }

        return errors;
    }

    /// <summary>
    /// Active rates only, for checkout fee resolution. Falls back to branded_app_settings
    /// when profiles have not been created yet.
    /// </summary>
    public static async Task<HouseholdDeliveryPricing.Profile?> LoadPricingProfileAsync(
        NpgsqlConnection connection,
        Guid organizationId,
        string channel,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(connection, organizationId, channel, cancellationToken).ConfigureAwait(false);
        if (loaded.Profile is not null)
        {
            var active = loaded.Profile.Rates
                .Where(r => r.Active)
                .Select(r => new HouseholdDeliveryPricing.Rate(
                    r.Name,
                    r.PricingMode,
                    r.FlatFee,
                    (r.Bands ?? []).Select(b => new HouseholdDeliveryPricing.Band(b.FromKm, b.ToKm, b.Fee)).ToList()))
                .ToList();

            return new HouseholdDeliveryPricing.Profile(
                loaded.Profile.FreeDeliveryLimit,
                loaded.Profile.MinimumOrderAmount,
                active);
        }

        await using var legacy = new NpgsqlCommand("""
            select coalesce(delivery_charge, 0), free_delivery_limit, minimum_order_amount
            from public.branded_app_settings
            where organization_id = @org_id
            """, connection);
        legacy.Parameters.Add(new NpgsqlParameter("org_id", NpgsqlDbType.Uuid) { Value = organizationId });
        await using var reader = await legacy.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new HouseholdDeliveryPricing.Profile(
            reader.IsDBNull(1) ? null : reader.GetDecimal(1),
            reader.IsDBNull(2) ? null : reader.GetDecimal(2),
            [new HouseholdDeliveryPricing.Rate("Local delivery", "flat", reader.GetDecimal(0), [])]);
    }

    private static async Task<IResult> GetAsync(
        [FromQuery] string? channel,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeChannel(channel);
        if (normalized is null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["channel"] = ["Choose one_time or subscription."],
            });
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var loaded = await LoadAsync(connection, tenant.FarmId.Value, normalized, cancellationToken).ConfigureAwait(false);
        if (loaded.Profile is null)
        {
            return Results.Ok(new HouseholdDeliveryResponse(normalized, loaded.ApplyToBoth, null, null, []));
        }

        return Results.Ok(new HouseholdDeliveryResponse(
            normalized,
            loaded.ApplyToBoth,
            loaded.Profile.FreeDeliveryLimit,
            loaded.Profile.MinimumOrderAmount,
            loaded.Profile.Rates));
    }

    private static async Task<IResult> PutAsync(
        [FromQuery] string? channel,
        HouseholdDeliveryRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var errors = Validate(request, channel);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var normalized = NormalizeChannel(channel)!;
        var orgId = tenant.FarmId.Value;
        var channels = request.ApplyToBoth
            ? new[] { HouseholdDeliveryPricing.ChannelOneTime, HouseholdDeliveryPricing.ChannelSubscription }
            : new[] { normalized };

        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using (var settings = EndpointHelpers.Sql(connection, transaction, """
                insert into public.household_delivery_settings (organization_id, apply_to_both)
                values (@org_id, @apply_to_both)
                on conflict (organization_id) do update set
                    apply_to_both = excluded.apply_to_both,
                    updated_at = now()
                """))
            {
                settings.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("apply_to_both", NpgsqlDbType.Boolean, request.ApplyToBoth);
                await settings.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var ch in channels)
            {
                await UpsertProfileAsync(connection, transaction, orgId, ch, request, cancellationToken)
                    .ConfigureAwait(false);
            }

            var loaded = await LoadAsync(connection, orgId, normalized, cancellationToken).ConfigureAwait(false);
            return Results.Ok(new HouseholdDeliveryResponse(
                normalized,
                request.ApplyToBoth,
                loaded.Profile!.FreeDeliveryLimit,
                loaded.Profile.MinimumOrderAmount,
                loaded.Profile.Rates));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertProfileAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        string channel,
        HouseholdDeliveryRequest request,
        CancellationToken cancellationToken)
    {
        Guid profileId;
        await using (var upsert = EndpointHelpers.Sql(connection, transaction, """
            insert into public.household_delivery_profiles (
                organization_id, channel, free_delivery_limit, minimum_order_amount)
            values (@org_id, @channel, @free_over, @minimum)
            on conflict (organization_id, channel) do update set
                free_delivery_limit = excluded.free_delivery_limit,
                minimum_order_amount = excluded.minimum_order_amount,
                updated_at = now()
            returning id
            """))
        {
            upsert.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("channel", NpgsqlDbType.Text, channel)
                .AddTyped("free_over", NpgsqlDbType.Numeric, request.FreeDeliveryLimit)
                .AddTyped("minimum", NpgsqlDbType.Numeric, request.MinimumOrderAmount);
            profileId = (Guid)(await upsert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        await using (var clearBands = EndpointHelpers.Sql(connection, transaction, """
            delete from public.household_delivery_distance_bands
            where rate_id in (
                select id from public.household_delivery_rates where profile_id = @profile_id)
            """))
        {
            clearBands.Parameters.AddTyped("profile_id", NpgsqlDbType.Uuid, profileId);
            await clearBands.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var clearRates = EndpointHelpers.Sql(connection, transaction, """
            delete from public.household_delivery_rates where profile_id = @profile_id
            """))
        {
            clearRates.Parameters.AddTyped("profile_id", NpgsqlDbType.Uuid, profileId);
            await clearRates.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var rates = request.Rates ?? [];
        for (var i = 0; i < rates.Count; i++)
        {
            var rate = rates[i];
            var mode = rate.PricingMode.Trim().ToLowerInvariant();
            Guid rateId;
            await using (var insertRate = EndpointHelpers.Sql(connection, transaction, """
                insert into public.household_delivery_rates (
                    profile_id, name, sort_order, active, pricing_mode, flat_fee)
                values (
                    @profile_id, @name, @sort_order, @active, @pricing_mode, @flat_fee)
                returning id
                """))
            {
                insertRate.Parameters
                    .AddTyped("profile_id", NpgsqlDbType.Uuid, profileId)
                    .AddTyped("name", NpgsqlDbType.Text, rate.Name.Trim())
                    .AddTyped("sort_order", NpgsqlDbType.Integer, rate.SortOrder)
                    .AddTyped("active", NpgsqlDbType.Boolean, rate.Active)
                    .AddTyped("pricing_mode", NpgsqlDbType.Text, mode)
                    .AddTyped("flat_fee", NpgsqlDbType.Numeric, mode == "flat" ? rate.FlatFee : null);
                rateId = (Guid)(await insertRate.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            }

            if (mode != "distance_bands")
            {
                continue;
            }

            foreach (var band in rate.Bands ?? [])
            {
                await using var insertBand = EndpointHelpers.Sql(connection, transaction, """
                    insert into public.household_delivery_distance_bands (
                        rate_id, from_km, to_km, fee)
                    values (@rate_id, @from_km, @to_km, @fee)
                    """);
                insertBand.Parameters
                    .AddTyped("rate_id", NpgsqlDbType.Uuid, rateId)
                    .AddTyped("from_km", NpgsqlDbType.Numeric, band.FromKm)
                    .AddTyped("to_km", NpgsqlDbType.Numeric, band.ToKm)
                    .AddTyped("fee", NpgsqlDbType.Numeric, band.Fee);
                await insertBand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (channel == HouseholdDeliveryPricing.ChannelOneTime)
        {
            var pricing = new HouseholdDeliveryPricing.Profile(
                request.FreeDeliveryLimit,
                request.MinimumOrderAmount,
                rates.Where(r => r.Active).Select(r => new HouseholdDeliveryPricing.Rate(
                    r.Name.Trim(),
                    r.PricingMode.Trim().ToLowerInvariant(),
                    r.FlatFee,
                    (r.Bands ?? []).Select(b => new HouseholdDeliveryPricing.Band(b.FromKm, b.ToKm, b.Fee)).ToList()
                )).ToList());
            var display = HouseholdDeliveryPricing.DisplayCharge(pricing);

            await using var legacy = EndpointHelpers.Sql(connection, transaction, """
                insert into public.branded_app_settings (
                    organization_id, delivery_charge, free_delivery_limit, minimum_order_amount)
                values (
                    @org_id, @delivery_charge, @free_over, @minimum)
                on conflict (organization_id) do update set
                    delivery_charge = excluded.delivery_charge,
                    free_delivery_limit = excluded.free_delivery_limit,
                    minimum_order_amount = excluded.minimum_order_amount,
                    updated_at = now()
                """);
            legacy.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("delivery_charge", NpgsqlDbType.Numeric, display)
                .AddTyped("free_over", NpgsqlDbType.Numeric, request.FreeDeliveryLimit)
                .AddTyped("minimum", NpgsqlDbType.Numeric, request.MinimumOrderAmount);
            await legacy.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<(bool ApplyToBoth, StoredProfile? Profile)> LoadAsync(
        NpgsqlConnection connection,
        Guid organizationId,
        string channel,
        CancellationToken cancellationToken)
    {
        var applyToBoth = true;
        await using (var settings = new NpgsqlCommand("""
            select apply_to_both
            from public.household_delivery_settings
            where organization_id = @org_id
            """, connection))
        {
            settings.Parameters.Add(new NpgsqlParameter("org_id", NpgsqlDbType.Uuid) { Value = organizationId });
            var value = await settings.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (value is bool flag)
            {
                applyToBoth = flag;
            }
        }

        Guid? profileId = null;
        decimal? freeOver = null;
        decimal? minimum = null;
        await using (var profileCmd = new NpgsqlCommand("""
            select id, free_delivery_limit, minimum_order_amount
            from public.household_delivery_profiles
            where organization_id = @org_id and channel = @channel
            """, connection))
        {
            profileCmd.Parameters.Add(new NpgsqlParameter("org_id", NpgsqlDbType.Uuid) { Value = organizationId });
            profileCmd.Parameters.Add(new NpgsqlParameter("channel", NpgsqlDbType.Text) { Value = channel });
            await using var reader = await profileCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (applyToBoth, null);
            }

            profileId = reader.GetGuid(0);
            freeOver = reader.IsDBNull(1) ? null : reader.GetDecimal(1);
            minimum = reader.IsDBNull(2) ? null : reader.GetDecimal(2);
        }

        var rates = new List<RateDto>();
        await using (var rateCmd = new NpgsqlCommand("""
            select id, name, pricing_mode, flat_fee, active, sort_order
            from public.household_delivery_rates
            where profile_id = @profile_id
            order by sort_order, created_at
            """, connection))
        {
            rateCmd.Parameters.Add(new NpgsqlParameter("profile_id", NpgsqlDbType.Uuid) { Value = profileId!.Value });
            await using var reader = await rateCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rates.Add(new RateDto(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetDecimal(3),
                    reader.GetBoolean(4),
                    reader.GetInt32(5),
                    []));
            }
        }

        if (rates.Count == 0)
        {
            return (applyToBoth, new StoredProfile(freeOver, minimum, rates));
        }

        var bandsByRate = new Dictionary<Guid, List<BandDto>>();
        await using (var bandCmd = new NpgsqlCommand("""
            select rate_id, from_km, to_km, fee
            from public.household_delivery_distance_bands
            where rate_id = any(@ids)
            order by from_km
            """, connection))
        {
            bandCmd.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
            {
                Value = rates.Where(r => r.Id.HasValue).Select(r => r.Id!.Value).ToArray(),
            });
            await using var reader = await bandCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var rateId = reader.GetGuid(0);
                if (!bandsByRate.TryGetValue(rateId, out var list))
                {
                    list = [];
                    bandsByRate[rateId] = list;
                }

                list.Add(new BandDto(
                    reader.GetDecimal(1),
                    reader.IsDBNull(2) ? null : reader.GetDecimal(2),
                    reader.GetDecimal(3)));
            }
        }

        var withBands = rates
            .Select(r => r with
            {
                Bands = r.Id is { } id && bandsByRate.TryGetValue(id, out var bands) ? bands : [],
            })
            .ToList();

        return (applyToBoth, new StoredProfile(freeOver, minimum, withBands));
    }

    private static void ValidateBands(Dictionary<string, string[]> errors, string prefix, List<BandDto> bands)
    {
        var ordered = bands
            .Select((b, i) => (Band: b, Index: i))
            .OrderBy(x => x.Band.FromKm)
            .ThenBy(x => x.Index)
            .ToList();

        for (var i = 0; i < ordered.Count; i++)
        {
            var (band, index) = ordered[i];
            var key = $"{prefix}.bands[{index}]";
            if (band.FromKm < 0 || decimal.Round(band.FromKm, 3) != band.FromKm)
            {
                errors[$"{key}.fromKm"] = ["Enter from km of zero or more, with at most three decimal places."];
            }

            if (band.ToKm is { } to)
            {
                if (to <= band.FromKm || decimal.Round(to, 3) != to)
                {
                    errors[$"{key}.toKm"] = ["Enter a to km greater than from km, with at most three decimal places."];
                }
            }

            Money(errors, $"{key}.fee", band.Fee,
                "Enter a band fee of zero or more, with at most two decimal places.");

            if (i == 0)
            {
                continue;
            }

            var prev = ordered[i - 1].Band;
            if (prev.ToKm is null)
            {
                errors[$"{prefix}.bands"] = ["Only the last distance band can be open-ended."];
                break;
            }

            if (band.FromKm != prev.ToKm)
            {
                errors[$"{key}.fromKm"] = ["Distance bands must be contiguous (each from km equals the previous to km)."];
                break;
            }
        }

        if (ordered.Count(x => x.Band.ToKm is null) > 1)
        {
            errors[$"{prefix}.bands"] = ["Only one open-ended distance band is allowed."];
        }
    }

    private static string? NormalizeChannel(string? channel) => channel?.Trim().ToLowerInvariant() switch
    {
        "one_time" or "onetime" => HouseholdDeliveryPricing.ChannelOneTime,
        "subscription" or "subscriptions" => HouseholdDeliveryPricing.ChannelSubscription,
        _ => null,
    };

    private static void Money(Dictionary<string, string[]> errors, string field, decimal? value, string message)
    {
        if (value is null)
        {
            return;
        }

        if (value < 0 || value >= 10_000_000_000m || decimal.Round(value.Value, 2) != value)
        {
            errors[field] = [message];
        }
    }

    private sealed record StoredProfile(
        decimal? FreeDeliveryLimit,
        decimal? MinimumOrderAmount,
        IReadOnlyList<RateDto> Rates);
}
