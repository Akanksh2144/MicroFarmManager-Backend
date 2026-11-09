using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The links, delivery amounts, referral rewards, and support details a farm
/// fills in for its branded app. Blank fields are stored as null.
/// </summary>
public static partial class BrandedAppSettingsEndpoints
{
    public sealed record BrandedAppSettingsRequest(
        string? FaqUrl,
        string? PrivacyPolicyUrl,
        string? TermsOfUseUrl,
        string? ShippingReturnsUrl,
        string? CancellationPolicyUrl,
        decimal? DeliveryCharge,
        decimal? FreeDeliveryLimit,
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
        string? FaqUrl,
        string? PrivacyPolicyUrl,
        string? TermsOfUseUrl,
        string? ShippingReturnsUrl,
        string? CancellationPolicyUrl,
        decimal? DeliveryCharge,
        decimal? FreeDeliveryLimit,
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
        Url(errors, "faqUrl", request.FaqUrl);
        Url(errors, "privacyPolicyUrl", request.PrivacyPolicyUrl);
        Url(errors, "termsOfUseUrl", request.TermsOfUseUrl);
        Url(errors, "shippingReturnsUrl", request.ShippingReturnsUrl);
        Url(errors, "cancellationPolicyUrl", request.CancellationPolicyUrl);
        Money(errors, "deliveryCharge", request.DeliveryCharge, "Enter a delivery charge of zero or more, with at most two decimal places.");
        Money(errors, "freeDeliveryLimit", request.FreeDeliveryLimit, "Enter a free delivery limit of zero or more, with at most two decimal places.");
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

            await using var command = EndpointHelpers.Sql(connection, transaction, """
                insert into public.branded_app_settings (
                    organization_id, faq_url, privacy_policy_url, terms_of_use_url, shipping_returns_url,
                    cancellation_policy_url, delivery_charge, free_delivery_limit,
                    referrer_reward_kind, referrer_reward_value, referee_reward_kind, referee_reward_value,
                    support_phone, support_email, support_whatsapp, support_hours,
                    online_payments_enabled, cod_enabled)
                values (
                    @org_id, @faq_url, @privacy_policy_url, @terms_of_use_url, @shipping_returns_url,
                    @cancellation_policy_url, @delivery_charge, @free_delivery_limit,
                    @referrer_reward_kind, @referrer_reward_value, @referee_reward_kind, @referee_reward_value,
                    @support_phone, @support_email, @support_whatsapp, @support_hours,
                    @online_payments_enabled, @cod_enabled)
                on conflict (organization_id) do update set
                    faq_url = excluded.faq_url,
                    privacy_policy_url = excluded.privacy_policy_url,
                    terms_of_use_url = excluded.terms_of_use_url,
                    shipping_returns_url = excluded.shipping_returns_url,
                    cancellation_policy_url = excluded.cancellation_policy_url,
                    delivery_charge = excluded.delivery_charge,
                    free_delivery_limit = excluded.free_delivery_limit,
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
                    faq_url, privacy_policy_url, terms_of_use_url, shipping_returns_url, cancellation_policy_url,
                    delivery_charge, free_delivery_limit,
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
        null, null, null, null, null,
        null, null,
        "fixed", null,
        "fixed", null,
        null, null, null, null,
        true,
        true);

    private const string SelectSql = """
        select faq_url, privacy_policy_url, terms_of_use_url, shipping_returns_url, cancellation_policy_url,
               delivery_charge, free_delivery_limit,
               referrer_reward_kind, referrer_reward_value, referee_reward_kind, referee_reward_value,
               support_phone, support_email, support_whatsapp, support_hours,
               online_payments_enabled, cod_enabled
        from public.branded_app_settings
        """;

    private static BrandedAppSettingsResponse Read(NpgsqlDataReader reader) => new(
        Text(reader, 0),
        Text(reader, 1),
        Text(reader, 2),
        Text(reader, 3),
        Text(reader, 4),
        Money(reader, 5),
        Money(reader, 6),
        reader.GetString(7),
        Money(reader, 8),
        reader.GetString(9),
        Money(reader, 10),
        Text(reader, 11),
        Text(reader, 12),
        Text(reader, 13),
        Text(reader, 14),
        reader.GetBoolean(15),
        reader.GetBoolean(16));

    private static string? Text(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static decimal? Money(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetDecimal(ordinal);

    private static BrandedAppSettingsRequest Normalize(BrandedAppSettingsRequest request) => request with
    {
        FaqUrl = EndpointHelpers.TrimOrNull(request.FaqUrl),
        PrivacyPolicyUrl = EndpointHelpers.TrimOrNull(request.PrivacyPolicyUrl),
        TermsOfUseUrl = EndpointHelpers.TrimOrNull(request.TermsOfUseUrl),
        ShippingReturnsUrl = EndpointHelpers.TrimOrNull(request.ShippingReturnsUrl),
        CancellationPolicyUrl = EndpointHelpers.TrimOrNull(request.CancellationPolicyUrl),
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
            .AddTyped("faq_url", NpgsqlDbType.Text, request.FaqUrl)
            .AddTyped("privacy_policy_url", NpgsqlDbType.Text, request.PrivacyPolicyUrl)
            .AddTyped("terms_of_use_url", NpgsqlDbType.Text, request.TermsOfUseUrl)
            .AddTyped("shipping_returns_url", NpgsqlDbType.Text, request.ShippingReturnsUrl)
            .AddTyped("cancellation_policy_url", NpgsqlDbType.Text, request.CancellationPolicyUrl)
            .AddTyped("delivery_charge", NpgsqlDbType.Numeric, request.DeliveryCharge)
            .AddTyped("free_delivery_limit", NpgsqlDbType.Numeric, request.FreeDeliveryLimit)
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

    private static void Url(Dictionary<string, string[]> errors, string field, string? value)
    {
        var trimmed = EndpointHelpers.TrimOrNull(value);
        if (trimmed is null)
        {
            return;
        }

        if (trimmed.Length > 2048
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            errors[field] = ["Enter a link starting with http:// or https://."];
        }
    }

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
