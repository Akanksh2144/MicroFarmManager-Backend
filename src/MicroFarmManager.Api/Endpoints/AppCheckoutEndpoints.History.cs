using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Order history for Shiso and branded farm apps. List rows carry status, money,
/// delivery day, and a few product thumbnails; detail adds lines and the address.
/// </summary>
public static partial class AppCheckoutEndpoints
{
    private const int DefaultOrderPageSize = 20;
    private const int MaxOrderPageSize = 50;
    private const int PreviewLineCount = 4;

    private static async Task<IResult> ListOrdersAsync(
        [FromQuery] string? scope,
        [FromQuery] Guid? organizationId,
        [FromQuery] string? status,
        [FromQuery] int? limit,
        [FromQuery] DateTimeOffset? before,
        [FromQuery] Guid? beforeId,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (NormalizeScope(scope) is not { } appScope)
        {
            return EndpointHelpers.Invalid("scope", "Scope must be shiso or branded.");
        }

        if (appScope == "branded" && organizationId is null)
        {
            return EndpointHelpers.Invalid("organizationId", "organizationId is required for branded.");
        }

        if (before is not null && beforeId is null)
        {
            return EndpointHelpers.Invalid("beforeId", "Send beforeId with before (the last row's orderId).");
        }

        if (before is null && beforeId is not null)
        {
            return EndpointHelpers.Invalid("before", "Send before with beforeId (the last row's placedAt).");
        }

        var pageSize = limit is null or < 1
            ? DefaultOrderPageSize
            : Math.Min(limit.Value, MaxOrderPageSize);
        var statusFilter = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToLowerInvariant();

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (organizationId is { } orgId)
        {
            if (await LoadPersonAsync(conn, userId, appScope, orgId, cancellationToken) is null)
            {
                return await PersonErrorAsync(conn, userId, cancellationToken);
            }
        }
        else if (!await HasAppAccountAsync(conn, userId, "shiso", cancellationToken))
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        var headers = new List<HistoryHeader>();
        await using (var cmd = new NpgsqlCommand("""
            select so.id, so.organization_id, o.name, so.order_number, so.status::text, so.payment_status::text,
                   btrim(so.currency), so.target_delivery_date, so.created_at,
                   so.total_amount, so.internal_notes, so.app_scope,
                   coalesce((select sum(case when l.price_includes_tax then l.line_total else l.line_subtotal end)
                             from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id
                               and l.line_kind = 'product'), 0),
                   coalesce((select sum(l.line_tax) from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id
                               and not l.price_includes_tax), 0),
                   coalesce((select sum(l.line_total) from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id
                               and l.line_kind = 'delivery_fee'), 0),
                   coalesce((select count(*)::int from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id
                               and l.line_kind = 'product'), 0),
                   coalesce((select sum(l.line_tax) from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id
                               and l.price_includes_tax), 0)
            from public.sales_orders so
            join public.organizations o on o.id = so.organization_id
            where so.consumer_user_id = @user_id
              and so.app_scope = @scope
              and (@org_id::uuid is null or so.organization_id = @org_id)
              and (@status::text is null or so.status::text = @status)
              and (
                    @before::timestamptz is null
                    or so.created_at < @before
                    or (so.created_at = @before and so.id < @before_id)
                  )
            order by so.created_at desc, so.id desc
            limit @limit
            """, conn))
        {
            cmd.Parameters.AddWithValue("user_id", userId);
            cmd.Parameters.AddWithValue("scope", appScope);
            cmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
            cmd.Parameters.AddTyped("status", NpgsqlDbType.Text, statusFilter);
            cmd.Parameters.AddTyped("before", NpgsqlDbType.TimestampTz, before);
            cmd.Parameters.AddTyped("before_id", NpgsqlDbType.Uuid, beforeId);
            cmd.Parameters.AddWithValue("limit", pageSize);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                TryParseNote(reader.IsDBNull(10) ? null : reader.GetString(10), out var method, out _, out var kind, out _, out _);
                headers.Add(new HistoryHeader(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetFieldValue<DateOnly>(7),
                    reader.GetFieldValue<DateTimeOffset>(8),
                    reader.GetDecimal(12),
                    reader.GetDecimal(13),
                    reader.GetDecimal(14),
                    reader.GetDecimal(9),
                    method ?? "online",
                    kind ?? "basket",
                    reader.GetInt32(15),
                    reader.GetDecimal(16)));
            }
        }

