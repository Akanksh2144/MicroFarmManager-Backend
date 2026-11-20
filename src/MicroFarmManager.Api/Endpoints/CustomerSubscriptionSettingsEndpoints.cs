using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Farm defaults for prepaid household subscriptions. One row per organization.
/// </summary>
public static partial class CustomerSubscriptionSettingsEndpoints
{
    public sealed record SettingsRequest(
        bool? ApprovalRequired,
        string? DeliveryDaysMode,
        int[]? DeliveryWeekdays,
        int? ChangeCutoffValue,
        string? ChangeCutoffUnit,
        string? LeadTimeMode,
        int? LeadTimeBufferPercent,
        int? LeadTimeFixedDays,
        string? FailedDeliveryMode,
        string? DeliveryFeeMode,
        decimal? DeliveryFeeCustomAmount,
        string? BlackoutMode,
        int? CapacityMaxPerDay,
        string? CapacityScope,
        string? CancelRefundMode,
        string? PolicyText,
        string? WhatsappNumber);

    public sealed record SettingsResponse(
        bool ApprovalRequired,
        string DeliveryDaysMode,
        int[] DeliveryWeekdays,
        int ChangeCutoffValue,
        string ChangeCutoffUnit,
        string LeadTimeMode,
        int LeadTimeBufferPercent,
        int? LeadTimeFixedDays,
        string FailedDeliveryMode,
        string DeliveryFeeMode,
        decimal? DeliveryFeeCustomAmount,
        string BlackoutMode,
        int? CapacityMaxPerDay,
        string CapacityScope,
        string CancelRefundMode,
        string? PolicyText,
        string? WhatsappNumber);

