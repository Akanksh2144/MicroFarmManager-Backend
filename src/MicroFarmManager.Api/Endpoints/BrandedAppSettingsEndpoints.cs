using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The delivery amounts, referral rewards, and support details a farm
/// fills in for its branded app. Blank fields are stored as null.
/// </summary>
public static partial class BrandedAppSettingsEndpoints
{
    public sealed record BrandedAppSettingsRequest(
        decimal? DeliveryCharge,
        decimal? FreeDeliveryLimit,
        decimal? MinimumOrderAmount,
        string? ReferrerRewardKind,
        decimal? ReferrerRewardValue,
        string? RefereeRewardKind,
        decimal? RefereeRewardValue,
        string? SupportPhone,
        string? SupportEmail,
        string? SupportWhatsapp,
        string? SupportHours,
        bool? OnlinePaymentsEnabled,
        bool? CodEnabled);

    public sealed record BrandedAppSettingsResponse(
        decimal? DeliveryCharge,
        decimal? FreeDeliveryLimit,
        decimal? MinimumOrderAmount,
        string ReferrerRewardKind,
        decimal? ReferrerRewardValue,
        string RefereeRewardKind,
        decimal? RefereeRewardValue,
        string? SupportPhone,
        string? SupportEmail,
        string? SupportWhatsapp,
        string? SupportHours,
        bool OnlinePaymentsEnabled,
        bool CodEnabled);

