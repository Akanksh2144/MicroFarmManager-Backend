using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// What someone adding an order by hand needs: who it's for, what can be sold today and for how much,
/// and how it's paid. Totals follow <see cref="OrderAmounts"/>, which the panel repeats while they type.
/// </summary>
public static partial class OrderEndpoints
{
    private const int CustomerChoicesPage = 50;
    private const decimal MaxDeliveryFee = 100_000m;

    /// <summary>The ways to pay that someone adding an order can pick. "online" is only for a checkout.</summary>
    private static readonly string[] StaffPaymentMethods = ["cod", "link", "by_hand", "later"];

    /// <summary>
    /// Customers to put on an order, the ones who ordered last first, 50 at a time from <c>offset</c>. <c>q</c> matches
    /// a name, a company, an email or a phone number, however it's typed.
    /// </summary>
    private static async Task<IResult> CustomerChoicesAsync(
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        string? q,
        int? offset,
        CancellationToken cancellationToken)
    {
        if (q is { Length: > MaxSearchLength })
        {
            return EndpointHelpers.Invalid(nameof(q), $"Keep the search to {MaxSearchLength} characters.");
        }

        if (offset is < 0)
        {
            return EndpointHelpers.Invalid(nameof(offset), "Offset can't be negative.");
        }

        var search = OrderSearch.From(q);
        await using var command = dataSource.CreateCommand("""
            with found as (
                select c.* from public.customers c
                where c.organization_id = @org_id and c.is_active and c.account_number is distinct from @holder and c.account_number is distinct from @walk_in
                  and (@search::text is null
                       or c.name ilike @search or c.company_name ilike @search or c.contact_name ilike @search or c.email ilike @search
                       or (@phone::text is not null and regexp_replace(c.phone, '[^0-9]', '', 'g') like @phone))
            )
            select c.id, c.name, c.phone, c.email,
                   coalesce(l.address_line1, c.delivery_address_line1), case when l.id is null then c.delivery_address_line2 else l.address_line2 end,
                   coalesce(l.city, c.delivery_city), case when l.id is null then c.delivery_state_province else l.state_province end,
                   coalesce(l.postal_code, c.delivery_postal_code), btrim(c.currency),
                   coalesce(l.standard_discount_percent, nullif(c.standard_discount_percent, 0), g.standard_discount_percent, 0),
                   coalesce(o.orders, 0)::int, o.last_at, c.company_name, c.tax_identifier
            from found c
            left join public.customer_locations l
                on l.customer_id = c.id and l.organization_id = c.organization_id and l.is_primary and nullif(btrim(l.address_line1), '') is not null
            left join public.customer_groups g on g.id = c.group_id and g.organization_id = c.organization_id
            left join (
                select so.customer_id, count(*) filter (where so.status <> 'cancelled') as orders, max(so.created_at) as last_at
                from public.sales_orders so
                where so.organization_id = @org_id
                group by so.customer_id
            ) o on o.customer_id = c.id
            order by o.last_at desc nulls last, lower(c.name), c.id
            offset @offset limit @take
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("holder", NpgsqlDbType.Text, DeliveryImport.RouteHolderAccount)
            .AddTyped("walk_in", NpgsqlDbType.Text, PosCustomers.WalkInAccount)
            .AddTyped("search", NpgsqlDbType.Text, search.Term)
            .AddTyped("phone", NpgsqlDbType.Text, search.Phone)
            .AddTyped("offset", NpgsqlDbType.Integer, offset ?? 0)
            .AddTyped("take", NpgsqlDbType.Integer, CustomerChoicesPage);

        var items = new List<OrderCustomerChoice>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Text(int i) => reader.IsDBNull(i) ? null : EndpointHelpers.TrimOrNull(reader.GetString(i));
            items.Add(new OrderCustomerChoice(
                reader.GetGuid(0),
                reader.GetString(1),
                Text(2),
                Text(3),
                Text(4),
                Text(5),
                Text(6),
                Text(7),
                Text(8),
                reader.GetString(9),
                reader.GetDecimal(10),
                reader.GetInt32(11),
                reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
                Text(14) is { } gstNumber && Gstin.IsValid(gstNumber) ? new OrderBusiness(Text(13) ?? string.Empty, gstNumber) : null));
        }

        return Results.Ok(items);
    }

    /// <summary>Everything that can be put on an order: each product with its sizes, today's price and what's left to sell.</summary>
    private static async Task<IResult> ProductChoicesAsync(
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select g.id, g.name, img.public_url, p.id, nullif(concat_ws(', ', p.option1, p.option2, p.option3), ''), p.name, p.sku, p.barcode,
                   btrim(p.currency), p.unit_price,
                   private.product_price_on(p.unit_price, p.sale_price, p.sale_starts_on, p.sale_ends_on, private.brand_today(@org_id)),
                   p.tax_rate_percent, p.price_includes_tax, p.sold_out,
                   case when p.counts_stock then coalesce(n.to_sell - n.held_back, 0) end
            from public.products p
            join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id
            left join private.stock_numbers(@org_id) n on n.product_id = p.id
            left join lateral (
                select i.public_url from public.product_group_images i
                where i.group_id = g.id and i.organization_id = @org_id
                order by i.option_position is not null, i.sort_order
                limit 1
            ) img on true
            where p.organization_id = @org_id and p.is_active and g.removed_at is null and p.loose_unit is null
            order by lower(g.name), g.id, p.size_order, p.id
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);

        var items = new List<OrderProductChoice>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var groupId = reader.GetGuid(0);
            if (items.Count == 0 || items[^1].Id != groupId)
            {
                items.Add(new OrderProductChoice(groupId, reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), []));
            }

            items[^1].Sizes.Add(new OrderSizeChoice(
                reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetString(8),
                reader.GetDecimal(9),
                reader.GetDecimal(10),
                reader.GetDecimal(11),
                reader.GetBoolean(12),
                reader.GetBoolean(13),
                reader.IsDBNull(14) ? null : reader.GetInt32(14)));
        }

        return Results.Ok(items);
    }

    /// <summary>What's wrong with the parts of a request that are about money, or null. Changing a price or a discount needs orders:edit.</summary>
    private static IResult? ValidateOrderMoney(CreateOrderRequest request, bool canEdit)
    {
        if (request.DeliveryFee is { } fee && (fee is < 0 or > MaxDeliveryFee || decimal.Round(fee, 2) != fee))
        {
            return EndpointHelpers.Invalid(nameof(request.DeliveryFee), $"Enter a delivery charge from 0 to {MaxDeliveryFee:0}, with at most two decimals.");
        }

        if (request.DiscountPercent is { } discount && (discount is < 0 or > 100 || decimal.Round(discount, 2) != discount))
        {
            return EndpointHelpers.Invalid(nameof(request.DiscountPercent), "Enter a discount from 0 to 100, with at most two decimals.");
        }

        if (request.PaymentMethod is not null && !StaffPaymentMethods.Contains(request.PaymentMethod))
        {
            return EndpointHelpers.Invalid(nameof(request.PaymentMethod), $"Choose one of: {string.Join(", ", StaffPaymentMethods)}.");
        }

        var isPaid = request.PaymentMethod == "by_hand";
        if (isPaid && !string.Equals(request.Status?.Trim(), PgEnum.Label(SalesOrderStatus.Confirmed), StringComparison.OrdinalIgnoreCase))
        {
            return EndpointHelpers.Invalid(nameof(request.Status), "Confirm the order to record its payment.");
        }

        if (isPaid && !OrderPayments.Methods.ContainsKey(request.PaidBy ?? string.Empty))
        {
            return EndpointHelpers.Invalid(nameof(request.PaidBy), $"Choose one of: {string.Join(", ", OrderPayments.Methods.Keys)}.");
        }

        if (request.PaymentReference is { Length: > OrderPayments.MaxReference })
        {
            return EndpointHelpers.Invalid(nameof(request.PaymentReference), $"Keep the reference to {OrderPayments.MaxReference} characters.");
        }

        return (request.DiscountPercent is not null || isPaid) && !canEdit
            ? Results.Problem(
                title: "Forbidden",
                detail: "Giving a discount or recording a payment needs permission to change orders.",
                statusCode: StatusCodes.Status403Forbidden)
            : null;
    }

    /// <summary>A price changed since the person saw the total, so they look again before the order is saved.</summary>
    private static IResult TotalChanged(decimal total, string doing = "adding") => Results.Problem(
        title: "The total has changed",
        detail: $"A price changed while you were {doing} this order. Check the new total.",
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "total_changed", ["total"] = total });

    /// <summary>Somebody else took the last ones since the list was shown. Saying it's fine adds the order anyway.</summary>
    private static IResult NotEnoughLeft(string detail) => Results.Problem(
        title: "Not enough left",
        detail: detail,
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "not_enough" });

    /// <summary>Prices what staff typed. Each line's own discount wins, then <paramref name="usualDiscount"/>.</summary>
    private static (IResult? Error, List<OrderItem>? Items) PriceLines(
        IReadOnlyList<CreateOrderLineItem> lines,
        IReadOnlyDictionary<Guid, ProductPricing> products,
        string currency,
        decimal usualDiscount,
        bool canOverridePrice)
    {
        var items = new List<OrderItem>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.QuantityOrdered <= 0)
            {
                return (EndpointHelpers.Invalid($"Lines[{i}].QuantityOrdered", "Quantity must be greater than zero."), null);
            }

            if (line.DiscountPercent is < 0 or > 100)
            {
                return (EndpointHelpers.Invalid($"Lines[{i}].DiscountPercent", "Discount must be between 0 and 100."), null);
            }

            var pricing = OrderLinePricing.Resolve(line, products.GetValueOrDefault(line.ProductId), currency, canOverridePrice);
            if (pricing.Forbidden)
            {
                return (Results.Problem(title: "Forbidden", detail: pricing.Error, statusCode: StatusCodes.Status403Forbidden), null);
            }

            if (pricing.Line is not { } priced)
            {
                return (EndpointHelpers.Invalid($"Lines[{i}].ProductId", pricing.Error!), null);
            }

            items.Add(OrderPlacement.Item(
                line.ProductId, priced, line.QuantityOrdered, line.DiscountPercent ?? usualDiscount, line.Notes?.Trim()));
        }

        return (null, items);
    }
}

/// <param name="DiscountPercent">What they usually get off: their own, else their group's.</param>
/// <param name="Orders">How many orders they've had, without cancelled ones.</param>
/// <param name="Business">Who their bills were for before, when it's a business.</param>
public sealed record OrderCustomerChoice(
    Guid Id,
    string Name,
    string? Phone,
    string? Email,
    string? AddressLine1,
    string? AddressLine2,
    string? City,
    string? StateProvince,
    string? PostalCode,
    string Currency,
    decimal DiscountPercent,
    int Orders,
    DateTimeOffset? LastOrderAt,
    OrderBusiness? Business);

public sealed record OrderProductChoice(Guid Id, string Name, string? ImageUrl, List<OrderSizeChoice> Sizes);

/// <param name="Label">Such as "500 g". Null when the product has one size without a name.</param>
/// <param name="PriceToday">The offer while one runs, otherwise <paramref name="UnitPrice"/>.</param>
/// <param name="SoldOut">Someone switched it to sold out by hand.</param>
/// <param name="ToSell">What's left to sell. Null when it isn't counted.</param>
public sealed record OrderSizeChoice(
    Guid ProductId,
    string? Label,
    string Name,
    string Sku,
    string? Barcode,
    string Currency,
    decimal UnitPrice,
    decimal PriceToday,
    decimal TaxRatePercent,
    bool PriceIncludesTax,
    bool SoldOut,
    int? ToSell);