        var previews = await LoadPreviewLinesAsync(conn, headers, cancellationToken);
        var prepaid = await LoadPrepaidExtrasAsync(conn, headers, cancellationToken);
        var orders = headers.Select(h => ToSummary(
            h,
            previews.GetValueOrDefault(h.OrderId) ?? [],
            prepaid.GetValueOrDefault(h.OrderId))).ToList();
        return Results.Ok(orders);
    }

    private static async Task<IResult> GetOrderAsync(
        Guid id,
        [FromQuery] string? scope,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (NormalizeScope(scope) is not { } appScope)
        {
            return EndpointHelpers.Invalid("scope", "Scope must be shiso or branded.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        HistoryHeader? header = null;
        AppOrderAddress? address = null;
        string? fssai = null;
        string? gstin = null;
        await using (var cmd = new NpgsqlCommand("""
            select so.id, so.organization_id, o.name, so.order_number, so.status::text, so.payment_status::text,
                   btrim(so.currency), so.target_delivery_date, so.created_at,
                   so.total_amount, so.internal_notes, so.app_scope,
                   coalesce((select sum(case when l.price_includes_tax then l.line_total else l.line_subtotal end)
                             from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id
                               and l.line_kind = 'product'), 0),
                   coalesce((select sum(l.line_tax) from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id
                               and not l.price_includes_tax), 0),
                   coalesce((select sum(l.line_total) from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id
                               and l.line_kind = 'delivery_fee'), 0),
                   coalesce((select count(*)::int from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id
                               and l.line_kind = 'product'), 0),
                   so.delivery_address_line1, so.delivery_address_line2, so.delivery_city,
                   so.delivery_postal_code, so.delivery_country,
                   nullif(btrim(o.fssai), ''), nullif(btrim(o.tax_id), ''),
                   coalesce((select sum(l.line_tax) from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id
                               and l.price_includes_tax), 0)
            from public.sales_orders so
            join public.organizations o on o.id = so.organization_id
            where so.id = @id
              and so.consumer_user_id = @user_id
              and so.app_scope = @scope
            """, conn))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("user_id", userId);
            cmd.Parameters.AddWithValue("scope", appScope);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return MissingOrder();
            }

            TryParseNote(reader.IsDBNull(10) ? null : reader.GetString(10), out var method, out _, out var kind, out _, out _);
            header = new HistoryHeader(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetFieldValue<DateOnly>(7),
                reader.GetFieldValue<DateTimeOffset>(8),
                reader.GetDecimal(12),
                reader.GetDecimal(13),
                reader.GetDecimal(14),
                reader.GetDecimal(9),
                method ?? "online",
                kind ?? "basket",
                reader.GetInt32(15),
                reader.GetDecimal(23));
            address = new AppOrderAddress(
                reader.IsDBNull(16) ? "" : reader.GetString(16),
                reader.IsDBNull(17) ? null : reader.GetString(17),
                reader.IsDBNull(18) ? "" : reader.GetString(18),
                reader.IsDBNull(19) ? "" : reader.GetString(19),
                reader.IsDBNull(20) ? "IN" : reader.GetString(20));
            fssai = reader.IsDBNull(21) ? null : reader.GetString(21);
            // The farm's tax id is free text; only a GSTIN is printed as one.
            var taxId = reader.IsDBNull(22) ? null : reader.GetString(22);
            gstin = taxId is not null && GstinShape().IsMatch(taxId) ? taxId : null;
        }

        if (await LoadPersonAsync(conn, userId, appScope, header.OrganizationId, cancellationToken) is null)
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        var lines = await LoadDetailLinesAsync(conn, header.OrderId, header.OrganizationId, cancellationToken);
        var prepaid = await LoadPrepaidExtrasAsync(conn, [header], cancellationToken);
        var extras = prepaid.GetValueOrDefault(header.OrderId);
        var preview = lines
            .Take(PreviewLineCount)
            .Select(l => new AppOrderItemPreview(l.ProductId, l.Name, l.Quantity, l.ImageUrl))
            .ToList();

        return Results.Ok(new AppOrderDetail(
            header.OrderId,
            header.OrderNumber,
            header.OrganizationId,
            header.FarmName,
            header.Status,
            header.PaymentStatus,
            header.Subtotal,
            header.Tax,
            header.DeliveryFee,
            header.Total,
            header.Currency,
            header.Method,
            header.Kind,
            header.DeliveryDate,
            header.PlacedAt,
            header.ItemCount,
            preview,
            extras?.VariantId,
            extras?.Weekday,
            extras?.Varieties ?? [],
            lines,
            address,
            fssai,
            gstin,
            header.TaxIncluded));
    }

    [GeneratedRegex("^[0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][0-9A-Z]Z[0-9A-Z]$")]
    private static partial Regex GstinShape();

    private static async Task<bool> HasAppAccountAsync(
        NpgsqlConnection conn, Guid userId, string appId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select 1 from public.app_accounts where user_id = @user_id and app_id = @app_id
            """, conn);
        cmd.Parameters.AddWithValue("user_id", userId);
        cmd.Parameters.AddWithValue("app_id", appId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<Dictionary<Guid, List<AppOrderItemPreview>>> LoadPreviewLinesAsync(
        NpgsqlConnection conn,
        IReadOnlyList<HistoryHeader> headers,
        CancellationToken cancellationToken)
    {
        var result = headers.ToDictionary(h => h.OrderId, _ => new List<AppOrderItemPreview>());
        if (headers.Count == 0)
        {
            return result;
        }

        var orderIds = headers.Select(h => h.OrderId).ToArray();
        await using var cmd = new NpgsqlCommand("""
            select ranked.sales_order_id, ranked.product_id, ranked.product_name, ranked.quantity_ordered, ranked.public_url
            from (
                select l.sales_order_id, l.product_id, l.product_name, l.quantity_ordered, img.public_url,
                       row_number() over (partition by l.sales_order_id order by l.line_number) as rn
                from public.sales_order_lines l
                left join lateral (
                    select img.public_url
                    from public.products p
                    join public.product_group_images img on img.group_id = p.group_id and img.organization_id = p.organization_id
                    where p.id = l.product_id and p.organization_id = l.organization_id
                    order by private.size_photo_rank(img.option_position, img.option_values, p.option1, p.option2, p.option3),
                             img.sort_order
                    limit 1
                ) img on true
                where l.sales_order_id = any(@ids)
                  and l.line_kind = 'product'
            ) ranked
            where ranked.rn <= @preview
            order by ranked.sales_order_id, ranked.rn
            """, conn);
        cmd.Parameters.AddWithValue("ids", orderIds);
        cmd.Parameters.AddWithValue("preview", PreviewLineCount);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var orderId = reader.GetGuid(0);
            if (!result.TryGetValue(orderId, out var list))
            {
                continue;
            }

            list.Add(new AppOrderItemPreview(
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return result;
    }

    private static async Task<List<AppOrderLine>> LoadDetailLinesAsync(
        NpgsqlConnection conn, Guid orderId, Guid organizationId, CancellationToken cancellationToken)
    {
        var lines = new List<AppOrderLine>();
        await using var cmd = new NpgsqlCommand("""
            select l.product_id, l.product_name, l.product_sku, l.quantity_ordered, l.unit_price,
                   l.line_total, img.public_url, l.is_gift
            from public.sales_order_lines l
            left join lateral (
                select img.public_url
                from public.products p
                join public.product_group_images img on img.group_id = p.group_id and img.organization_id = p.organization_id
                where p.id = l.product_id and p.organization_id = l.organization_id
                order by private.size_photo_rank(img.option_position, img.option_values, p.option1, p.option2, p.option3),
                         img.sort_order
                limit 1
            ) img on true
            where l.sales_order_id = @id
              and l.organization_id = @org_id
              and l.line_kind = 'product'
            order by l.line_number
            """, conn);
        cmd.Parameters.AddWithValue("id", orderId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new AppOrderLine(
                reader.IsDBNull(0) ? null : reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetInt32(3),
                reader.GetDecimal(4),
                reader.GetDecimal(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetBoolean(7)));
        }

        return lines;
    }

    private static async Task<Dictionary<Guid, PrepaidExtras>> LoadPrepaidExtrasAsync(
        NpgsqlConnection conn,
        IReadOnlyList<HistoryHeader> headers,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, PrepaidExtras>();
        var prepaid = headers.Where(h => h.Kind == "prepaid").ToList();
        if (prepaid.Count == 0)
        {
            return result;
        }

        var orderIds = prepaid.Select(h => h.OrderId).ToArray();
        if (await PurchaseTableExistsAsync(conn, null, cancellationToken))
        {
            await using (var cmd = new NpgsqlCommand("""
                select sales_order_id, variant_id, delivery_weekday, varieties
                from public.customer_subscription_purchases
                where sales_order_id = any(@ids)
                """, conn))
            {
                cmd.Parameters.AddWithValue("ids", orderIds);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    result[reader.GetGuid(0)] = new PrepaidExtras(
                        reader.GetGuid(1),
                        reader.IsDBNull(2) ? null : reader.GetFieldValue<short>(2),
                        reader.IsDBNull(3) ? [] : reader.GetFieldValue<string[]>(3));
                }
            }
        }

        var missing = prepaid.Where(h => !result.ContainsKey(h.OrderId)).Select(h => h.OrderId).ToArray();
        if (missing.Length > 0)
        {
            await using var branded = new NpgsqlCommand("""
                select sales_order_id, plan_id, delivery_weekday, varieties
                from public.branded_subscription_purchases
                where sales_order_id = any(@ids)
                """, conn);
            branded.Parameters.AddWithValue("ids", missing);
            await using var reader = await branded.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                result[reader.GetGuid(0)] = new PrepaidExtras(
                    reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetFieldValue<short>(2),
                    reader.IsDBNull(3) ? [] : reader.GetFieldValue<string[]>(3));
            }
        }

        foreach (var header in prepaid)
        {
            if (result.ContainsKey(header.OrderId))
            {
                continue;
            }

            await using var note = new NpgsqlCommand("""
                select notes from public.sales_order_lines
                where sales_order_id = @id and organization_id = @org_id and notes like 'branded-plan:%'
                order by line_number
                limit 1
                """, conn);
            note.Parameters.AddWithValue("id", header.OrderId);
            note.Parameters.AddWithValue("org_id", header.OrganizationId);
            if (await note.ExecuteScalarAsync(cancellationToken) is string text
                && TryParseBrandedNote(text, out var planId, out _, out _, out var day, out var names))
            {
                result[header.OrderId] = new PrepaidExtras(planId, day, names);
            }
        }

        return result;
    }

    private static AppOrderSummary ToSummary(
        HistoryHeader header,
        IReadOnlyList<AppOrderItemPreview> preview,
        PrepaidExtras? prepaid) => new(
        header.OrderId,
        header.OrderNumber,
        header.OrganizationId,
        header.FarmName,
        header.Status,
        header.PaymentStatus,
        header.Subtotal,
        header.Tax,
        header.DeliveryFee,
        header.Total,
        header.Currency,
        header.Method,
        header.Kind,
        header.DeliveryDate,
        header.PlacedAt,
        header.ItemCount,
        preview,
        prepaid?.VariantId,
        prepaid?.Weekday,
        prepaid?.Varieties ?? [],
        header.TaxIncluded);

    private sealed record HistoryHeader(
        Guid OrderId,
        Guid OrganizationId,
        string FarmName,
        string OrderNumber,
        string Status,
        string PaymentStatus,
        string Currency,
        DateOnly DeliveryDate,
        DateTimeOffset PlacedAt,
        decimal Subtotal,
        decimal Tax,
        decimal DeliveryFee,
        decimal Total,
        string Method,
        string Kind,
        int ItemCount,
        decimal TaxIncluded);

    private sealed record PrepaidExtras(Guid VariantId, short? Weekday, string[] Varieties);
}

public sealed record AppOrderItemPreview(
    Guid? ProductId,
    string Name,
    int Quantity,
    string? ImageUrl);

/// <param name="IsGift">It was free with the order, so ordering the same again leaves it out.</param>
public sealed record AppOrderLine(
    Guid? ProductId,
    string Name,
    string? Sku,
    int Quantity,
    decimal UnitPrice,
    decimal LineTotal,
    string? ImageUrl,
    bool IsGift = false);

public sealed record AppOrderAddress(
    string Line1,
    string? Line2,
    string City,
    string PostalCode,
    string Country);

public sealed record AppOrderSummary(
    Guid OrderId,
    string OrderNumber,
    Guid OrganizationId,
    string FarmName,
    string Status,
    string PaymentStatus,
    decimal Subtotal,
    decimal Tax,
    decimal DeliveryFee,
    decimal Total,
    string Currency,
    string Method,
    string Kind,
    DateOnly DeliveryDate,
    DateTimeOffset PlacedAt,
    int ItemCount,
    IReadOnlyList<AppOrderItemPreview> ItemsPreview,
    Guid? VariantId = null,
    short? Weekday = null,
    IReadOnlyList<string>? Varieties = null,
    decimal TaxIncluded = 0m);

public sealed record AppOrderDetail(
    Guid OrderId,
    string OrderNumber,
    Guid OrganizationId,
    string FarmName,
    string Status,
    string PaymentStatus,
    decimal Subtotal,
    decimal Tax,
    decimal DeliveryFee,
    decimal Total,
    string Currency,
    string Method,
    string Kind,
    DateOnly DeliveryDate,
    DateTimeOffset PlacedAt,
    int ItemCount,
    IReadOnlyList<AppOrderItemPreview> ItemsPreview,
    Guid? VariantId,
    short? Weekday,
    IReadOnlyList<string> Varieties,
    IReadOnlyList<AppOrderLine> Lines,
    AppOrderAddress Address,
    string? Fssai = null,
    string? Gstin = null,
    decimal TaxIncluded = 0m);
