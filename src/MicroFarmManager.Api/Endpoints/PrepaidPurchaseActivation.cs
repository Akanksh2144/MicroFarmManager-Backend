using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// After prepaid payment, either leave the purchase awaiting farm Confirm
/// (<c>approval_required</c>) or activate with the earliest first delivery.
/// Matches Orders → Confirm earliest-date rules (fixed lead days, else 0).
/// </summary>
internal static class PrepaidPurchaseActivation
{
    internal sealed record Settings(
        bool ApprovalRequired,
        string DaysMode,
        short[] Weekdays,
        string LeadTimeMode,
        int? LeadTimeFixedDays);

    /// <summary>
    /// Defaults to approval required when the org has no settings row.
    /// </summary>
    internal static async Task<Settings> LoadAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            select approval_required, delivery_days_mode, delivery_weekdays,
                   lead_time_mode, lead_time_fixed_days
            from public.customer_subscription_settings
            where organization_id = @org_id
            """, conn, tx);
        command.Parameters.AddWithValue("org_id", organizationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new Settings(true, "farm_assigns", [], "grow_plus_buffer", null);
        }

        var approvalRequired = reader.IsDBNull(0) || reader.GetBoolean(0);
        var daysMode = reader.IsDBNull(1) ? "farm_assigns" : reader.GetString(1);
        var weekdays = reader.IsDBNull(2) ? Array.Empty<short>() : reader.GetFieldValue<short[]>(2);
        var leadMode = reader.IsDBNull(3) ? "grow_plus_buffer" : reader.GetString(3);
        int? fixedDays = reader.IsDBNull(4) ? null : reader.GetInt32(4);
        return new Settings(approvalRequired, daysMode, weekdays, leadMode, fixedDays);
    }

    /// <summary>
    /// Returns the first delivery date when payment should activate the purchase;
    /// null means keep <c>awaiting_confirmation</c>.
    /// </summary>
    internal static DateOnly? TryResolveAutoFirstDelivery(
        Settings settings,
        short? purchaseWeekday,
        DateOnly orderDate)
    {
        if (settings.ApprovalRequired)
        {
            return null;
        }

        short[] weekdaysForLead =
            string.Equals(settings.DaysMode, "customer_picks", StringComparison.OrdinalIgnoreCase)
            && purchaseWeekday is not null
                ? [purchaseWeekday.Value]
                : settings.Weekdays;

        if (weekdaysForLead.Length == 0)
        {
            return null;
        }

        var leadDays =
            string.Equals(settings.LeadTimeMode, "fixed_days", StringComparison.OrdinalIgnoreCase)
                ? Math.Max(0, settings.LeadTimeFixedDays ?? 0)
                : 0;

        return CustomerSubscriptionLeadTime.ResolveFirstDeliveryDate(orderDate, leadDays, weekdaysForLead);
    }
}