    public static IEndpointRouteBuilder MapCustomerSubscriptionSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/customer-subscriptions/settings")
            .RequireAuthorization()
            .RequireActiveMember();
        group.MapGet("/", GetAsync)
            .WithName("GetCustomerSubscriptionSettings")
            .RequirePermission("customers:view", "customers:manage", "orders:view", "orders:manage");
        group.MapPut("/", PutAsync)
            .WithName("PutCustomerSubscriptionSettings")
            .RequirePermission("customers:manage", "orders:manage");
        return app;
    }

    public static Dictionary<string, string[]> Validate(SettingsRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        OneOf(errors, "deliveryDaysMode", request.DeliveryDaysMode,
            ["farm_assigns", "customer_picks", "customer_can_change"],
            "Choose how delivery days are set.");
        OneOf(errors, "changeCutoffUnit", request.ChangeCutoffUnit, ["hours", "days"],
            "Choose hours or days for the cutoff.");
        OneOf(errors, "leadTimeMode", request.LeadTimeMode, ["grow_plus_buffer", "fixed_days"],
            "Choose grow days plus buffer, or a fixed number of days.");
        OneOf(errors, "failedDeliveryMode", request.FailedDeliveryMode,
            ["counts", "move_to_end", "staff_decide"],
            "Choose what happens when a delivery fails.");
        OneOf(errors, "deliveryFeeMode", NormalizeFeeMode(request.DeliveryFeeMode),
            ["included", "per_delivery", "custom"],
            "Choose how the delivery fee is charged.");
        OneOf(errors, "blackoutMode", request.BlackoutMode, ["move_to_end", "next_open_day"],
            "Choose how blackout dates move a delivery.");
        OneOf(errors, "capacityScope", request.CapacityScope, ["farm", "zone", "pickup_point"],
            "Choose where the daily capacity applies.");
        OneOf(errors, "cancelRefundMode", request.CancelRefundMode,
            ["none", "unused_deliveries", "decide_each_time"],
            "Choose the default refund suggestion.");

        if (request.DeliveryWeekdays is { } days)
        {
            if (days.Length > 7 || days.Distinct().Count() != days.Length || days.Any(d => d is < 0 or > 6))
            {
                errors["deliveryWeekdays"] = ["Pick each weekday at most once."];
            }
        }

        if (request.ChangeCutoffValue is { } cutoff && cutoff is < 0 or > 90)
        {
            errors["changeCutoffValue"] = ["Enter a cutoff from 0 to 90."];
        }

        if (request.LeadTimeBufferPercent is { } buffer && buffer is < 0 or > 200)
        {
            errors["leadTimeBufferPercent"] = ["Enter a buffer from 0 to 200 percent."];
        }

        var leadMode = Norm(request.LeadTimeMode) ?? "grow_plus_buffer";
        if (leadMode == "fixed_days")
        {
            if (request.LeadTimeFixedDays is null or < 0 or > 90)
            {
                errors["leadTimeFixedDays"] = ["Enter fixed lead time from 0 to 90 days."];
            }
        }

        var feeMode = NormalizeFeeMode(request.DeliveryFeeMode) ?? "included";
        if (feeMode == "custom")
        {
            if (request.DeliveryFeeCustomAmount is null
                || request.DeliveryFeeCustomAmount < 0
                || request.DeliveryFeeCustomAmount >= 10_000_000_000m
                || decimal.Round(request.DeliveryFeeCustomAmount.Value, 2) != request.DeliveryFeeCustomAmount)
            {
                errors["deliveryFeeCustomAmount"] = ["Enter a custom delivery fee of zero or more."];
            }
        }

        if (request.CapacityMaxPerDay is { } cap && cap is < 1 or > 10_000)
        {
            errors["capacityMaxPerDay"] = ["Enter a daily capacity from 1 to 10,000, or leave it blank."];
        }

        var policy = EndpointHelpers.TrimOrNull(request.PolicyText);
        if (policy is not null && policy.Length > 8000)
        {
            errors["policyText"] = ["Keep the policy to 8,000 characters."];
        }

        var whatsapp = EndpointHelpers.TrimOrNull(request.WhatsappNumber);
        if (whatsapp is not null && !PhonePattern().IsMatch(whatsapp))
        {
            errors["whatsappNumber"] = ["Enter a WhatsApp number like +91 98765 43210."];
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
        SettingsRequest request,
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
        var normalized = Normalize(request);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using var command = EndpointHelpers.Sql(connection, transaction, """
                insert into public.customer_subscription_settings (
                    organization_id, approval_required, delivery_days_mode, delivery_weekdays,
                    change_cutoff_value, change_cutoff_unit, lead_time_mode, lead_time_buffer_percent,
                    lead_time_fixed_days, failed_delivery_mode, delivery_fee_mode, delivery_fee_custom_amount,
                    blackout_mode, capacity_max_per_day, capacity_scope, cancel_refund_mode,
                    policy_text, whatsapp_number)
                values (
                    @org_id, @approval_required, @delivery_days_mode, @delivery_weekdays,
                    @change_cutoff_value, @change_cutoff_unit, @lead_time_mode, @lead_time_buffer_percent,
                    @lead_time_fixed_days, @failed_delivery_mode, @delivery_fee_mode, @delivery_fee_custom_amount,
                    @blackout_mode, @capacity_max_per_day, @capacity_scope, @cancel_refund_mode,
                    @policy_text, @whatsapp_number)
                on conflict (organization_id) do update set
                    approval_required = excluded.approval_required,
                    delivery_days_mode = excluded.delivery_days_mode,
                    delivery_weekdays = excluded.delivery_weekdays,
                    change_cutoff_value = excluded.change_cutoff_value,
                    change_cutoff_unit = excluded.change_cutoff_unit,
                    lead_time_mode = excluded.lead_time_mode,
                    lead_time_buffer_percent = excluded.lead_time_buffer_percent,
                    lead_time_fixed_days = excluded.lead_time_fixed_days,
                    failed_delivery_mode = excluded.failed_delivery_mode,
                    delivery_fee_mode = excluded.delivery_fee_mode,
                    delivery_fee_custom_amount = excluded.delivery_fee_custom_amount,
                    blackout_mode = excluded.blackout_mode,
                    capacity_max_per_day = excluded.capacity_max_per_day,
                    capacity_scope = excluded.capacity_scope,
                    cancel_refund_mode = excluded.cancel_refund_mode,
                    policy_text = excluded.policy_text,
                    whatsapp_number = excluded.whatsapp_number,
                    updated_at = now()
                returning
                    approval_required, delivery_days_mode, delivery_weekdays,
                    change_cutoff_value, change_cutoff_unit, lead_time_mode, lead_time_buffer_percent,
                    lead_time_fixed_days, failed_delivery_mode, delivery_fee_mode, delivery_fee_custom_amount,
                    blackout_mode, capacity_max_per_day, capacity_scope, cancel_refund_mode,
                    policy_text, whatsapp_number
                """);
            Bind(command.Parameters, orgId, normalized);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(Read(reader));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static SettingsResponse Empty() => new(
        true,
        "farm_assigns",
        [1, 2, 3, 4, 5],
        1,
        "days",
        "grow_plus_buffer",
        20,
        null,
        "staff_decide",
        "included",
        null,
        "move_to_end",
        null,
        "farm",
        "decide_each_time",
        null,
        null);

    private const string SelectSql = """
        select approval_required, delivery_days_mode, delivery_weekdays,
               change_cutoff_value, change_cutoff_unit, lead_time_mode, lead_time_buffer_percent,
               lead_time_fixed_days, failed_delivery_mode, delivery_fee_mode, delivery_fee_custom_amount,
               blackout_mode, capacity_max_per_day, capacity_scope, cancel_refund_mode,
               policy_text, whatsapp_number
        from public.customer_subscription_settings
        """;

    private static SettingsResponse Read(NpgsqlDataReader reader) => new(
        reader.GetBoolean(0),
        reader.GetString(1),
        reader.GetFieldValue<short[]>(2).Select(d => (int)d).ToArray(),
        reader.GetInt32(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetInt32(7),
        reader.GetString(8),
        NormalizeFeeMode(reader.GetString(9)) ?? "included",
        reader.IsDBNull(10) ? null : reader.GetDecimal(10),
        reader.GetString(11),
        reader.IsDBNull(12) ? null : reader.GetInt32(12),
        reader.GetString(13),
        reader.GetString(14),
        reader.IsDBNull(15) ? null : reader.GetString(15),
        reader.IsDBNull(16) ? null : reader.GetString(16));

    private static SettingsRequest Normalize(SettingsRequest request)
    {
        var leadMode = Norm(request.LeadTimeMode) ?? "grow_plus_buffer";
        var feeMode = NormalizeFeeMode(request.DeliveryFeeMode) ?? "included";
        var weekdays = (request.DeliveryWeekdays ?? [1, 2, 3, 4, 5])
            .Distinct()
            .Where(d => d is >= 0 and <= 6)
            .OrderBy(d => d)
            .ToArray();
        return request with
        {
            ApprovalRequired = request.ApprovalRequired ?? true,
            DeliveryDaysMode = Norm(request.DeliveryDaysMode) ?? "farm_assigns",
            DeliveryWeekdays = weekdays,
            ChangeCutoffValue = request.ChangeCutoffValue ?? 1,
            ChangeCutoffUnit = Norm(request.ChangeCutoffUnit) ?? "days",
            LeadTimeMode = leadMode,
            LeadTimeBufferPercent = request.LeadTimeBufferPercent ?? 20,
            LeadTimeFixedDays = leadMode == "fixed_days" ? request.LeadTimeFixedDays : null,
            FailedDeliveryMode = Norm(request.FailedDeliveryMode) ?? "staff_decide",
            DeliveryFeeMode = feeMode,
            DeliveryFeeCustomAmount = feeMode == "custom" ? request.DeliveryFeeCustomAmount : null,
            BlackoutMode = Norm(request.BlackoutMode) ?? "move_to_end",
            CapacityMaxPerDay = request.CapacityMaxPerDay,
            CapacityScope = Norm(request.CapacityScope) ?? "farm",
            CancelRefundMode = Norm(request.CancelRefundMode) ?? "decide_each_time",
            PolicyText = EndpointHelpers.TrimOrNull(request.PolicyText),
            WhatsappNumber = EndpointHelpers.TrimOrNull(request.WhatsappNumber),
        };
    }

    /// <summary>
    /// Canonical value is <c>per_delivery</c>. Accept the old
    /// <c>zone_times_deliveries</c> key from clients that have not updated yet.
    /// </summary>
    private static string? NormalizeFeeMode(string? mode) => Norm(mode) switch
    {
        null => null,
        "zone_times_deliveries" => "per_delivery",
        var value => value,
    };

    private static void Bind(NpgsqlParameterCollection parameters, Guid orgId, SettingsRequest request)
    {
        var weekdays = (request.DeliveryWeekdays ?? []).Select(d => (short)d).ToArray();
        parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("approval_required", NpgsqlDbType.Boolean, request.ApprovalRequired ?? true)
            .AddTyped("delivery_days_mode", NpgsqlDbType.Text, request.DeliveryDaysMode)
            .AddTyped("delivery_weekdays", NpgsqlDbType.Array | NpgsqlDbType.Smallint, weekdays)
            .AddTyped("change_cutoff_value", NpgsqlDbType.Integer, request.ChangeCutoffValue ?? 1)
            .AddTyped("change_cutoff_unit", NpgsqlDbType.Text, request.ChangeCutoffUnit)
            .AddTyped("lead_time_mode", NpgsqlDbType.Text, request.LeadTimeMode)
            .AddTyped("lead_time_buffer_percent", NpgsqlDbType.Integer, request.LeadTimeBufferPercent ?? 20)
            .AddTyped("lead_time_fixed_days", NpgsqlDbType.Integer, request.LeadTimeFixedDays)
            .AddTyped("failed_delivery_mode", NpgsqlDbType.Text, request.FailedDeliveryMode)
            .AddTyped("delivery_fee_mode", NpgsqlDbType.Text, request.DeliveryFeeMode)
            .AddTyped("delivery_fee_custom_amount", NpgsqlDbType.Numeric, request.DeliveryFeeCustomAmount)
            .AddTyped("blackout_mode", NpgsqlDbType.Text, request.BlackoutMode)
            .AddTyped("capacity_max_per_day", NpgsqlDbType.Integer, request.CapacityMaxPerDay)
            .AddTyped("capacity_scope", NpgsqlDbType.Text, request.CapacityScope)
            .AddTyped("cancel_refund_mode", NpgsqlDbType.Text, request.CancelRefundMode)
            .AddTyped("policy_text", NpgsqlDbType.Text, request.PolicyText)
            .AddTyped("whatsapp_number", NpgsqlDbType.Text, request.WhatsappNumber);
    }

    private static void OneOf(
        Dictionary<string, string[]> errors,
        string field,
        string? value,
        string[] allowed,
        string message)
    {
        var normalized = Norm(value);
        if (normalized is null)
        {
            return;
        }

        if (!allowed.Contains(normalized, StringComparer.Ordinal))
        {
            errors[field] = [message];
        }
    }

    private static string? Norm(string? value) => EndpointHelpers.TrimOrNull(value)?.ToLowerInvariant();

    [GeneratedRegex(@"^\+?[0-9][0-9 ()-]{5,22}[0-9]$")]
    private static partial Regex PhonePattern();
}
