using System.Globalization;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <param name="ZoneFacilityId">The facility that serves the outlet's delivery area.</param>
/// <param name="DefaultDiscount">The outlet's own discount, else the customer's, else the customer group's.</param>
/// <param name="CreditLimit">The limit to check this order against: the outlet's (or customer's) under per-outlet billing, else the customer's. Null when none is set.</param>
public sealed record OrderOutlet(
    Guid Id,
    string Name,
    string Status,
    bool IsPrimary,
    string AddressLine1,
    string? AddressLine2,
    string City,
    string? StateProvince,
    string PostalCode,
    string Country,
    string? ContactName,
    string? Phone,
    string? Instructions,
    Guid? ZoneFacilityId,
    string? ZoneName,
    short[]? DeliveryDays,
    decimal? MinimumOrder,
    decimal DefaultDiscount,
    string BillingMode,
    decimal? CreditLimit);

/// <summary>Which outlet an order is for, and what that outlet's terms say about it.</summary>
public static class OrderOutlets
{
    /// <summary>The requested outlet, or the customer's main outlet when none is given.</summary>
    public static async Task<OrderOutlet?> LoadAsync(
        NpgsqlDataSource dataSource, Guid orgId, Guid customerId, Guid? locationId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select l.id, l.name, l.status, l.is_primary, l.address_line1, l.address_line2, l.city, l.state_province, l.postal_code,
                   l.country, l.contact_name, l.phone, l.instructions,
                   z.facility_id, z.name, z.delivery_days, z.minimum_order_amount,
                   coalesce(l.standard_discount_percent, nullif(c.standard_discount_percent, 0), g.standard_discount_percent, 0),
                   c.billing_mode,
                   case when c.billing_mode = 'per_location' then coalesce(l.credit_limit, nullif(c.credit_limit, 0))
                        else nullif(c.credit_limit, 0) end
            from public.customer_locations l
            join public.customers c on c.id = l.customer_id
            left join public.customer_groups g on g.id = c.group_id
            left join public.delivery_zones z on z.id = l.delivery_zone_id and z.is_active
            where l.customer_id = @customer_id and l.organization_id = @org_id
              and (case when @location_id::uuid is null then l.is_primary else l.id = @location_id end)
            """;
        cmd.Parameters.AddWithValue("customer_id", customerId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.Add(new NpgsqlParameter("location_id", NpgsqlDbType.Uuid) { Value = (object?)locationId ?? DBNull.Value });
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        return new OrderOutlet(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetBoolean(3),
            reader.GetString(4),
            Text(5),
            reader.GetString(6),
            Text(7),
            reader.GetString(8),
            reader.GetString(9),
            Text(10),
            Text(11),
            Text(12),
            reader.IsDBNull(13) ? null : reader.GetGuid(13),
            Text(14),
            reader.IsDBNull(15) ? null : reader.GetFieldValue<short[]>(15),
            reader.IsDBNull(16) ? null : reader.GetDecimal(16),
            reader.GetDecimal(17),
            reader.GetString(18),
            reader.IsDBNull(19) ? null : reader.GetDecimal(19));
    }

    /// <summary>What the farm already has outstanding against the limit this order is checked against.</summary>
    public static async Task<decimal> OutstandingAsync(
        NpgsqlDataSource dataSource, Guid orgId, Guid customerId, OrderOutlet outlet, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var balances = await CustomerLocationEndpoints.OutletBalancesAsync(conn, null, orgId, customerId, cancellationToken);
        return outlet.BillingMode == "per_location"
            ? balances.Where(b => b.LocationId == outlet.Id).Sum(b => b.Outstanding)
            : balances.Sum(b => b.Outstanding);
    }

    /// <summary>Things the farm should know before it confirms. None of them blocks the order.</summary>
    public static List<string> Warnings(OrderOutlet outlet, DateOnly deliveryDate, decimal orderTotal, decimal outstanding, string currency)
    {
        var warnings = new List<string>();
        if (outlet.Status != "active")
        {
            warnings.Add($"{outlet.Name} is {outlet.Status}, not an approved outlet.");
        }

        if (outlet.DeliveryDays is { Length: > 0 } days && !days.Contains((short)deliveryDate.DayOfWeek))
        {
            var dayNames = string.Join(", ", days.Order().Select(d => CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)d)));
            warnings.Add($"{outlet.ZoneName} gets deliveries on {dayNames}, not {deliveryDate.DayOfWeek}.");
        }

        if (outlet.MinimumOrder is > 0 and var minimum && orderTotal < minimum)
        {
            warnings.Add($"Below the {outlet.ZoneName} minimum of {Amount(minimum, currency)}.");
        }

        if (outlet.CreditLimit is { } limit && outstanding + orderTotal > limit)
        {
            var who = outlet.BillingMode == "per_location" ? outlet.Name : "This customer";
            warnings.Add($"{who} would owe {Amount(outstanding + orderTotal, currency)}, over the {Amount(limit, currency)} credit limit.");
        }

        return warnings;
    }

    private static string Amount(decimal value, string currency) => $"{currency} {value.ToString("#,0.00", CultureInfo.InvariantCulture)}";
}