    public static IEndpointRouteBuilder MapBrandedAppSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/storefront/branded-app").RequireAuthorization().RequireActiveMember();
        group.MapGet("/", GetAsync).WithName("GetBrandedAppSettings").RequirePermission("crops:view", "crops:manage");
        group.MapPut("/", PutAsync).WithName("PutBrandedAppSettings").RequirePermission("crops:manage");
        return app;
    }

    public static Dictionary<string, string[]> Validate(BrandedAppSettingsRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        Money(errors, "deliveryCharge", request.DeliveryCharge, "Enter a delivery charge of zero or more, with at most two decimal places.");
        Money(errors, "freeDeliveryLimit", request.FreeDeliveryLimit, "Enter a free delivery limit of zero or more, with at most two decimal places.");
        Money(errors, "minimumOrderAmount", request.MinimumOrderAmount, "Enter a minimum order of zero or more, with at most two decimal places.");
        Reward(errors, "referrerRewardKind", "referrerRewardValue", request.ReferrerRewardKind, request.ReferrerRewardValue, "the customer who shares");
        Reward(errors, "refereeRewardKind", "refereeRewardValue", request.RefereeRewardKind, request.RefereeRewardValue, "the new customer");
        Phone(errors, "supportPhone", request.SupportPhone);
        Email(errors, request.SupportEmail);
        Phone(errors, "supportWhatsapp", request.SupportWhatsapp);
        var hours = EndpointHelpers.TrimOrNull(request.SupportHours);
        if (hours is not null && hours.Length > 80)
        {
            errors["supportHours"] = ["Keep hours to 80 characters."];
        }

        return errors;
    }

    private static async Task<IResult> GetAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(SelectSql + " where organization_id = @org_id", connection);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return Results.Ok(Empty());
        }

        return Results.Ok(Read(reader));
    }

    private static async Task<IResult> PutAsync(
        BrandedAppSettingsRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var errors = Validate(request);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using (var status = EndpointHelpers.Sql(connection, transaction,
                "select branded_app_status from public.organizations where id = @org_id"))
            {
                status.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                if (await status.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not "active")
                {
                    return EndpointHelpers.Invalid("brandedAppStatus", "The branded app add-on is not active.");
                }
            }

            // Delivery rate / free-over / minimum are owned by household-delivery.
            // This PUT only writes payments, referrals and support.
            await using var command = EndpointHelpers.Sql(connection, transaction, """
                insert into public.branded_app_settings (
                    organization_id,
                    referrer_reward_kind, referrer_reward_value, referee_reward_kind, referee_reward_value,
                    support_phone, support_email, support_whatsapp, support_hours,
                    online_payments_enabled, cod_enabled)
                values (
                    @org_id,
                    @referrer_reward_kind, @referrer_reward_value, @referee_reward_kind, @referee_reward_value,
                    @support_phone, @support_email, @support_whatsapp, @support_hours,
                    @online_payments_enabled, @cod_enabled)
                on conflict (organization_id) do update set
                    referrer_reward_kind = excluded.referrer_reward_kind,
                    referrer_reward_value = excluded.referrer_reward_value,
                    referee_reward_kind = excluded.referee_reward_kind,
                    referee_reward_value = excluded.referee_reward_value,
                    support_phone = excluded.support_phone,
                    support_email = excluded.support_email,
                    support_whatsapp = excluded.support_whatsapp,
                    support_hours = excluded.support_hours,
                    online_payments_enabled = excluded.online_payments_enabled,
                    cod_enabled = excluded.cod_enabled,
                    updated_at = now()
                returning
                    delivery_charge, free_delivery_limit, minimum_order_amount,
                    referrer_reward_kind, referrer_reward_value, referee_reward_kind, referee_reward_value,
                    support_phone, support_email, support_whatsapp, support_hours,
                    online_payments_enabled, cod_enabled
                """);
            Bind(command.Parameters, orgId, Normalize(request));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(Read(reader));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static BrandedAppSettingsResponse Empty() => new(
        null, null, null,
        "fixed", null,
        "fixed", null,
        null, null, null, null,
        true,
        true);

    private const string SelectSql = """
        select delivery_charge, free_delivery_limit, minimum_order_amount,
               referrer_reward_kind, referrer_reward_value, referee_reward_kind, referee_reward_value,
               support_phone, support_email, support_whatsapp, support_hours,
               online_payments_enabled, cod_enabled
        from public.branded_app_settings
        """;

    private static BrandedAppSettingsResponse Read(NpgsqlDataReader reader) => new(
        Money(reader, 0),
        Money(reader, 1),
        Money(reader, 2),
        reader.GetString(3),
        Money(reader, 4),
        reader.GetString(5),
        Money(reader, 6),
        Text(reader, 7),
        Text(reader, 8),
        Text(reader, 9),
        Text(reader, 10),
        reader.GetBoolean(11),
        reader.GetBoolean(12));

    private static string? Text(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static decimal? Money(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetDecimal(ordinal);

    private static BrandedAppSettingsRequest Normalize(BrandedAppSettingsRequest request) => request with
    {
        ReferrerRewardKind = Kind(request.ReferrerRewardKind),
        RefereeRewardKind = Kind(request.RefereeRewardKind),
        SupportPhone = EndpointHelpers.TrimOrNull(request.SupportPhone),
        SupportEmail = EndpointHelpers.TrimOrNull(request.SupportEmail)?.ToLowerInvariant(),
        SupportWhatsapp = EndpointHelpers.TrimOrNull(request.SupportWhatsapp),
        SupportHours = EndpointHelpers.TrimOrNull(request.SupportHours),
        OnlinePaymentsEnabled = request.OnlinePaymentsEnabled ?? true,
        CodEnabled = request.CodEnabled ?? true,
    };

    private static void Bind(NpgsqlParameterCollection parameters, Guid orgId, BrandedAppSettingsRequest request)
    {
        parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("referrer_reward_kind", NpgsqlDbType.Text, Kind(request.ReferrerRewardKind))
            .AddTyped("referrer_reward_value", NpgsqlDbType.Numeric, request.ReferrerRewardValue)
            .AddTyped("referee_reward_kind", NpgsqlDbType.Text, Kind(request.RefereeRewardKind))
            .AddTyped("referee_reward_value", NpgsqlDbType.Numeric, request.RefereeRewardValue)
            .AddTyped("support_phone", NpgsqlDbType.Text, request.SupportPhone)
            .AddTyped("support_email", NpgsqlDbType.Text, request.SupportEmail)
            .AddTyped("support_whatsapp", NpgsqlDbType.Text, request.SupportWhatsapp)
            .AddTyped("support_hours", NpgsqlDbType.Text, request.SupportHours)
            .AddTyped("online_payments_enabled", NpgsqlDbType.Boolean, request.OnlinePaymentsEnabled ?? true)
            .AddTyped("cod_enabled", NpgsqlDbType.Boolean, request.CodEnabled ?? true);
    }

    private static string Kind(string? kind) =>
        string.Equals(kind, "percent", StringComparison.OrdinalIgnoreCase) ? "percent" : "fixed";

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

    private static void Reward(
        Dictionary<string, string[]> errors,
        string kindField,
        string valueField,
        string? kind,
        decimal? value,
        string who)
    {
        var normalized = EndpointHelpers.TrimOrNull(kind);
        if (normalized is not null
            && !normalized.Equals("fixed", StringComparison.OrdinalIgnoreCase)
            && !normalized.Equals("percent", StringComparison.OrdinalIgnoreCase))
        {
            errors[kindField] = ["Choose a fixed amount or a percent."];
            return;
        }

        if (value is null)
        {
            return;
        }

        var percent = string.Equals(normalized, "percent", StringComparison.OrdinalIgnoreCase);
        if (percent)
        {
            if (value < 0 || value > 100 || decimal.Round(value.Value, 2) != value)
            {
                errors[valueField] = [$"Enter a percent from 0 to 100 for {who}."];
            }

            return;
        }

        if (value < 0 || value >= 10_000_000_000m || decimal.Round(value.Value, 2) != value)
        {
            errors[valueField] = [$"Enter an amount of zero or more for {who}, with at most two decimal places."];
        }
    }

    private static void Phone(Dictionary<string, string[]> errors, string field, string? value)
    {
        var trimmed = EndpointHelpers.TrimOrNull(value);
        if (trimmed is not null && !PhonePattern().IsMatch(trimmed))
        {
            errors[field] = ["Enter a phone number like +91 98765 43210."];
        }
    }

    private static void Email(Dictionary<string, string[]> errors, string? value)
    {
        var trimmed = EndpointHelpers.TrimOrNull(value);
        if (trimmed is not null && (trimmed.Length > 254 || !EmailPattern().IsMatch(trimmed)))
        {
            errors["supportEmail"] = ["Enter an email like hello@yourfarm.in."];
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^\+?[0-9][0-9 ()-]{5,22}[0-9]$")]
    private static partial System.Text.RegularExpressions.Regex PhonePattern();

    [System.Text.RegularExpressions.GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial System.Text.RegularExpressions.Regex EmailPattern();
}
