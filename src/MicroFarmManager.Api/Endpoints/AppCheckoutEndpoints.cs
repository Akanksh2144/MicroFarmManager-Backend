using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Checkout for Shiso and a branded farm app. The cart stays on the phone. The basket
/// screen quotes a total, then one place call prices the lines again and creates the
/// sales order. Online pay opens the farm's Razorpay or Stripe checkout on that same
/// screen. A prepaid card skips the cart and pays from its own review.
/// </summary>
public static partial class AppCheckoutEndpoints
{
    private const int MaxLines = 40;
    private const int MaxQuantity = 999;
    private const int MaxOrderNumberAttempts = 5;
    private static readonly TimeSpan StripeCheckoutLifetime = TimeSpan.FromHours(2);

    public static IEndpointRouteBuilder MapAppCheckoutEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/app").RequireAuthorization();
        group.MapGet("/farms", ListFarmsAsync).WithName("AppListFarms");
        group.MapGet("/{organizationId:guid}/shop", ShopAsync).WithName("AppShop");
        group.MapGet("/{organizationId:guid}/products/{groupId:guid}", ShopProductAsync).WithName("AppShopProduct");
        group.MapGet("/{organizationId:guid}/delivery-serviceability", DeliveryServiceabilityAsync)
            .WithName("AppDeliveryServiceability");
        group.MapGet("/{organizationId:guid}/coupons", ListCouponsAsync).WithName("AppListCoupons");
        group.MapPost("/quote", QuoteAsync).WithName("AppQuote");
        group.MapPost("/checkout", CheckoutAsync).WithName("AppCheckout");
        group.MapPost("/prepaid-quote", PrepaidQuoteAsync).WithName("AppPrepaidQuote");
        group.MapPost("/prepaid-checkout", PrepaidCheckoutAsync).WithName("AppPrepaidCheckout");
        group.MapGet("/orders", ListOrdersAsync).WithName("AppListOrders");
        group.MapGet("/orders/{id:guid}", GetOrderAsync).WithName("AppGetOrder");
        group.MapPost("/orders/{id:guid}/payment", StartPaymentAsync).WithName("AppOrderPayment");
        group.MapPost("/orders/{id:guid}/payment/verify", VerifyPaymentAsync).WithName("AppOrderPaymentVerify");
        MapSubscriptionEndpoints(group);
        MapVacationEndpoints(group);
        return app;
    }

    internal static async Task<bool> PurchaseTableExistsAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, CancellationToken cancellationToken)
    {
        await using var probe = new NpgsqlCommand(
            "select to_regclass('public.customer_subscription_purchases') is not null", conn, tx);
        return await probe.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>
    /// A paid prepaid card leaves awaiting_payment. The webhook and the app verify call
    /// both land here, through the order's payment status. No-op until the table exists.
    /// An order that was cancelled because nobody paid in time comes back when the money does.
    /// </summary>
    internal static async Task PromotePaidPurchaseAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        if (!await PurchaseTableExistsAsync(conn, tx, cancellationToken))
        {
            return;
        }

        await AlertCouponUsedAgainAsync(conn, tx, organizationId, orderId, cancellationToken);
        await using (var confirm = new NpgsqlCommand("""
            update public.sales_orders
            set status = 'confirmed', unpaid_cancelled_at = null,
                fulfillment_status = case when status = 'cancelled' then 'unfulfilled' else fulfillment_status end
            where id = @order_id
              and organization_id = @org_id
              and app_scope in ('shiso', 'branded')
              and (status = 'draft' or (status = 'cancelled' and unpaid_cancelled_at is not null))
              and payment_status = 'paid'
            """, conn, tx))
        {
            confirm.Parameters.AddWithValue("org_id", organizationId);
            confirm.Parameters.AddWithValue("order_id", orderId);
            await confirm.ExecuteNonQueryAsync(cancellationToken);
        }

        short? purchaseWeekday = null;
        DateOnly orderDate = DateOnly.FromDateTime(DateTime.UtcNow);
        await using (var peek = new NpgsqlCommand("""
            select delivery_weekday, created_at
            from public.customer_subscription_purchases
            where organization_id = @org_id
              and sales_order_id = @order_id
              and status = 'awaiting_payment'
            """, conn, tx))
        {
            peek.Parameters.AddWithValue("org_id", organizationId);
            peek.Parameters.AddWithValue("order_id", orderId);
            await using var reader = await peek.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                purchaseWeekday = reader.IsDBNull(0) ? null : reader.GetFieldValue<short>(0);
                if (!reader.IsDBNull(1))
                {
                    orderDate = DateOnly.FromDateTime(reader.GetFieldValue<DateTimeOffset>(1).UtcDateTime);
                }
            }
        }

        var settings = await PrepaidPurchaseActivation.LoadAsync(
            conn, tx, organizationId, cancellationToken);
        var firstDelivery = PrepaidPurchaseActivation.TryResolveAutoFirstDelivery(
            settings, purchaseWeekday, orderDate);

        await using var promote = new NpgsqlCommand("""
            update public.customer_subscription_purchases
            set status = @status,
                first_delivery_date = @first_date,
                next_delivery_date = @first_date,
                confirmed_at = case when @status = 'active' then now() else null end,
                updated_at = now()
            where organization_id = @org_id
              and sales_order_id = @order_id
              and status = 'awaiting_payment'
              and exists (
                  select 1 from public.sales_orders so
                  where so.id = @order_id
                    and so.organization_id = @org_id
                    and so.payment_status = 'paid'
                    and so.status <> 'cancelled')
            """, conn, tx);
        promote.Parameters.AddWithValue("org_id", organizationId);
        promote.Parameters.AddWithValue("order_id", orderId);
        promote.Parameters.AddWithValue(
            "status", firstDelivery is null ? "awaiting_confirmation" : "active");
        promote.Parameters.AddTyped("first_date", NpgsqlDbType.Date, firstDelivery);
        await promote.ExecuteNonQueryAsync(cancellationToken);
        if (firstDelivery is { } cardFirstDay)
        {
            await SetPrepaidOrderDeliveryDateAsync(
                conn, tx, organizationId, orderId, cardFirstDay, cancellationToken);
        }

        await InsertBrandedPurchaseIfPaidAsync(conn, tx, organizationId, orderId, cancellationToken);
    }

    /// <summary>
    /// Moves the paid prepaid order onto the first delivery day so Deliveries
    /// lists it only then (placeholder checkout date was farm today).
    /// </summary>
    internal static async Task SetPrepaidOrderDeliveryDateAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        Guid orderId,
        DateOnly deliveryDate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            update public.sales_orders
            set target_delivery_date = @day,
                updated_at = now()
            where id = @order_id
              and organization_id = @org_id
              and status not in ('cancelled', 'delivered')
              and not exists (
                  select 1 from public.sales_order_lines line
                  where line.sales_order_id = @order_id and line.organization_id = @org_id
                    and line.line_kind = 'product' and line.product_id is not null)
            """, conn, tx);
        command.Parameters.AddWithValue("order_id", orderId);
        command.Parameters.AddWithValue("org_id", organizationId);
        command.Parameters.AddWithValue("day", deliveryDate);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<IResult> DeliveryServiceabilityAsync(
        Guid organizationId,
        [FromQuery] string? scope,
        [FromQuery] string? pincode,
        ClaimsPrincipal user,
        HttpResponse response,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";

        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (NormalizeScope(scope) is not { } appScope)
        {
            return EndpointHelpers.Invalid("scope", "Scope must be shiso or branded.");
        }

        var postalCode = pincode?.Trim();
        if (postalCode is not { Length: 6 } || !postalCode.All(char.IsAsciiDigit))
        {
            return EndpointHelpers.Invalid("pincode", "Enter a six-digit pincode.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await LoadFarmAsync(conn, organizationId, cancellationToken) is not { } farm)
        {
            return MissingFarm();
        }

        if (appScope == "branded" && farm.BrandedStatus != "active")
        {
            return NotInApp();
        }

        // Shiso is one shared account; a farm app joins per farm.
        if (await LoadPersonAsync(conn, userId, appScope, organizationId, cancellationToken) is null)
        {
            return await PersonErrorAsync(conn, userId, cancellationToken, "checking delivery coverage");
        }

        var coverage = await AppDeliveryCoverage.CheckAsync(
            conn, null, organizationId, postalCode, requireShisoListing: appScope == "shiso", cancellationToken);
        if (coverage.Zone is not { } zone)
        {
            return Results.Ok(new { serviceable = false, reason = coverage.Reason });
        }

        return Results.Ok(new
        {
            serviceable = true,
            zone = new
            {
                name = zone.Name,
                deliveryDays = zone.DeliveryDays,
                cutoffDaysBefore = zone.CutoffDaysBefore,
                cutoffTime = zone.CutoffText,
            },
        });
    }

    private static async Task<IResult> ListCouponsAsync(
        Guid organizationId,
        [FromQuery] string? scope,
        ClaimsPrincipal user,
        HttpResponse response,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";

        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (NormalizeScope(scope) is not { } appScope)
        {
            return EndpointHelpers.Invalid("scope", "Scope must be shiso or branded.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await LoadPersonAsync(conn, userId, appScope, organizationId, cancellationToken) is null)
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        if (await LoadFarmAsync(conn, organizationId, cancellationToken) is not { } farm)
        {
            return MissingFarm();
        }

        if (appScope == "branded" && farm.BrandedStatus != "active")
        {
            return NotInApp();
        }

        var coupons = await StorefrontCouponPricing.ListAvailableAsync(
            conn, organizationId, appScope, farm.Today, userId, cancellationToken);
        return Results.Ok(new
        {
            coupons = coupons.Select(c => new
            {
                code = c.Code,
                description = c.Description,
                percent = c.Percent,
                amount = c.Amount,
                maxDiscount = c.MaxDiscount,
                minAmount = c.MinAmount,
                paymentMethod = c.PaymentMethod,
                endsOn = c.EndsOn,
                customerEligibility = c.CustomerEligibility,
            }),
        });
    }

    private static async Task<IResult> ShopAsync(
        Guid organizationId,
        [FromQuery] string? scope,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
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
        if (await LoadPersonAsync(conn, userId, appScope, organizationId, cancellationToken) is not { } person)
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        if (await LoadFarmAsync(conn, organizationId, cancellationToken) is not { } farm)
        {
            return MissingFarm();
        }

        if (appScope == "branded" && farm.BrandedStatus != "active")
        {
            return NotInApp();
        }

        var gateway = await GatewayReadyAsync(dataSource, secrets, organizationId, cancellationToken);
        var products = new List<AppShopProduct>();
        await using (var cmd = new NpgsqlCommand($"""
            select p.id, p.name, p.sku,
                   private.product_price_on(p.unit_price, p.sale_price, p.sale_starts_on, p.sale_ends_on, @today),
                   p.tax_rate_percent, p.sold_out or coalesce(stock.left_to_sell <= 0, false),
                   img.public_url, p.price_includes_tax, p.mrp, p.group_id, g.name,
                   nullif(concat_ws(', ', p.option1, p.option2, p.option3), ''), p.net_amount, p.net_unit, p.pack_count,
                   earlier.price
            from public.products p
            join public.product_groups g on g.id = p.group_id and g.organization_id = p.organization_id
            left join ({LeftToSellSql}) stock on stock.product_id = p.id
            left join lateral (
                select private.lowest_price_before(p.id, private.offer_began_on(p.id, @today)) as price
                where p.sale_price is not null
            ) earlier on earlier.price > p.sale_price
            left join lateral (
                select public_url
                from public.product_group_images
                where group_id = p.group_id and organization_id = p.organization_id
                order by private.size_photo_rank(option_position, option_values, p.option1, p.option2, p.option3), sort_order
                limit 1
            ) img on true
            where p.organization_id = @org_id
              and p.is_active
              and btrim(p.currency) = @currency
              and case when @scope = 'shiso' then p.publish_shiso else p.publish_branded end
            order by g.name, g.id, p.size_order, p.id
            limit 2000
            """, conn))
        {
            cmd.Parameters.AddWithValue("today", farm.Today);
            cmd.Parameters.AddWithValue("user_id", userId);
            cmd.Parameters.AddWithValue("org_id", organizationId);
            cmd.Parameters.AddWithValue("currency", farm.Currency);
            cmd.Parameters.AddWithValue("scope", appScope);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                products.Add(new AppShopProduct(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetDecimal(3),
                    reader.GetDecimal(4),
                    reader.GetBoolean(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetBoolean(7),
                    reader.IsDBNull(8) ? null : reader.GetDecimal(8),
                    reader.GetGuid(9),
                    reader.GetString(10),
                    reader.IsDBNull(11)
                        ? ProductAmounts.Label(
                            reader.IsDBNull(12) ? null : reader.GetDecimal(12), reader.IsDBNull(13) ? null : reader.GetString(13), reader.GetInt16(14))
                        : reader.GetString(11),
                    reader.IsDBNull(15) ? null : reader.GetDecimal(15)));
            }
        }

        return Results.Ok(new AppShopResponse(
            organizationId,
            farm.Name,
            farm.Currency,
            farm.DeliveryCharge,
            farm.FreeDeliveryLimit,
            farm.MinimumOrderAmount,
            farm.OnlineFlag && gateway,
            farm.CodFlag,
            products));
    }

    /// <summary>What one product's page says. The shop list leaves it out, so 300 sizes still load fast.</summary>
    private static async Task<IResult> ShopProductAsync(
        Guid organizationId,
        Guid groupId,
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
        if (await LoadPersonAsync(conn, userId, appScope, organizationId, cancellationToken) is null)
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        if (await LoadFarmAsync(conn, organizationId, cancellationToken) is not { } farm)
        {
            return MissingFarm();
        }

        if (appScope == "branded" && farm.BrandedStatus != "active")
        {
            return NotInApp();
        }

        // The same products the shop list has, so a hidden one can't be read by its id.
        await using var cmd = new NpgsqlCommand("""
            with sizes as (
                select p.id, p.option1, p.option2, p.option3
                from public.products p
                where p.group_id = @group_id
                  and p.organization_id = @org_id
                  and p.is_active
                  and btrim(p.currency) = @currency
                  and case when @scope = 'shiso' then p.publish_shiso else p.publish_branded end
            ), photos as (
                select i.public_url, i.alt_text, i.option_position, i.option_values, row_number() over (order by i.sort_order) - 1 as place
                from public.product_group_images i
                where i.group_id = @group_id and i.organization_id = @org_id
            ), shown as (
                select s.id, i.place, r.rank, min(r.rank) over (partition by s.id) as best
                from sizes s
                cross join photos i
                cross join lateral (
                    select private.size_photo_rank(i.option_position, i.option_values, s.option1, s.option2, s.option3) as rank
                ) r
            )
            select g.name, g.description, g.description_body::text,
                   coalesce((
                       select jsonb_agg(jsonb_build_object('title', s.title, 'format', s.format, 'note', s.note, 'body', s.body) order by s.sort_order)::text
                       from public.product_group_sections s
                       where s.group_id = g.id and s.organization_id = g.organization_id), '[]'),
                   coalesce((select jsonb_agg(jsonb_build_object('publicUrl', public_url, 'altText', alt_text) order by place)::text from photos), '[]'),
                   -- Its own photos, then the product's. Only without either does it borrow one from another size.
                   coalesce((
                       select jsonb_object_agg(each.id, each.places)::text
                       from (
                           select id, jsonb_agg(place order by rank, place) as places
                           from shown
                           where rank < 2 or (best = 2 and place = 0)
                           group by id) each), '{}')
            from public.product_groups g
            where g.id = @group_id
              and g.organization_id = @org_id
              and exists (select 1 from sizes)
            """, conn);
        cmd.Parameters.AddWithValue("group_id", groupId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("currency", farm.Currency);
        cmd.Parameters.AddWithValue("scope", appScope);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return EndpointHelpers.NotFound("This product isn't in the shop any more.");
        }

        var words = reader.IsDBNull(1) ? null : reader.GetString(1);
        JsonElement? body = null;
        if (!reader.IsDBNull(2))
        {
            (var shown, words) = FormattedText.ForShoppers(JsonSerializer.Deserialize<JsonElement>(reader.GetString(2)));
            body = shown is null ? null : JsonSerializer.Deserialize<JsonElement>(shown);
        }

        return Results.Ok(new AppShopProductPage(
            groupId, reader.GetString(0), words, body,
            JsonSerializer.Deserialize<List<ProductDetailSectionResponse>>(reader.GetString(3), JsonSerializerOptions.Web) ?? [],
            JsonSerializer.Deserialize<List<AppShopPhoto>>(reader.GetString(4), JsonSerializerOptions.Web) ?? [],
            JsonSerializer.Deserialize<Dictionary<Guid, int[]>>(reader.GetString(5), JsonSerializerOptions.Web) ?? []));
    }

    // Shop still returns the display charge from the one_time profile (no address).

    private static async Task<IResult> QuoteAsync(
        AppQuoteRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (ValidateBasket(request.Scope, request.OrganizationId, request.AddressId, request.DeliveryDate, request.Lines, method: null, clientRequestId: null, requirePlace: false) is { } invalid)
        {
            return invalid;
        }

        var scope = NormalizeScope(request.Scope)!;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await LoadPersonAsync(conn, userId, scope, request.OrganizationId, cancellationToken) is null)
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        if (await LoadFarmAsync(conn, request.OrganizationId, cancellationToken) is not { } farm)
        {
            return MissingFarm();
        }

        if (scope == "branded" && farm.BrandedStatus != "active")
        {
            return NotInApp();
        }

        if (await LoadAddressAsync(conn, userId, request.AddressId, cancellationToken) is not { } quoteAddress)
        {
            return Conflict("Choose one of your saved places.");
        }

        if (request.DeliveryDate < farm.Today)
        {
            return Conflict("Pick today or a later delivery day.");
        }

        if (await AppDeliveryCoverage.RequireAsync(
                conn, farm.Id, farm.Name, quoteAddress.Pincode, request.DeliveryDate, null, cancellationToken) is { } undeliverable)
        {
            return undeliverable;
        }

        var priced = await PriceBasketAsync(
            conn, farm, scope, userId, request.Lines!, quoteAddress, request.CouponCode, paymentMethod: null, cancellationToken);
        if (priced.Error is not null)
        {
            return priced.Error;
        }

        // Only the quote looks at the count. At checkout the items are kept as the order is saved, and a
        // repeated tap must find the order it already placed, not "sold out" because of it.
        if (await NotEnoughAsync(conn, farm.Id, userId, request.Lines!, cancellationToken) is { } notEnough)
        {
            return Conflict(notEnough);
        }

        // Quote still returns amounts when under the minimum so the cart can
        // show progress; checkout rejects below.
        var gateway = await GatewayReadyAsync(dataSource, secrets, farm.Id, cancellationToken);
        return Results.Ok(Quote(priced.Basket!, farm, gateway, priced.Resolution));
    }

    private static async Task<IResult> CheckoutAsync(
        AppCheckoutRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] IConfiguration configuration,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        [FromServices] IRazorpayClient razorpay,
        [FromServices] IStripeClient stripe,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (ValidateBasket(request.Scope, request.OrganizationId, request.AddressId, request.DeliveryDate, request.Lines, request.Method, request.ClientRequestId, requirePlace: true) is { } invalid)
        {
            return invalid;
        }

        var scope = NormalizeScope(request.Scope)!;
        var method = NormalizeMethod(request.Method)!;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await LoadPersonAsync(conn, userId, scope, request.OrganizationId, cancellationToken) is not { } person)
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        if (await LoadFarmAsync(conn, request.OrganizationId, cancellationToken) is not { } farm)
        {
            return MissingFarm();
        }

        if (scope == "branded" && farm.BrandedStatus != "active")
        {
            return NotInApp();
        }

        if (farm.FacilityId is null)
        {
            return Conflict("This farm is not ready for orders.");
        }

        if (await LoadAddressAsync(conn, userId, request.AddressId, cancellationToken) is not { } address)
        {
            return Conflict("Choose one of your saved places.");
        }

        if (request.DeliveryDate < farm.Today)
        {
            return Conflict("Pick today or a later delivery day.");
        }

        if (await AppDeliveryCoverage.RequireAsync(
                conn, farm.Id, farm.Name, address.Pincode, request.DeliveryDate, null, cancellationToken) is { } undeliverable)
        {
            return undeliverable;
        }

        var priced = await PriceBasketAsync(
            conn, farm, scope, userId, request.Lines!, address, request.CouponCode, method, cancellationToken);
        if (priced.Error is not null)
        {
            return priced.Error;
        }

        if (BelowMinimum(farm, priced.Basket!) is { } underMinimum)
        {
            return underMinimum;
        }

        // ₹0 after a coupon (or free basket) places as paid with no gateway.
        if (priced.Basket!.Total >= 1m)
        {
            var gateway = await GatewayReadyAsync(dataSource, secrets, farm.Id, cancellationToken);
            if (method == "online" && !(farm.OnlineFlag && gateway))
            {
                return Conflict("This farm does not take payments in the app yet.");
            }

            if (method == "cod" && !farm.CodFlag)
            {
                return Conflict("This farm does not take cash on delivery.");
            }
        }

        var intent = new CheckoutIntent(
            scope,
            method,
            request.AddressId,
            request.DeliveryDate,
            request.Lines!.Select(l => (l.ProductId, l.Quantity)).ToArray(),
            null,
            "basket",
            StorefrontCouponPricing.NormalizeCode(request.CouponCode));
        return await PlaceAsync(
            conn, userId, person, farm, address, intent, priced.Basket, request.ClientRequestId!.Value,
            http, configuration, dataSource, secrets, razorpay, stripe, realtime, cancellationToken);
    }

    private static async Task<IResult> PrepaidQuoteAsync(
        AppPrepaidQuoteRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        var plans = NormalizePrepaidPlans(request.VariantId, request.Plans);
        if (plans.Error is not null)
        {
            return plans.Error;
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var loaded = await LoadPrepaidContextAsync(
            conn,
            request.Scope,
            request.OrganizationId,
            plans.Plans!,
            request.AddressId,
            request.DeliveryWeekday,
            request.Varieties,
            request.CouponCode,
            userId,
            requireGateway: false,
            dataSource,
            secrets,
            cancellationToken);
        if (loaded.Error is not null)
        {
            return loaded.Error;
        }

        var gateway = await GatewayReadyAsync(dataSource, secrets, loaded.Farm!.Id, cancellationToken);
        return Results.Ok(Quote(loaded.Basket!, loaded.Farm, gateway, resolution: null));
    }

    private static async Task<IResult> PrepaidCheckoutAsync(
        AppPrepaidRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] IConfiguration configuration,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        [FromServices] IRazorpayClient razorpay,
        [FromServices] IStripeClient stripe,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (request.ClientRequestId is null || request.ClientRequestId == Guid.Empty)
        {
            return EndpointHelpers.Invalid("clientRequestId", "Send an idempotency key for this checkout.");
        }

        var method = EndpointHelpers.TrimOrNull(request.Method)?.ToLowerInvariant();
        if (method is not (null or "online" or "cod"))
        {
            return EndpointHelpers.Invalid("method", "Pay online.");
        }

        if (method == "cod")
        {
            return Conflict("A prepaid card is paid online.");
        }

        var plans = NormalizePrepaidPlans(request.VariantId, request.Plans);
        if (plans.Error is not null)
        {
            return plans.Error;
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var loaded = await LoadPrepaidContextAsync(
            conn,
            request.Scope,
            request.OrganizationId,
            plans.Plans!,
            request.AddressId,
            request.DeliveryWeekday,
            request.Varieties,
            request.CouponCode,
            userId,
            requireGateway: false,
            dataSource,
            secrets,
            cancellationToken);
        if (loaded.Error is not null)
        {
            return loaded.Error;
        }

        if (loaded.Basket!.Total >= 1m
            && (!await GatewayReadyAsync(dataSource, secrets, loaded.Farm!.Id, cancellationToken) || !loaded.Farm.OnlineFlag))
        {
            return Conflict("This farm does not take payments in the app yet.");
        }

        var intent = new CheckoutIntent(
            loaded.Scope!,
            "online",
            request.AddressId,
            loaded.Farm!.Today,
            null,
            loaded.Purchases,
            "prepaid",
            StorefrontCouponPricing.NormalizeCode(request.CouponCode));
        return await PlaceAsync(
            conn,
            userId,
            loaded.Person!,
            loaded.Farm,
            loaded.Address!,
            intent,
            loaded.Basket,
            request.ClientRequestId.Value,
            http,
            configuration,
            dataSource,
            secrets,
            razorpay,
            stripe,
            realtime,
            cancellationToken);
    }

    /// <summary>
    /// One <paramref name="variantId"/> or a <paramref name="plans"/> list, not both.
    /// Duplicate plan ids add their quantities. Cap is <see cref="MaxLines"/> units.
    /// </summary>
    private static (IResult? Error, IReadOnlyList<(Guid VariantId, int Quantity)>? Plans) NormalizePrepaidPlans(
        Guid? variantId,
        List<AppPrepaidPlanRequest>? plans)
    {
        var hasPlans = plans is { Count: > 0 };
        var hasVariant = variantId is { } id && id != Guid.Empty;
        if (hasPlans && hasVariant)
        {
            return (EndpointHelpers.Invalid("plans", "Send plans or variantId, not both."), null);
        }

        if (!hasPlans && !hasVariant)
        {
            return (EndpointHelpers.Invalid("variantId", "Pick a card."), null);
        }

        if (!hasPlans)
        {
            return (null, [(variantId!.Value, 1)]);
        }

        var order = new List<Guid>();
        var merged = new Dictionary<Guid, int>();
        foreach (var plan in plans!)
        {
            if (plan.VariantId == Guid.Empty)
            {
                return (EndpointHelpers.Invalid("plans", "Pick a card."), null);
            }

            if (plan.Quantity is < 1 or > MaxQuantity)
            {
                return (EndpointHelpers.Invalid("plans", $"Each plan quantity must be between 1 and {MaxQuantity}."), null);
            }

            if (!merged.ContainsKey(plan.VariantId))
            {
                order.Add(plan.VariantId);
            }

            merged[plan.VariantId] = merged.GetValueOrDefault(plan.VariantId) + plan.Quantity;
        }

        if (merged.Values.Sum() > MaxLines)
        {
            return (EndpointHelpers.Invalid("plans", $"At most {MaxLines} plans in one checkout."), null);
        }

        return (null, order.Select(id => (id, merged[id])).ToList());
    }

    private static async Task<(
        IResult? Error,
        string? Scope,
        Person? Person,
        FarmContext? Farm,
        SavedAddress? Address,
        PricedBasket? Basket,
        IReadOnlyList<PurchaseDraft>? Purchases)> LoadPrepaidContextAsync(
        NpgsqlConnection conn,
        string? scopeRaw,
        Guid organizationId,
        IReadOnlyList<(Guid VariantId, int Quantity)> plans,
        Guid addressId,
        int? deliveryWeekday,
        List<string>? varietiesRaw,
        string? couponCode,
        Guid userId,
        bool requireGateway,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        CancellationToken cancellationToken)
    {
        if (NormalizeScope(scopeRaw) is not { } scope)
        {
            return (EndpointHelpers.Invalid("scope", "Scope must be shiso or branded."), null, null, null, null, null, null);
        }

        if (organizationId == Guid.Empty)
        {
            return (EndpointHelpers.Invalid("organizationId", "Pick the farm."), null, null, null, null, null, null);
        }

        if (addressId == Guid.Empty)
        {
            return (EndpointHelpers.Invalid("addressId", "Choose one of your saved places."), null, null, null, null, null, null);
        }

        if (NormalizeVarieties(varietiesRaw) is not { } varieties)
        {
            return (EndpointHelpers.Invalid("varieties", "Send at most 40 varieties, each 40 characters or fewer."), null, null, null, null, null, null);
        }

        if (await LoadPersonAsync(conn, userId, scope, organizationId, cancellationToken) is not { } person)
        {
            return (await PersonErrorAsync(conn, userId, cancellationToken), null, null, null, null, null, null);
        }

        if (await LoadFarmAsync(conn, organizationId, cancellationToken) is not { } farm)
        {
            return (MissingFarm(), null, null, null, null, null, null);
        }

        if (scope == "branded" && farm.BrandedStatus != "active")
        {
            return (NotInApp(), null, null, null, null, null, null);
        }

        if (farm.FacilityId is null)
        {
            return (Conflict("This farm is not ready for orders."), null, null, null, null, null, null);
        }

        if (await LoadAddressAsync(conn, userId, addressId, cancellationToken) is not { } address)
        {
            return (Conflict("Choose one of your saved places."), null, null, null, null, null, null);
        }

        if (await AppDeliveryCoverage.RequireAsync(
                conn, farm.Id, farm.Name, address.Pincode, null, deliveryWeekday, cancellationToken) is { } undeliverable)
        {
            return (undeliverable, null, null, null, null, null, null);
        }

        if (requireGateway && (!await GatewayReadyAsync(dataSource, secrets, farm.Id, cancellationToken) || !farm.OnlineFlag))
        {
            return (Conflict("This farm does not take payments in the app yet."), null, null, null, null, null, null);
        }

        var productLines = new List<PricedLine>();
        var drafts = new List<PurchaseDraft>();
        var deliveryFee = 0m;
        foreach (var (variantId, quantity) in plans)
        {
            for (var unit = 0; unit < quantity; unit++)
            {
                var card = await LoadCardAsync(conn, farm, variantId, deliveryWeekday, varieties, address, cancellationToken);
                if (card.Error is not null)
                {
                    return (card.Error, null, null, null, null, null, null);
                }

                productLines.AddRange(card.Basket!.Lines.Where(line => line.Kind == SalesOrderLineKinds.Product));
                deliveryFee += card.Basket.DeliveryFee;
                drafts.Add(card.Purchase!);
            }
        }

        var priced = await ApplyMerchandiseCouponAsync(
            conn, farm, scope, userId, couponCode, paymentMethod: "online", WithFee(productLines, deliveryFee), cancellationToken);
        if (priced.Error is not null)
        {
            return (priced.Error, null, null, null, null, null, null);
        }

        return (null, scope, person, farm, address, priced.Basket, drafts);
    }

    /// <summary>
    /// Applies a storefront coupon to merchandise lines only. Delivery fee is unchanged.
    /// </summary>
    private static async Task<(IResult? Error, PricedBasket? Basket)> ApplyMerchandiseCouponAsync(
        NpgsqlConnection conn,
        FarmContext farm,
        string scope,
        Guid userId,
        string? couponCode,
        string? paymentMethod,
        PricedBasket basket,
        CancellationToken cancellationToken)
    {
        var productLines = basket.Lines
            .Where(line => line.Kind == SalesOrderLineKinds.Product)
            .ToList();
        var fee = basket.DeliveryFee;
        var productGross = productLines.Sum(line => line.Amounts.Gross);
        var preCouponSubtotal = productLines.Sum(line => line.Amounts.Shown);

        var coupon = await StorefrontCouponPricing.TryApplyAsync(
            conn,
            tx: null,
            farm.Id,
            scope,
            farm.Today,
            userId,
            couponCode,
            productGross,
            paymentMethod,
            cancellationToken,
            replacesUnpaid: false);
        if (coupon.Error is not null)
        {
            return (coupon.Error, null);
        }

        if (coupon.Applied is not null && coupon.DiscountPercent > 0m)
        {
            productLines = productLines.Select(line =>
            {
                var amounts = OrderAmounts.Line(
                    line.Quantity, line.Amounts.UnitPrice, line.Amounts.TaxRatePercent, coupon.DiscountPercent, line.Amounts.PriceIncludesTax);
                return line with { Amounts = amounts };
            }).ToList();
        }

        return (null, WithFee(productLines, fee, preCouponSubtotal, coupon.Applied));
    }

    private static async Task<IResult> StartPaymentAsync(
        Guid id,
        StartCheckoutRequest? request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] IConfiguration configuration,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        [FromServices] IRazorpayClient razorpay,
        [FromServices] IStripeClient stripe,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        var requested = EndpointHelpers.TrimOrNull(request?.Provider)?.ToLowerInvariant();
        if (requested is not null && !GatewayPayments.Providers.Contains(requested))
        {
            return EndpointHelpers.Invalid("provider", "Provider must be razorpay or stripe.");
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await LoadPlacedAsync(conn, null, userId, orderId: id, requestId: null, organizationId: null, cancellationToken) is not { } preview)
        {
            return MissingOrder();
        }

        if (await LoadPersonAsync(conn, userId, preview.AppScope, preview.OrganizationId, cancellationToken) is not { } person)
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        if (preview.Status == "cancelled")
        {
            return Conflict(preview.NotPaidInTime ? NotPaidInTimeMessage : "This order is cancelled, so there is nothing to pay.");
        }

        if (preview.Method != "online")
        {
            return Conflict("This order is cash on delivery.");
        }

        if (preview.PaymentStatus is "paid" or "refunded" or "voided")
        {
            return Conflict("This order is already paid.");
        }

        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await LockAsync(conn, tx, $"app_pay:{id}", cancellationToken);
        var placed = await LoadPlacedAsync(conn, tx, userId, id, null, null, cancellationToken) ?? preview;
        if (placed.Status == "cancelled")
        {
            return Conflict(placed.NotPaidInTime ? NotPaidInTimeMessage : "This order is cancelled, so there is nothing to pay.");
        }

        var payment = await EnsurePaymentAsync(
            conn, tx, placed, person, requested, http, configuration, dataSource, secrets, razorpay, stripe, userId, cancellationToken);
        if (payment.Error is not null)
        {
            return payment.Error;
        }

        await tx.CommitAsync(cancellationToken);
        return Results.Ok(payment.Payment);
    }

    private static async Task<IResult> VerifyPaymentAsync(
        Guid id,
        VerifyCheckoutRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        [FromServices] IRazorpayClient razorpay,
        [FromServices] IStripeClient stripe,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var provider = EndpointHelpers.TrimOrNull(request.Provider)?.ToLowerInvariant() ?? GatewayPayments.Razorpay;
        if (!GatewayPayments.Providers.Contains(provider))
        {
            return EndpointHelpers.Invalid("provider", "Provider must be razorpay or stripe.");
        }

        var externalId = provider == GatewayPayments.Stripe
            ? EndpointHelpers.TrimOrNull(request.SessionId)
            : EndpointHelpers.TrimOrNull(request.RazorpayOrderId);
        var paymentId = EndpointHelpers.TrimOrNull(request.RazorpayPaymentId);
        if (provider == GatewayPayments.Stripe && externalId is null)
        {
            return EndpointHelpers.Invalid("sessionId", "Send the Stripe Checkout Session id.");
        }

        if (provider == GatewayPayments.Razorpay && (externalId is null || paymentId is null || EndpointHelpers.TrimOrNull(request.RazorpaySignature) is null))
        {
            return EndpointHelpers.Invalid("razorpaySignature", "Send the order id, payment id and signature Razorpay Checkout returned.");
        }

        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        if (await LoadPlacedAsync(conn, null, userId, id, null, null, cancellationToken) is not { } placed)
        {
            return MissingOrder();
        }

        if (await LoadPersonAsync(conn, userId, placed.AppScope, placed.OrganizationId, cancellationToken) is null)
        {
            return await PersonErrorAsync(conn, userId, cancellationToken);
        }

        var link = await GatewayPayments.FindByExternalIdAsync(conn, null, placed.OrganizationId, provider, externalId!, cancellationToken);
        if (link is null || link.SalesOrderId != id || link.Kind != GatewayPayments.CheckoutKind)
        {
            return EndpointHelpers.NotFound($"No {GatewayPayments.DisplayName(provider)} payment for this order with that id.");
        }

        string status;
        decimal amountPaid;
        IReadOnlyList<GatewayPayments.CapturedPayment> payments;
        if (provider == GatewayPayments.Stripe)
        {
            if (await StripeEndpoints.CredentialsAsync(dataSource, secrets, placed.OrganizationId, cancellationToken) is not { } keys)
            {
                return StripeEndpoints.NotConnected();
            }

            try
            {
                var session = await stripe.GetCheckoutSessionAsync(keys.Credentials, link.ExternalId, cancellationToken);
                (status, amountPaid, payments) = (session.LinkStatus, session.AmountPaid, session.Payments);
            }
            catch (StripeApiException)
            {
                return Results.Accepted($"/api/v1/app/orders/{id}", ToResponse(placed, null));
            }
        }
        else
        {
            if (await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, placed.OrganizationId, cancellationToken) is not { } keys)
            {
                return RazorpayEndpoints.NotConnected();
            }

            if (!RazorpayEndpoints.IsValidCheckoutSignature(link.ExternalId, paymentId!, request.RazorpaySignature, keys.Credentials.KeySecret))
            {
                return Results.Problem(
                    "Razorpay's signature for this payment does not match. If money left your account, the farm will see it once Razorpay confirms it.",
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Payment not verified");
            }

            try
            {
                var remote = await razorpay.GetOrderAsync(keys.Credentials, link.ExternalId, cancellationToken);
                if (remote.Status != "paid")
                {
                    return Results.Accepted($"/api/v1/app/orders/{id}", ToResponse(placed, null));
                }

                if (remote.AmountPaid != link.Amount)
                {
                    return Conflict("The captured amount does not match this order.");
                }

                var captured = await razorpay.GetOrderPaymentsAsync(keys.Credentials, link.ExternalId, cancellationToken);
                (status, amountPaid, payments) = ("paid", remote.AmountPaid, GatewayPayments.Captured(captured).ToList());
            }
            catch (RazorpayApiException)
            {
                return Results.Accepted($"/api/v1/app/orders/{id}", ToResponse(placed, null));
            }
        }

        await GatewayPayments.ApplyAndPublishAsync(conn, link, status, amountPaid, payments, realtime, cancellationToken);
        var settled = await LoadPlacedAsync(conn, null, userId, id, null, null, cancellationToken) ?? placed;
        return Results.Ok(ToResponse(settled, null));
    }

    private static async Task<IResult> PlaceAsync(
        NpgsqlConnection conn,
        Guid userId,
        Person person,
        FarmContext farm,
        SavedAddress address,
        CheckoutIntent intent,
        PricedBasket basket,
        Guid clientRequestId,
        HttpContext http,
        IConfiguration configuration,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        IRazorpayClient razorpay,
        IStripeClient stripe,
        IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var replay = false;
        var created = false;
        Guid orderId = Guid.Empty;
        CheckoutPaymentResponse? payment = null;
        // Keeping items locks them, so the gateway is only called once a basket is saved. Otherwise a slow
        // gateway would hold up every shopper of the same product. Prepaid cards and farms keep no items.
        var keepsItems = intent.Purchases is not { Count: > 0 } && !farm.Grows;
        if (keepsItems
            && await EarlierPaymentOnItsWayAsync(
                conn, userId, farm.Id, clientRequestId, razorpay, stripe, dataSource, secrets, cancellationToken))
        {
            return Conflict(PaymentOnItsWayMessage);
        }

        await using (var tx = await conn.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                await LockAsync(conn, tx, $"app_checkout:{userId}:{clientRequestId}", cancellationToken);
                var existing = await LoadPlacedAsync(conn, tx, userId, null, clientRequestId, farm.Id, cancellationToken);
                if (existing is { Status: "cancelled", NotPaidInTime: true })
                {
                    // Their time ran out and they tapped again: this is a new order.
                    await ForgetRequestAsync(conn, tx, farm.Id, existing.Id, cancellationToken);
                    existing = null;
                }

                if (existing is not null)
                {
                    if (!Matches(existing, intent))
                    {
                        return Mismatch();
                    }

                    if (intent.Purchases is { Count: > 0 } && existing.AddressId != intent.AddressId
                        && !await PaymentAttemptedAsync(conn, tx, existing, razorpay, dataSource, secrets, cancellationToken))
                    {
                        await UpdateAddressAsync(conn, tx, existing.Id, farm.Id, intent, address, cancellationToken);
                    }

                    if (existing.Status == "cancelled")
                    {
                        return Conflict("This order is cancelled, so there is nothing to pay.");
                    }

                    orderId = existing.Id;
                    if (!keepsItems
                        && IsPayable(basket)
                        && intent.Method == "online"
                        && existing.PaymentStatus is "pending" or "partially_paid")
                    {
                        await LockAsync(conn, tx, $"app_pay:{existing.Id}", cancellationToken);
                        var opened = await EnsurePaymentAsync(
                            conn, tx, existing, person, null, http, configuration, dataSource, secrets, razorpay, stripe, userId, cancellationToken);
                        if (opened.Error is not null)
                        {
                            return opened.Error;
                        }

                        payment = opened.Payment;
                    }
                }
                else
                {
                    if (intent.Purchases is { Count: > 0 })
                    {
                        await LockAsync(conn, tx, $"app_prepaid:{userId}:{farm.Id}", cancellationToken);
                        var openId = await ReusePrepaidAsync(
                            conn, tx, userId, person, farm, address, intent, basket, intent.Purchases, razorpay, dataSource, secrets, cancellationToken);
                        if (openId is { } reused)
                        {
                            orderId = reused;
                            var reusedOrder = await LoadPlacedAsync(conn, tx, userId, reused, null, farm.Id, cancellationToken)
                                ?? throw new InvalidOperationException("The open checkout could not be read back.");
                            if (IsPayable(basket) && intent.Method == "online")
                            {
                                await LockAsync(conn, tx, $"app_pay:{reused}", cancellationToken);
                                var opened = await EnsurePaymentAsync(
                                    conn, tx, reusedOrder, person, null, http, configuration, dataSource, secrets, razorpay, stripe, userId, cancellationToken);
                                if (opened.Error is not null)
                                {
                                    return opened.Error;
                                }

                                payment = opened.Payment;
                            }

                            await tx.CommitAsync(cancellationToken);
                            return Results.Ok(ToResponse(reusedOrder, payment));
                        }
                    }

                    await LockAsync(conn, tx, $"app_customer:{userId}:{farm.Id}", cancellationToken);
                    if (basket.Coupon is { } wanted
                        && await StorefrontCouponPricing.HoldLimitedAsync(
                            conn, tx, farm.Id, userId, wanted, replacesUnpaid: keepsItems, cancellationToken) is { } usedUp)
                    {
                        return usedUp;
                    }

                    var customerId = await EnsureCustomerAsync(conn, tx, userId, person, farm, address, cancellationToken);
                    orderId = Guid.NewGuid();
                    await InsertOrderAsync(conn, tx, orderId, customerId, userId, person, farm, address, intent, basket, clientRequestId, cancellationToken);
                    await InsertLinesAsync(conn, tx, orderId, farm.Id, userId, basket, cancellationToken);
                    if (basket.Coupon is { } applied)
                    {
                        await StorefrontCouponPricing.InsertRedemptionAsync(
                            conn, tx, farm.Id, orderId, userId, applied, cancellationToken);
                    }

                    if (intent.Purchases is { Count: > 0 } cards)
                    {
                        foreach (var card in cards)
                        {
                            await InsertPurchaseAsync(conn, tx, orderId, customerId, userId, farm.Id, intent, card, cancellationToken);
                        }
                    }

                    if (keepsItems
                        && await KeepItemsAsync(conn, tx, userId, farm.Id, orderId, cancellationToken) is { } notEnough)
                    {
                        return Conflict(notEnough);
                    }

                    if (!IsPayable(basket))
                    {
                        await PromotePaidPurchaseAsync(conn, tx, farm.Id, orderId, cancellationToken);
                    }
                    else if (!keepsItems && intent.Method == "online")
                    {
                        await LockAsync(conn, tx, $"app_pay:{orderId}", cancellationToken);
                        var fresh = await LoadPlacedAsync(conn, tx, userId, orderId, null, farm.Id, cancellationToken)
                            ?? throw new InvalidOperationException("The order that was just placed could not be read back.");
                        var opened = await EnsurePaymentAsync(
                            conn, tx, fresh, person, null, http, configuration, dataSource, secrets, razorpay, stripe, userId, cancellationToken);
                        if (opened.Error is not null)
                        {
                            return opened.Error;
                        }

                        payment = opened.Payment;
                    }

                    created = true;
                }

                await tx.CommitAsync(cancellationToken);
            }
            catch (PostgresException exception) when (exception is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_sales_orders_client_request" })
            {
                replay = true;
            }
        }

        if (replay)
        {
            return await FinishReplayAsync(
                conn, userId, person, farm, intent, clientRequestId, http, configuration, dataSource, secrets, razorpay, stripe, cancellationToken);
        }

        if (keepsItems && IsPayable(basket) && intent.Method == "online")
        {
            var opened = false;
            try
            {
                (var error, payment) = await OpenPaymentAsync(
                    conn, userId, person, farm.Id, orderId, http, configuration, dataSource, secrets, razorpay, stripe, cancellationToken);
                if (error is not null)
                {
                    return error;
                }

                opened = true;
            }
            finally
            {
                if (created && !opened)
                {
                    // Nobody can pay for it, so it goes away as if it was never placed.
                    await DropUnplacedAsync(conn, farm.Id, orderId);
                }
            }
        }

        var placed = await LoadPlacedAsync(conn, null, userId, orderId, null, farm.Id, cancellationToken)
            ?? throw new InvalidOperationException("The placed order could not be read back.");
        var body = ToResponse(placed, payment);
        if (!created)
        {
            return Results.Ok(body);
        }

        realtime.Publish(farm.Id, "order.created", new { orderId, facilityId = farm.FacilityId, source = intent.Scope });
        return Results.Created($"/api/v1/app/orders/{orderId}", body);
    }

    private static async Task<IResult> FinishReplayAsync(
        NpgsqlConnection conn,
        Guid userId,
        Person person,
        FarmContext farm,
        CheckoutIntent intent,
        Guid clientRequestId,
        HttpContext http,
        IConfiguration configuration,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        IRazorpayClient razorpay,
        IStripeClient stripe,
        CancellationToken cancellationToken)
    {
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await LockAsync(conn, tx, $"app_checkout:{userId}:{clientRequestId}", cancellationToken);
        if (await LoadPlacedAsync(conn, tx, userId, null, clientRequestId, farm.Id, cancellationToken) is not { } placed)
        {
            return Conflict("That checkout did not finish. Try again.");
        }

        if (!Matches(placed, intent))
        {
            return Mismatch();
        }

        if (placed.Status == "cancelled")
        {
            return Conflict(placed.NotPaidInTime ? NotPaidInTimeMessage : "This order is cancelled, so there is nothing to pay.");
        }

        CheckoutPaymentResponse? payment = null;
        if (placed.Total >= 1m
            && intent.Method == "online"
            && placed.PaymentStatus is "pending" or "partially_paid")
        {
            await LockAsync(conn, tx, $"app_pay:{placed.Id}", cancellationToken);
            var opened = await EnsurePaymentAsync(
                conn, tx, placed, person, null, http, configuration, dataSource, secrets, razorpay, stripe, userId, cancellationToken);
            if (opened.Error is not null)
            {
                return opened.Error;
            }

            payment = opened.Payment;
        }

        await tx.CommitAsync(cancellationToken);
        return Results.Ok(ToResponse(placed, payment));
    }

    private static bool IsPayable(PricedBasket basket) => basket.Total >= 1m;

    /// <summary>Starts, or picks up again, the online payment of a saved order. Paid orders have nothing to open.</summary>
    private static async Task<(IResult? Error, CheckoutPaymentResponse? Payment)> OpenPaymentAsync(
        NpgsqlConnection conn,
        Guid userId,
        Person person,
        Guid organizationId,
        Guid orderId,
        HttpContext http,
        IConfiguration configuration,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        IRazorpayClient razorpay,
        IStripeClient stripe,
        CancellationToken cancellationToken)
    {
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await LockAsync(conn, tx, $"app_pay:{orderId}", cancellationToken);
        var placed = await LoadPlacedAsync(conn, tx, userId, orderId, null, organizationId, cancellationToken)
            ?? throw new InvalidOperationException("The placed order could not be read back.");
        if (placed.PaymentStatus is not ("pending" or "partially_paid"))
        {
            return (null, null);
        }

        if (placed.Status == "cancelled")
        {
            return (Conflict(placed.NotPaidInTime ? NotPaidInTimeMessage : "This order is cancelled, so there is nothing to pay."), null);
        }

        var opened = await EnsurePaymentAsync(
            conn, tx, placed, person, null, http, configuration, dataSource, secrets, razorpay, stripe, userId, cancellationToken);
        if (opened.Error is null)
        {
            await tx.CommitAsync(cancellationToken);
        }

        return opened;
    }

    /// <summary>
    /// What each counted size has left, plus what this shopper's own unpaid order keeps. That order is
    /// replaced when they check out again, so it never stands in their way. Needs @org_id and @user_id.
    /// </summary>
    private const string LeftToSellSql = """
        select n.product_id, n.to_sell + coalesce((
                   select sum(l.quantity_allocated)
                   from public.sales_orders so
                   join public.sales_order_lines l on l.sales_order_id = so.id and l.organization_id = so.organization_id
                   where so.organization_id = @org_id and so.consumer_user_id = @user_id
                     and so.status = 'draft' and so.pay_by is not null and so.payment_status = 'pending'
                     and l.product_id = n.product_id), 0) as left_to_sell
        from private.stock_numbers(@org_id) n
        """;

    private static async Task<string?> NotEnoughAsync(
        NpgsqlConnection conn, Guid organizationId, Guid userId, List<AppLineRequest> lines, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select p.name, stock.left_to_sell::int
            from (select product_id, sum(quantity) as wanted
                  from unnest(@ids, @quantities) as w(product_id, quantity) group by product_id) wanted
            join ({LeftToSellSql}) stock on stock.product_id = wanted.product_id
            join public.products p on p.id = wanted.product_id and p.organization_id = @org_id
            where stock.left_to_sell < wanted.wanted
            order by p.name
            """, conn);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("user_id", userId);
        cmd.Parameters.AddWithValue("ids", lines.Select(l => l.ProductId).ToArray());
        cmd.Parameters.AddWithValue("quantities", lines.Select(l => l.Quantity).ToArray());
        return await ReadNotEnoughAsync(cmd, cancellationToken);
    }

    /// <summary>
    /// Keeps everything a new basket needs, or returns what there isn't enough of. An earlier order
    /// this shopper never paid for is replaced by this one, so its items count as theirs.
    /// </summary>
    private static async Task<string?> KeepItemsAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid userId, Guid organizationId, Guid orderId, CancellationToken cancellationToken)
    {
        // Orders first and then their sizes, all at once: the order every other change takes its locks in.
        await using (var replace = EndpointHelpers.Sql(conn, tx, """
            with earlier as materialized (
                select id from public.sales_orders
                where organization_id = @org_id and consumer_user_id = @user_id and id <> @order_id
                  and status = 'draft' and pay_by is not null and payment_status = 'pending'
                order by id
                for update),
            locked as materialized (
                select private.lock_order_stock((select array_agg(id) from earlier) || @order_id)
                where exists (select 1 from earlier))
            update public.sales_orders so
            set status = 'cancelled', fulfillment_status = 'cancelled', unpaid_cancelled_at = now()
            from earlier, (select count(*) from locked) as after_locks
            where so.id = earlier.id
            """))
        {
            replace.Parameters.AddWithValue("org_id", organizationId);
            replace.Parameters.AddWithValue("user_id", userId);
            replace.Parameters.AddWithValue("order_id", orderId);
            await replace.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var keep = EndpointHelpers.Sql(conn, tx, """
            select product_name, left_to_sell from private.keep_checkout_stock(@order_id)
            """);
        keep.Parameters.AddWithValue("order_id", orderId);
        return await ReadNotEnoughAsync(keep, cancellationToken);
    }

    /// <summary>Reads rows of name and how many are left. Null when there are none.</summary>
    private static async Task<string?> ReadNotEnoughAsync(NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        var messages = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0).Trim();
            messages.Add(reader.GetInt32(1) switch
            {
                <= 0 => $"{name} is sold out.",
                1 => $"Only 1 of {name} is left.",
                var left => $"Only {left} of {name} are left.",
            });
        }

        return messages.Count == 0 ? null : string.Join(" ", messages);
    }

    /// <summary>Lets the shopper's app use the same checkout again, for a new order.</summary>
    private static async Task ForgetRequestAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var forget = EndpointHelpers.Sql(conn, tx, """
            update public.sales_orders set client_request_id = null where id = @id and organization_id = @org_id
            """);
        forget.Parameters.AddWithValue("id", orderId);
        forget.Parameters.AddWithValue("org_id", organizationId);
        await forget.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Cancelling first puts the items back on sale. Not tied to the request, so it finishes even if the shopper
    /// left. An order that another tap opened a payment for stays, because it can still be paid.
    /// </summary>
    private static async Task DropUnplacedAsync(NpgsqlConnection conn, Guid organizationId, Guid orderId)
    {
        await using var tx = await conn.BeginTransactionAsync(CancellationToken.None);
        await LockAsync(conn, tx, $"app_pay:{orderId}", CancellationToken.None);
        await using (var cancel = EndpointHelpers.Sql(conn, tx, """
            update public.sales_orders so set status = 'cancelled'
            where so.id = @id and so.organization_id = @org_id and so.status = 'draft' and so.payment_status = 'pending'
              and not exists (select 1 from public.payment_links pl where pl.sales_order_id = so.id)
            """))
        {
            cancel.Parameters.AddWithValue("id", orderId);
            cancel.Parameters.AddWithValue("org_id", organizationId);
            if (await cancel.ExecuteNonQueryAsync(CancellationToken.None) == 0)
            {
                return;
            }
        }

        // Saving it counted it as one of the shopper's orders in the brand's own app.
        await using (var delete = EndpointHelpers.Sql(conn, tx, """
            with dropped as (
                delete from public.sales_orders where id = @id and organization_id = @org_id
                returning id, consumer_user_id, app_scope)
            update public.app_accounts a
            set orders_count = greatest(a.orders_count - 1, 0),
                first_order_at = (
                    select min(so.created_at) from public.sales_orders so
                    where so.consumer_user_id = a.user_id and so.app_scope = 'branded' and so.organization_id = @org_id
                      and so.id <> @id)
            from dropped
            where dropped.app_scope = 'branded' and a.user_id = dropped.consumer_user_id
              and a.app_id = 'branded:' || @org_id::text
            """))
        {
            delete.Parameters.AddWithValue("id", orderId);
            delete.Parameters.AddWithValue("org_id", organizationId);
            await delete.ExecuteNonQueryAsync(CancellationToken.None);
        }

        await tx.CommitAsync(CancellationToken.None);
    }

    private static async Task<(IResult? Error, CheckoutPaymentResponse? Payment)> EnsurePaymentAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        PlacedOrder order,
        Person person,
        string? requested,
        HttpContext http,
        IConfiguration configuration,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        IRazorpayClient razorpay,
        IStripeClient stripe,
        Guid userId,
        CancellationToken cancellationToken)
    {
        decimal due;
        await using (var dueCmd = EndpointHelpers.Sql(conn, tx, $"""
            select so.total_amount - {OrderPayments.PaidSql("so")}
            from public.sales_orders so
            where so.id = @id and so.organization_id = @org_id
            """))
        {
            dueCmd.Parameters.AddWithValue("id", order.Id);
            dueCmd.Parameters.AddWithValue("org_id", order.OrganizationId);
            due = (decimal)(await dueCmd.ExecuteScalarAsync(cancellationToken))!;
        }

        if (due < 1m)
        {
            return (Conflict("This order is already paid."), null);
        }

        var razorpayKeys = requested is null or GatewayPayments.Razorpay
            ? await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, order.OrganizationId, cancellationToken)
            : null;
        var stripeKeys = razorpayKeys is null && requested is null or GatewayPayments.Stripe
            ? await StripeEndpoints.CredentialsAsync(dataSource, secrets, order.OrganizationId, cancellationToken)
            : null;
        if (razorpayKeys is null && stripeKeys is null)
        {
            return (Conflict(requested is null
                ? "This farm does not take payments in the app yet."
                : $"This farm does not take {GatewayPayments.DisplayName(requested)} payments."), null);
        }

        var provider = razorpayKeys is not null ? GatewayPayments.Razorpay : GatewayPayments.Stripe;
        var link = await FindOpenCheckoutAsync(conn, tx, order.OrganizationId, order.Id, provider, due, cancellationToken);
        var farmName = await FarmNameAsync(conn, tx, order.OrganizationId, cancellationToken);
        var receipt = order.Id.ToString("N");
        var metadata = new Dictionary<string, string>
        {
            ["order_id"] = order.Id.ToString(),
            ["order_number"] = order.Number,
            ["source"] = order.AppScope,
        };

        if (razorpayKeys is { } keys)
        {
            if (link is null)
            {
                RazorpayOrder created;
                try
                {
                    created = await razorpay.CreateOrderAsync(
                        keys.Credentials, due, order.Currency, receipt, metadata, cancellationToken, capture: "automatic");
                }
                catch (RazorpayApiException exception)
                {
                    return (PaymentLinkEndpoints.GatewayError(GatewayPayments.Razorpay, exception.Message), null);
                }

                link = await GatewayPayments.InsertAsync(
                    conn, tx, order.OrganizationId, order.Id, keys.Connection.Id, GatewayPayments.Razorpay, GatewayPayments.CheckoutKind,
                    created.Id, null, due, order.Currency, null, userId,
                    GatewayMode.IsLiveKeyId(keys.Connection.KeyId), cancellationToken);
            }

            return (null, new CheckoutPaymentResponse(
                GatewayPayments.Razorpay,
                link.Amount,
                RazorpayAmounts.ToMinor(link.Amount),
                link.Currency,
                farmName,
                $"Order {order.Number.ToUpperInvariant()}",
                person.Name,
                person.Email,
                person.Phone,
                KeyId: keys.Connection.KeyId,
                RazorpayOrderId: link.ExternalId));
        }

        var stripeAccount = stripeKeys!.Value;
        if (link is null)
        {
            var (success, cancel) = StripeEndpoints.ReturnUrls(http, configuration, app: order.AppScope == "shiso" ? "shiso" : null);
            StripeCheckoutSession created;
            try
            {
                created = await stripe.CreateCheckoutSessionAsync(stripeAccount.Credentials, new StripeCheckoutRequest(
                    due,
                    order.Currency,
                    $"{farmName}: order {order.Number.ToUpperInvariant()}",
                    receipt,
                    person.Email,
                    success,
                    cancel,
                    DateTimeOffset.UtcNow.Add(StripeCheckoutLifetime),
                    metadata), cancellationToken);
            }
            catch (StripeApiException exception)
            {
                return (PaymentLinkEndpoints.GatewayError(GatewayPayments.Stripe, exception.Message), null);
            }

            link = await GatewayPayments.InsertAsync(
                conn, tx, order.OrganizationId, order.Id, stripeAccount.Connection.Id, GatewayPayments.Stripe, GatewayPayments.CheckoutKind,
                created.Id, created.Url, due, order.Currency, created.ExpiresAt, userId,
                GatewayMode.IsLiveStripeSecret(stripeAccount.Credentials.SecretKey), cancellationToken);
        }

        return (null, new CheckoutPaymentResponse(
            GatewayPayments.Stripe,
            link.Amount,
            StripeAmounts.ToMinor(link.Amount, link.Currency),
            link.Currency,
            farmName,
            $"Order {order.Number.ToUpperInvariant()}",
            person.Name,
            person.Email,
            person.Phone,
            SessionId: link.ExternalId,
            CheckoutUrl: link.ShortUrl));
    }

    private static async Task<GatewayPayments.LinkRow?> FindOpenCheckoutAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid orderId, string provider, decimal amount, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, $"""
            select {GatewayPayments.LinkColumns}
            from public.payment_links
            where sales_order_id = @order_id and organization_id = @org_id and kind = 'checkout' and provider = @provider
              and status = 'created' and amount = @amount and created_at > now() - interval '1 day'
              and (expires_at is null or expires_at > now() + interval '15 minutes')
            order by created_at desc
            limit 1
            """);
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("org_id", orgId);
        cmd.Parameters.AddWithValue("provider", provider);
        cmd.Parameters.AddWithValue("amount", amount);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? GatewayPayments.ReadLink(reader) : null;
    }

    private static async Task InsertOrderAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orderId,
        Guid customerId,
        Guid userId,
        Person person,
        FarmContext farm,
        SavedAddress address,
        CheckoutIntent intent,
        PricedBasket basket,
        Guid clientRequestId,
        CancellationToken cancellationToken)
    {
        var prefix = intent.Scope == "shiso" ? OrderNumbers.Shiso : OrderNumbers.Branded;
        var notes = CheckoutNote(intent.Scope, intent.Method, intent.AddressId, intent.Kind, intent.CouponCode);
        for (var attempt = 1; ; attempt++)
        {
            await tx.SaveAsync("order_number", cancellationToken);
            try
            {
                var free = !IsPayable(basket);
                await using var insert = EndpointHelpers.Sql(conn, tx, """
                    insert into public.sales_orders (
                        id, organization_id, facility_id, customer_id, order_number, status, payment_status,
                        order_date, target_delivery_date, currency,
                        subtotal_amount, discount_amount, tax_amount, total_amount,
                        delivery_recipient_name, delivery_phone, delivery_email,
                        delivery_address_line1, delivery_address_line2, delivery_city, delivery_postal_code, delivery_country,
                        delivery_instructions, delivery_latitude, delivery_longitude,
                        consumer_user_id, app_scope, client_request_id, internal_notes, updated_by_user_id, channel, payment_method, pay_by)
                    values (
                        @id, @org_id, @facility_id, @customer_id, @order_number,
                        @status::public.sales_order_status, @payment_status::public.order_payment_status,
                        @today, @delivery_date, @currency,
                        @subtotal, @discount, @tax, @total,
                        @recipient, @phone, @email,
                        @line1, @line2, @city, @postal, 'IN',
                        @instructions, @lat, @lng,
                        @user_id, @scope, @request_id, @notes, @user_id, @channel, @method,
                        case when @keeps_items and 'farm' not in (select private.organization_module_codes(@org_id))
                             then now() + interval '15 minutes' end)
                    """);
                insert.Parameters.AddWithValue("id", orderId);
                insert.Parameters.AddWithValue(
                    "keeps_items", !free && intent.Method == "online" && intent.Purchases is not { Count: > 0 });
                insert.Parameters.AddWithValue(
                    "status",
                    free || intent.Method != "online" ? "confirmed" : "draft");
                insert.Parameters.AddWithValue("payment_status", free ? "paid" : "pending");
                insert.Parameters.AddWithValue("org_id", farm.Id);
                insert.Parameters.AddWithValue("facility_id", farm.FacilityId!.Value);
                insert.Parameters.AddWithValue("customer_id", customerId);
                insert.Parameters.AddWithValue("order_number", await OrderNumbers.NextAsync(conn, tx, farm.Id, prefix, cancellationToken));
                insert.Parameters.AddWithValue("today", farm.Today);
                insert.Parameters.AddWithValue("delivery_date", intent.DeliveryDate);
                insert.Parameters.AddWithValue("currency", farm.Currency);
                insert.Parameters.AddWithValue("subtotal", basket.Header.Subtotal);
                insert.Parameters.AddWithValue("discount", basket.Header.Discount);
                insert.Parameters.AddWithValue("tax", basket.Header.Tax);
                insert.Parameters.AddWithValue("total", basket.Header.Total);
                insert.Parameters.AddWithValue("recipient", Clip(person.Name, 150));
                insert.Parameters.AddTyped("phone", NpgsqlDbType.Varchar, Clip(person.Phone, 50));
                insert.Parameters.AddTyped("email", NpgsqlDbType.Varchar, person.Email is null ? null : Clip(person.Email, 255));
                insert.Parameters.AddWithValue("line1", Clip(address.Line1, 255));
                insert.Parameters.AddTyped("line2", NpgsqlDbType.Varchar, address.Line2 is null ? null : Clip(address.Line2, 255));
                insert.Parameters.AddWithValue("city", Clip(address.City, 100));
                insert.Parameters.AddWithValue("postal", Clip(address.Pincode, 20));
                insert.Parameters.AddTyped("instructions", NpgsqlDbType.Text, address.Instructions);
                insert.Parameters.AddTyped("lat", NpgsqlDbType.Numeric, address.Latitude);
                insert.Parameters.AddTyped("lng", NpgsqlDbType.Numeric, address.Longitude);
                insert.Parameters.AddWithValue("user_id", userId);
                insert.Parameters.AddWithValue("scope", intent.Scope);
                insert.Parameters.AddWithValue("channel", intent.Scope == "shiso" ? OrderSources.Shiso : OrderSources.App);
                insert.Parameters.AddWithValue("method", intent.Method == "online" ? "online" : "cod");
                insert.Parameters.AddWithValue("request_id", clientRequestId);
                insert.Parameters.AddWithValue("notes", notes);
                await insert.ExecuteNonQueryAsync(cancellationToken);
                return;
            }
            catch (PostgresException exception) when (
                exception is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_sales_orders_org_number" }
                && attempt < MaxOrderNumberAttempts)
            {
                await tx.RollbackAsync("order_number");
            }
        }
    }

    private static async Task InsertLinesAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orderId, Guid orgId, Guid userId, PricedBasket basket, CancellationToken cancellationToken)
    {
        for (var i = 0; i < basket.Lines.Count; i++)
        {
            var line = basket.Lines[i];
            await using var insert = EndpointHelpers.Sql(conn, tx, """
                insert into public.sales_order_lines (
                    organization_id, sales_order_id, product_id, line_kind, line_number, product_name, product_sku,
                    quantity_ordered, quantity_allocated, unit_price, tax_rate_percent, price_includes_tax, discount_percent, notes,
                    updated_by_user_id)
                values (
                    @org_id, @order_id, @product_id, @kind, @line_number, @name, @sku,
                    @quantity, @allocated, @price, @tax, @tax_inside, @discount, @notes, @user_id)
                """);
            insert.Parameters.AddWithValue("org_id", orgId);
            insert.Parameters.AddWithValue("order_id", orderId);
            insert.Parameters.AddTyped("product_id", NpgsqlDbType.Uuid, line.ProductId);
            insert.Parameters.AddWithValue("kind", line.Kind);
            insert.Parameters.AddWithValue("line_number", (short)(i + 1));
            insert.Parameters.AddWithValue("name", Clip(line.Name, 150));
            insert.Parameters.AddWithValue("sku", Clip(line.Sku, 50));
            insert.Parameters.AddWithValue("quantity", line.Quantity);
            insert.Parameters.AddWithValue("allocated", line.Kind == SalesOrderLineKinds.DeliveryFee ? 1 : 0);
            insert.Parameters.AddWithValue("price", line.Amounts.UnitPrice);
            insert.Parameters.AddWithValue("tax", line.Amounts.TaxRatePercent);
            insert.Parameters.AddWithValue("tax_inside", line.Amounts.PriceIncludesTax);
            insert.Parameters.AddWithValue("discount", line.Amounts.DiscountPercent);
            insert.Parameters.AddTyped("notes", NpgsqlDbType.Text, line.Note);
            insert.Parameters.AddWithValue("user_id", userId);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task InsertPurchaseAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orderId,
        Guid customerId,
        Guid userId,
        Guid orgId,
        CheckoutIntent intent,
        PurchaseDraft card,
        CancellationToken cancellationToken)
    {
        if (card.Branded)
        {
            return;
        }

        await using var insert = EndpointHelpers.Sql(conn, tx, """
            insert into public.customer_subscription_purchases (
                organization_id, variant_id, customer_id, consumer_user_id, app_scope,
                sales_order_id, address_id, status, boxes_total, boxes_done, box_size_grams,
                delivery_weekday, varieties, paid_amount)
            values (
                @org_id, @variant_id, @customer_id, @user_id, @scope,
                @order_id, @address_id, 'awaiting_payment', @boxes, 0, @grams,
                @weekday, @varieties, @amount)
            """);
        insert.Parameters.AddWithValue("org_id", orgId);
        insert.Parameters.AddWithValue("variant_id", card.VariantId);
        insert.Parameters.AddWithValue("customer_id", customerId);
        insert.Parameters.AddWithValue("user_id", userId);
        insert.Parameters.AddWithValue("scope", intent.Scope);
        insert.Parameters.AddWithValue("order_id", orderId);
        insert.Parameters.AddWithValue("address_id", intent.AddressId);
        insert.Parameters.AddWithValue("boxes", card.Boxes);
        insert.Parameters.AddWithValue("grams", card.BoxGrams);
        insert.Parameters.AddTyped("weekday", NpgsqlDbType.Smallint, card.Weekday);
        insert.Parameters.AddTyped("varieties", NpgsqlDbType.Array | NpgsqlDbType.Text, card.Varieties);
        insert.Parameters.AddWithValue("amount", card.CardAmount);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<Guid> EnsureCustomerAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid userId, Person person, FarmContext farm, SavedAddress address, CancellationToken cancellationToken)
    {
        await using (var existing = EndpointHelpers.Sql(conn, tx, """
            select customer_id from public.app_customer_farm_links
            where user_id = @user_id and organization_id = @org_id
            """))
        {
            existing.Parameters.AddWithValue("user_id", userId);
            existing.Parameters.AddWithValue("org_id", farm.Id);
            if (await existing.ExecuteScalarAsync(cancellationToken) is Guid linked)
            {
                return linked;
            }
        }

        Guid? matched = null;
        await using (var byPhone = EndpointHelpers.Sql(conn, tx, $"""
            select c.id
            from public.customers c
            where c.organization_id = @org_id
              and c.is_active
              and c.phone is not null
              and length(regexp_replace(c.phone, '\D', '', 'g')) >= 10
              and right(regexp_replace(c.phone, '\D', '', 'g'), 10) = right(@phone, 10)
              and not exists (
                  select 1 from public.app_customer_farm_links l
                  where l.organization_id = c.organization_id and l.customer_id = c.id)
              and {PhoneNotVerifiedElsewhere}
            order by c.created_at, c.id
            limit 1
            for update of c
            """))
        {
            byPhone.Parameters.AddWithValue("org_id", farm.Id);
            byPhone.Parameters.AddWithValue("phone", person.Phone);
            byPhone.Parameters.AddWithValue("user_id", userId);
            if (await byPhone.ExecuteScalarAsync(cancellationToken) is Guid found)
            {
                matched = found;
            }
        }

        var customerId = matched ?? Guid.NewGuid();
        if (matched is null)
        {
            await using (var bypass = EndpointHelpers.Sql(conn, tx, "select set_config('app.bypass_plan_limits', 'on', true)"))
            {
                await bypass.ExecuteScalarAsync(cancellationToken);
            }

            await using var insert = EndpointHelpers.Sql(conn, tx, """
                insert into public.customers (
                    id, organization_id, name, customer_type, contact_name, email, phone, currency,
                    delivery_address_line1, delivery_address_line2, delivery_city, delivery_postal_code, delivery_country,
                    delivery_instructions)
                values (
                    @id, @org_id, @name, 'direct_consumer'::public.customer_type, @contact, @email, @phone, @currency,
                    @line1, @line2, @city, @postal, 'IN', @instructions)
                """);
            insert.Parameters.AddWithValue("id", customerId);
            insert.Parameters.AddWithValue("org_id", farm.Id);
            insert.Parameters.AddWithValue("name", Clip(person.Name, 150));
            insert.Parameters.AddWithValue("contact", Clip(person.Name, 100));
            insert.Parameters.AddTyped("email", NpgsqlDbType.Varchar, person.Email is null ? null : Clip(person.Email, 255));
            insert.Parameters.AddWithValue("phone", Clip(person.Phone, 50));
            insert.Parameters.AddWithValue("currency", farm.Currency);
            insert.Parameters.AddWithValue("line1", Clip(address.Line1, 255));
            insert.Parameters.AddTyped("line2", NpgsqlDbType.Varchar, address.Line2 is null ? null : Clip(address.Line2, 255));
            insert.Parameters.AddWithValue("city", Clip(address.City, 100));
            insert.Parameters.AddWithValue("postal", Clip(address.Pincode, 20));
            insert.Parameters.AddTyped("instructions", NpgsqlDbType.Text, address.Instructions);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var link = EndpointHelpers.Sql(conn, tx, """
            insert into public.app_customer_farm_links (user_id, organization_id, customer_id)
            values (@user_id, @org_id, @customer_id)
            """);
        link.Parameters.AddWithValue("user_id", userId);
        link.Parameters.AddWithValue("org_id", farm.Id);
        link.Parameters.AddWithValue("customer_id", customerId);
        await link.ExecuteNonQueryAsync(cancellationToken);
        return customerId;
    }

    private static async Task<PlacedOrder?> LoadPlacedAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid userId,
        Guid? orderId,
        Guid? requestId,
        Guid? organizationId,
        CancellationToken cancellationToken)
    {
        PlacedOrder? placed = null;
        await using (var cmd = new NpgsqlCommand($"""
            select so.id, so.organization_id, so.order_number, so.status::text, so.payment_status::text, btrim(so.currency),
                   so.target_delivery_date, so.total_amount, so.internal_notes, so.app_scope,
                   coalesce((select sum(case when l.price_includes_tax then l.line_total else l.line_subtotal end) from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id and l.line_kind = 'product'), 0),
                   coalesce((select sum(l.line_tax) from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id and not l.price_includes_tax), 0),
                   coalesce((select sum(l.line_total) from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id and l.line_kind = 'delivery_fee'), 0),
                   coalesce((select sum(l.line_tax) from public.sales_order_lines l
                             where l.sales_order_id = so.id and l.organization_id = so.organization_id and l.price_includes_tax), 0),
                   so.unpaid_cancelled_at is not null
            from public.sales_orders so
            where so.consumer_user_id = @user_id
              and (@org_id::uuid is null or so.organization_id = @org_id)
              and ((@order_id::uuid is not null and so.id = @order_id)
                   or (@request_id::uuid is not null and so.client_request_id = @request_id))
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("user_id", userId);
            cmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
            cmd.Parameters.AddTyped("order_id", NpgsqlDbType.Uuid, orderId);
            cmd.Parameters.AddTyped("request_id", NpgsqlDbType.Uuid, requestId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            TryParseNote(
                reader.IsDBNull(8) ? null : reader.GetString(8),
                out var method,
                out var addressId,
                out var kind,
                out var scope,
                out var couponCode);
            placed = new PlacedOrder(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetFieldValue<DateOnly>(6),
                reader.GetDecimal(10),
                reader.GetDecimal(11),
                reader.GetDecimal(12),
                reader.GetDecimal(7),
                method,
                addressId,
                kind,
                scope,
                reader.GetString(9),
                null,
                null,
                [],
                [],
                [],
                couponCode,
                Discount: 0m,
                TaxIncluded: reader.GetDecimal(13),
                NotPaidInTime: reader.GetBoolean(14));
        }

        var lines = new List<(Guid? ProductId, int Quantity)>();
        await using (var cmd = new NpgsqlCommand("""
            select product_id, quantity_ordered
            from public.sales_order_lines
            where sales_order_id = @id and organization_id = @org_id and line_kind = 'product'
            order by line_number
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("id", placed.Id);
            cmd.Parameters.AddWithValue("org_id", placed.OrganizationId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lines.Add((reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.GetInt32(1)));
            }
        }

        Guid? variantId = null;
        short? weekday = null;
        var varieties = Array.Empty<string>();
        var planIds = new List<Guid>();
        var confirmations = new List<AppSubscriptionConfirmation>();
        if (await PurchaseTableExistsAsync(conn, tx, cancellationToken))
        {
            await using var cmd = new NpgsqlCommand("""
                select variant_id, delivery_weekday, varieties, status, first_delivery_date
                from public.customer_subscription_purchases
                where sales_order_id = @id and organization_id = @org_id
                order by created_at, id
                """, conn, tx);
            cmd.Parameters.AddWithValue("id", placed.Id);
            cmd.Parameters.AddWithValue("org_id", placed.OrganizationId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                planIds.Add(id);
                if (placed.PaymentStatus == "paid")
                {
                    confirmations.Add(new(id, reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetFieldValue<DateOnly>(4)));
                }

                variantId ??= id;
                if (weekday is null && !reader.IsDBNull(1))
                {
                    weekday = reader.GetFieldValue<short>(1);
                }

                if (varieties.Length == 0 && !reader.IsDBNull(2))
                {
                    varieties = reader.GetFieldValue<string[]>(2);
                }
            }
        }

        if (planIds.Count == 0)
        {
            await using var note = new NpgsqlCommand("""
                select notes from public.sales_order_lines
                where sales_order_id = @id and organization_id = @org_id and notes like 'branded-plan:%'
                order by line_number
                """, conn, tx);
            note.Parameters.AddWithValue("id", placed.Id);
            note.Parameters.AddWithValue("org_id", placed.OrganizationId);
            await using var reader = await note.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.IsDBNull(0)
                    || !TryParseBrandedNote(reader.GetString(0), out var planId, out var boxes, out var grams, out var day, out var names))
                {
                    continue;
                }

                planIds.Add(planId);
                variantId ??= planId;
                weekday ??= day;
                if (varieties.Length == 0)
                {
                    varieties = names;
                }

                _ = boxes;
                _ = grams;
            }

            await reader.CloseAsync();
            if (placed.PaymentStatus == "paid" && planIds.Count > 0)
            {
                await using var purchases = new NpgsqlCommand("""
                    select plan_id, status, first_delivery_date
                    from public.branded_subscription_purchases
                    where sales_order_id = @id and organization_id = @org_id
                    order by created_at, id
                    """, conn, tx);
                purchases.Parameters.AddWithValue("id", placed.Id);
                purchases.Parameters.AddWithValue("org_id", placed.OrganizationId);
                await using var rows = await purchases.ExecuteReaderAsync(cancellationToken);
                while (await rows.ReadAsync(cancellationToken))
                {
                    confirmations.Add(new(rows.GetGuid(0), rows.GetString(1),
                        rows.IsDBNull(2) ? null : rows.GetFieldValue<DateOnly>(2)));
                }
            }
        }

        var discount = 0m;
        await using (var discountCmd = new NpgsqlCommand("""
            select discount_amount
            from public.sales_orders
            where id = @id and organization_id = @org_id
            """, conn, tx))
        {
            discountCmd.Parameters.AddWithValue("id", placed.Id);
            discountCmd.Parameters.AddWithValue("org_id", placed.OrganizationId);
            if (await discountCmd.ExecuteScalarAsync(cancellationToken) is decimal amount)
            {
                discount = amount;
            }
        }

        var redemptionCode = await StorefrontCouponPricing.LoadCodeForOrderAsync(
            conn, tx, placed.OrganizationId, placed.Id, cancellationToken);

        return placed with
        {
            VariantId = variantId,
            Weekday = weekday,
            Varieties = varieties,
            PlanIds = planIds,
            SubscriptionConfirmations = confirmations,
            Lines = lines,
            CouponCode = redemptionCode ?? placed.CouponCode,
            Discount = discount,
            // Products before the coupon, the way their prices were written.
            Subtotal = placed.Subtotal + discount,
        };
    }

    private static async Task<(IResult? Error, PricedBasket? Basket, HouseholdDeliveryPricing.Resolution? Resolution)> PriceBasketAsync(
        NpgsqlConnection conn,
        FarmContext farm,
        string scope,
        Guid userId,
        List<AppLineRequest> lines,
        SavedAddress address,
        string? couponCode,
        string? paymentMethod,
        CancellationToken cancellationToken)
    {
        var rows = new Dictionary<Guid, CatalogProduct>();
        await using (var cmd = new NpgsqlCommand("""
            select p.id, p.name, p.sku,
                   private.product_price_on(p.unit_price, p.sale_price, p.sale_starts_on, p.sale_ends_on, @today),
                   p.tax_rate_percent, p.price_includes_tax, p.sold_out, p.is_active,
                   case when @scope = 'shiso' then p.publish_shiso else p.publish_branded end
            from public.products p
            where p.organization_id = @org_id
              and btrim(p.currency) = @currency
              and p.id = any(@ids)
            """, conn))
        {
            cmd.Parameters.AddWithValue("scope", scope);
            cmd.Parameters.AddWithValue("today", farm.Today);
            cmd.Parameters.AddWithValue("org_id", farm.Id);
            cmd.Parameters.AddWithValue("currency", farm.Currency);
            cmd.Parameters.AddWithValue("ids", lines.Select(l => l.ProductId).ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows[reader.GetGuid(0)] = new CatalogProduct(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetDecimal(3),
                    reader.GetDecimal(4),
                    reader.GetBoolean(5),
                    reader.GetBoolean(6),
                    reader.GetBoolean(7),
                    reader.GetBoolean(8));
            }
        }

        var priced = new List<PricedLine>();
        foreach (var line in lines)
        {
            if (!rows.TryGetValue(line.ProductId, out var product) || !product.IsActive || !product.Published)
            {
                return (Conflict("That product is not for sale."), null, null);
            }

            if (product.SoldOut)
            {
                return (Conflict($"{product.Name.Trim()} is sold out."), null, null);
            }

            var amounts = OrderAmounts.Line(line.Quantity, product.PriceToday, product.TaxRatePercent, 0m, product.PriceIncludesTax);
            var sku = string.IsNullOrWhiteSpace(product.Sku) ? "ITEM" : product.Sku.Trim();
            priced.Add(new PricedLine(product.Id, SalesOrderLineKinds.Product, product.Name.Trim(), sku, line.Quantity, amounts, null));
        }

        var profile = await HouseholdDeliveryEndpoints.LoadPricingProfileAsync(
            conn, farm.Id, HouseholdDeliveryPricing.ChannelOneTime, cancellationToken);
        // Free delivery and minimum order compare the prices shoppers see, before the coupon.
        var preCouponSubtotal = priced.Sum(l => l.Amounts.Shown);
        var productGross = priced.Sum(l => l.Amounts.Gross);
        var resolution = HouseholdDeliveryPricing.Resolve(
            profile,
            farm.Origin,
            address.Latitude is { } la ? (double)la : null,
            address.Longitude is { } lo ? (double)lo : null,
            preCouponSubtotal);

        var coupon = await StorefrontCouponPricing.TryApplyAsync(
            conn,
            tx: null,
            farm.Id,
            scope,
            farm.Today,
            userId,
            couponCode,
            productGross,
            paymentMethod,
            cancellationToken,
            replacesUnpaid: true);
        if (coupon.Error is not null)
        {
            return (coupon.Error, null, null);
        }

        if (coupon.Applied is not null && coupon.DiscountPercent > 0m)
        {
            priced = priced.Select(line =>
            {
                var amounts = OrderAmounts.Line(
                    line.Quantity, line.Amounts.UnitPrice, line.Amounts.TaxRatePercent, coupon.DiscountPercent, line.Amounts.PriceIncludesTax);
                return line with { Amounts = amounts };
            }).ToList();
        }

        return (null, WithFee(priced, resolution.AppliedFee, preCouponSubtotal, coupon.Applied), resolution);
    }

    private static async Task InsertBrandedPurchaseIfPaidAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid organizationId, Guid orderId, CancellationToken cancellationToken)
    {
        await using (var legacy = new NpgsqlCommand("""
            select 1
            from public.branded_subscription_purchases
            where sales_order_id = @order_id
              and organization_id = @org_id
              and sales_order_line_id is null
            limit 1
            """, conn, tx))
        {
            legacy.Parameters.AddWithValue("order_id", orderId);
            legacy.Parameters.AddWithValue("org_id", organizationId);
            if (await legacy.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return;
            }
        }

        var rows = new List<(Guid LineId, string Note, decimal LineTotal)>();
        Guid? customerId = null;
        Guid? userId = null;
        var cancelled = false;
        await using (var read = new NpgsqlCommand("""
            select so.customer_id, so.consumer_user_id, so.status = 'cancelled',
                   l.id, l.notes, l.line_total
            from public.sales_orders so
            join public.sales_order_lines l
              on l.sales_order_id = so.id and l.organization_id = so.organization_id and l.notes like 'branded-plan:%'
            where so.id = @order_id and so.organization_id = @org_id and so.payment_status = 'paid'
            order by l.line_number
            """, conn, tx))
        {
            read.Parameters.AddWithValue("order_id", orderId);
            read.Parameters.AddWithValue("org_id", organizationId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                customerId = reader.GetGuid(0);
                userId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
                cancelled = reader.GetBoolean(2);
                rows.Add((reader.GetGuid(3), reader.GetString(4), reader.GetDecimal(5)));
            }
        }

        if (cancelled || customerId is null || rows.Count == 0)
        {
            return;
        }

        var settings = await PrepaidPurchaseActivation.LoadAsync(
            conn, tx, organizationId, cancellationToken);

        foreach (var (lineId, note, lineTotal) in rows)
        {
            if (!TryParseBrandedNote(note, out var planId, out var boxes, out var grams, out var day, out var varieties))
            {
                continue;
            }

            var firstDelivery = PrepaidPurchaseActivation.TryResolveAutoFirstDelivery(
                settings, day, DateOnly.FromDateTime(DateTime.UtcNow));
            var status = firstDelivery is null ? "awaiting_confirmation" : "active";
            await using var insert = new NpgsqlCommand("""
                insert into public.branded_subscription_purchases (
                    organization_id, plan_id, customer_id, consumer_user_id, sales_order_id, sales_order_line_id,
                    status, boxes_total, boxes_done, box_size_grams, delivery_weekday, varieties, paid_amount,
                    first_delivery_date, next_delivery_date, confirmed_at)
                select @org_id, @plan_id, @customer_id, @user_id, @order_id, @line_id,
                       @status, @boxes, 0, @grams, @weekday, @varieties, @amount,
                       @first_date, @first_date,
                       case when @status = 'active' then now() else null end
                where not exists (
                    select 1 from public.branded_subscription_purchases
                    where sales_order_line_id = @line_id and organization_id = @org_id)
                """, conn, tx);
            insert.Parameters.AddWithValue("org_id", organizationId);
            insert.Parameters.AddWithValue("plan_id", planId);
            insert.Parameters.AddWithValue("customer_id", customerId.Value);
            insert.Parameters.AddTyped("user_id", NpgsqlDbType.Uuid, userId);
            insert.Parameters.AddWithValue("order_id", orderId);
            insert.Parameters.AddWithValue("line_id", lineId);
            insert.Parameters.AddWithValue("status", status);
            insert.Parameters.AddWithValue("boxes", boxes);
            insert.Parameters.AddWithValue("grams", grams);
            insert.Parameters.AddTyped("weekday", NpgsqlDbType.Smallint, day);
            insert.Parameters.AddTyped("varieties", NpgsqlDbType.Array | NpgsqlDbType.Text, varieties);
            insert.Parameters.AddWithValue("amount", lineTotal);
            insert.Parameters.AddTyped("first_date", NpgsqlDbType.Date, firstDelivery);
            await insert.ExecuteNonQueryAsync(cancellationToken);
            if (firstDelivery is { } brandedFirstDay)
            {
                await SetPrepaidOrderDeliveryDateAsync(
                    conn, tx, organizationId, orderId, brandedFirstDay, cancellationToken);
            }
        }
    }

    private static async Task<Guid?> ReusePrepaidAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid userId,
        Person person,
        FarmContext farm,
        SavedAddress address,
        CheckoutIntent intent,
        PricedBasket basket,
        IReadOnlyList<PurchaseDraft> cards,
        IRazorpayClient razorpay,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        CancellationToken cancellationToken)
    {
        Guid? openId = null;
        await using (var find = EndpointHelpers.Sql(conn, tx, """
            select so.id
            from public.sales_orders so
            where so.consumer_user_id = @user_id
              and so.organization_id = @org_id
              and so.app_scope = @scope
              and so.status = 'draft'
              and so.payment_status = 'pending'
              and so.internal_notes like '%kind=prepaid%'
            order by so.created_at desc
            limit 1
            """))
        {
            find.Parameters.AddWithValue("user_id", userId);
            find.Parameters.AddWithValue("org_id", farm.Id);
            find.Parameters.AddWithValue("scope", intent.Scope);
            if (await find.ExecuteScalarAsync(cancellationToken) is Guid found)
            {
                openId = found;
            }
        }

        if (openId is not { } id)
        {
            return null;
        }

        var open = await LoadPlacedAsync(conn, tx, userId, id, null, farm.Id, cancellationToken);
        if (open is null)
        {
            return null;
        }

        var expected = cards.Select(card => card.VariantId).ToArray();
        var same =
            open.Total == basket.Header.Total
            && open.PlanIds.SequenceEqual(expected)
            && open.Weekday == cards[0].Weekday
            && open.Varieties.SequenceEqual(cards[0].Varieties)
            && string.Equals(open.CouponCode, intent.CouponCode, StringComparison.OrdinalIgnoreCase);
        var attempted = await PaymentAttemptedAsync(conn, tx, open, razorpay, dataSource, secrets, cancellationToken);
        if (!same)
        {
            if (!attempted)
            {
                await CancelDraftAsync(conn, tx, farm.Id, id, cancellationToken);
            }

            return null;
        }

        if (open.AddressId != intent.AddressId && !attempted)
        {
            await UpdateAddressAsync(conn, tx, id, farm.Id, intent, address, cancellationToken);
        }

        _ = person;
        return id;
    }

    private static async Task<bool> PaymentAttemptedAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        PlacedOrder order,
        IRazorpayClient razorpay,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        CancellationToken cancellationToken)
    {
        string? externalId = null;
        await using (var cmd = EndpointHelpers.Sql(conn, tx, """
            select external_id from public.payment_links
            where sales_order_id = @id and organization_id = @org_id and provider = 'razorpay' and kind = 'checkout'
            order by created_at desc
            limit 1
            """))
        {
            cmd.Parameters.AddWithValue("id", order.Id);
            cmd.Parameters.AddWithValue("org_id", order.OrganizationId);
            externalId = await cmd.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (externalId is null)
        {
            return false;
        }

        if (await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, order.OrganizationId, cancellationToken) is not { } keys)
        {
            return true;
        }

        try
        {
            var remote = await razorpay.GetOrderAsync(keys.Credentials, externalId, cancellationToken);
            return remote.Status != "created";
        }
        catch (RazorpayApiException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether money may still arrive for an earlier basket this shopper didn't finish paying for. A new order
    /// then could make them pay twice. An attempt that failed doesn't count, and one that was only started counts
    /// for as long as they had to pay.
    /// </summary>
    private static async Task<bool> EarlierPaymentOnItsWayAsync(
        NpgsqlConnection conn,
        Guid userId,
        Guid organizationId,
        Guid clientRequestId,
        IRazorpayClient razorpay,
        IStripeClient stripe,
        NpgsqlDataSource dataSource,
        SecretBox secrets,
        CancellationToken cancellationToken)
    {
        var open = new List<(string Provider, string ExternalId)>();
        // Razorpay gives money back after three days if it never became a payment. The same request again
        // reopens its own order, which can only be paid once.
        await using (var find = new NpgsqlCommand("""
            select pl.provider, pl.external_id
            from public.sales_orders so
            join public.payment_links pl on pl.sales_order_id = so.id and pl.organization_id = so.organization_id
            where so.organization_id = @org_id and so.consumer_user_id = @user_id and so.pay_by is not null
              and so.payment_status = 'pending' and so.created_at > now() - interval '3 days'
              and ((so.status = 'draft' and so.client_request_id is distinct from @request_id)
                or (so.status = 'cancelled' and so.unpaid_cancelled_at is not null))
              and pl.kind = 'checkout' and pl.status = 'created'
            order by pl.created_at desc
            limit 5
            """, conn))
        {
            find.Parameters.AddWithValue("org_id", organizationId);
            find.Parameters.AddWithValue("user_id", userId);
            find.Parameters.AddWithValue("request_id", clientRequestId);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                open.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (provider, externalId) in open)
        {
            try
            {
                if (provider == GatewayPayments.Stripe)
                {
                    if (await StripeEndpoints.CredentialsAsync(dataSource, secrets, organizationId, cancellationToken) is { } stripeKeys
                        && (await stripe.GetCheckoutSessionAsync(stripeKeys.Credentials, externalId, cancellationToken)).Status == "complete")
                    {
                        return true;
                    }
                }
                else if (await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, organizationId, cancellationToken) is { } keys)
                {
                    var payments = await razorpay.GetOrderPaymentsAsync(keys.Credentials, externalId, cancellationToken);
                    if (payments.Any(p => p.Status is "authorized" or "captured"
                        || (p.Status == "created" && (p.CreatedAt is not { } at || at > DateTimeOffset.UtcNow.AddMinutes(-15)))))
                    {
                        return true;
                    }
                }
            }
            catch (Exception exception) when (exception is RazorpayApiException or StripeApiException)
            {
                // Better to ask them to wait than to risk taking their money twice.
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// An order that wasn't paid in time gave its coupon back. If the money comes after all, and the coupon was
    /// used again meanwhile, the brand hears about it and decides. The shopper paid the price they were shown.
    /// </summary>
    private static async Task AlertCouponUsedAgainAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid organizationId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var alert = new NpgsqlCommand($"""
            insert into public.system_alerts (organization_id, facility_id, alert_type, severity, title, message, entity_type, entity_id)
            select so.organization_id, so.facility_id, 'coupon_used_again', 'warning', 'Coupon used too often',
                   'Order ' || so.order_number || ' was paid late, and ' || mine.code
                       || ' was used again before that. Send it, or cancel it and refund the shopper.',
                   'order', so.id
            from public.sales_orders so
            join public.storefront_coupon_redemptions mine
              on mine.sales_order_id = so.id and mine.organization_id = so.organization_id
            join public.storefront_coupons c on c.id = mine.coupon_id and c.organization_id = mine.organization_id
            cross join lateral (
                select count(*) as uses, count(*) filter (where r.consumer_user_id = so.consumer_user_id) as theirs
                from public.storefront_coupon_redemptions r
                where r.coupon_id = c.id and r.organization_id = c.organization_id and {StorefrontCouponPricing.UsedSql}
            ) used
            where so.id = @order_id and so.organization_id = @org_id
              and so.status = 'cancelled' and so.unpaid_cancelled_at is not null and so.payment_status = 'paid'
              and (used.uses >= c.max_uses or used.theirs >= c.max_uses_per_user)
            """, conn, tx);
        alert.Parameters.AddWithValue("order_id", orderId);
        alert.Parameters.AddWithValue("org_id", organizationId);
        await alert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task CancelDraftAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid orderId, CancellationToken cancellationToken)
    {
        await using (var order = EndpointHelpers.Sql(conn, tx, """
            update public.sales_orders set status = 'cancelled'
            where id = @id and organization_id = @org_id and status = 'draft'
            """))
        {
            order.Parameters.AddWithValue("id", orderId);
            order.Parameters.AddWithValue("org_id", orgId);
            await order.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var purchase = EndpointHelpers.Sql(conn, tx, """
            update public.customer_subscription_purchases
            set status = 'cancelled', updated_at = now()
            where sales_order_id = @id and organization_id = @org_id and status = 'awaiting_payment'
            """);
        purchase.Parameters.AddWithValue("id", orderId);
        purchase.Parameters.AddWithValue("org_id", orgId);
        await purchase.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateAddressAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orderId,
        Guid orgId,
        CheckoutIntent intent,
        SavedAddress address,
        CancellationToken cancellationToken)
    {
        await using (var order = EndpointHelpers.Sql(conn, tx, """
            update public.sales_orders
            set delivery_address_line1 = @line1,
                delivery_address_line2 = @line2,
                delivery_city = @city,
                delivery_postal_code = @postal,
                delivery_instructions = @instructions,
                delivery_latitude = @lat,
                delivery_longitude = @lng,
                internal_notes = @notes
            where id = @id and organization_id = @org_id and status = 'draft'
            """))
        {
            order.Parameters.AddWithValue("id", orderId);
            order.Parameters.AddWithValue("org_id", orgId);
            order.Parameters.AddWithValue("line1", Clip(address.Line1, 255));
            order.Parameters.AddTyped("line2", NpgsqlDbType.Varchar, address.Line2 is null ? null : Clip(address.Line2, 255));
            order.Parameters.AddWithValue("city", Clip(address.City, 100));
            order.Parameters.AddWithValue("postal", Clip(address.Pincode, 20));
            order.Parameters.AddTyped("instructions", NpgsqlDbType.Text, address.Instructions);
            order.Parameters.AddTyped("lat", NpgsqlDbType.Numeric, address.Latitude);
            order.Parameters.AddTyped("lng", NpgsqlDbType.Numeric, address.Longitude);
            order.Parameters.AddWithValue("notes", CheckoutNote(intent.Scope, intent.Method, intent.AddressId, intent.Kind, intent.CouponCode));
            await order.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var purchase = EndpointHelpers.Sql(conn, tx, """
            update public.customer_subscription_purchases
            set address_id = @address_id, updated_at = now()
            where sales_order_id = @id and organization_id = @org_id and status = 'awaiting_payment'
            """);
        purchase.Parameters.AddWithValue("id", orderId);
        purchase.Parameters.AddWithValue("org_id", orgId);
        purchase.Parameters.AddWithValue("address_id", intent.AddressId);
        await purchase.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string BrandedNote(Guid planId, int boxes, int grams, short? weekday, string[] varieties) =>
        $"branded-plan:{planId:D}|boxes:{boxes}|grams:{grams}|day:{(weekday?.ToString() ?? "x")}|vars:{string.Join('\u001f', varieties)}";

    private static bool TryParseBrandedNote(
        string? note, out Guid planId, out int boxes, out int grams, out short? weekday, out string[] varieties)
    {
        planId = Guid.Empty;
        boxes = 0;
        grams = 0;
        weekday = null;
        varieties = [];
        if (note is null || !note.StartsWith("branded-plan:", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = note.Split('|');
        if (parts.Length < 5 || !Guid.TryParse(parts[0]["branded-plan:".Length..], out planId))
        {
            return false;
        }

        if (!int.TryParse(parts[1]["boxes:".Length..], out boxes) || !int.TryParse(parts[2]["grams:".Length..], out grams))
        {
            return false;
        }

        var day = parts[3]["day:".Length..];
        if (day != "x")
        {
            if (!short.TryParse(day, out var parsed))
            {
                return false;
            }

            weekday = parsed;
        }

        var names = parts[4]["vars:".Length..];
        varieties = names.Length == 0 ? [] : names.Split('\u001f');
        return boxes is >= 1 and <= 520 && grams is >= 1 and <= 5000;
    }

    private static async Task<(IResult? Error, PricedBasket? Basket, PurchaseDraft? Purchase)> LoadBrandedPlanAsync(
        NpgsqlConnection conn,
        FarmContext farm,
        Guid planId,
        int? weekday,
        string[] varieties,
        CancellationToken cancellationToken)
    {
        string? name = null;
        var grams = 0;
        var boxes = 0;
        var price = 0m;
        var visible = false;
        await using (var cmd = new NpgsqlCommand("""
            select name, box_size_grams, delivery_count, price, is_visible
            from public.branded_subscription_plans
            where id = @id and organization_id = @org_id
            """, conn))
        {
            cmd.Parameters.AddWithValue("id", planId);
            cmd.Parameters.AddWithValue("org_id", farm.Id);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return (Conflict("That card is not for sale."), null, null);
            }

            name = reader.GetString(0);
            grams = reader.GetInt32(1);
            boxes = reader.GetInt32(2);
            price = reader.GetDecimal(3);
            visible = reader.GetBoolean(4);
        }

        if (!visible || price < 1m)
        {
            return (Conflict("That card is not for sale."), null, null);
        }

        short? storedWeekday = weekday is >= 0 and <= 6 ? (short)weekday : null;
        var line = new PricedLine(
            null, SalesOrderLineKinds.Product, name.Trim(), "PLAN", 1, OrderAmounts.Line(1, price, 0m, 0m),
            BrandedNote(planId, boxes, grams, storedWeekday, varieties));
        var draft = new PurchaseDraft(planId, boxes, grams, storedWeekday, varieties, price, true);
        return (null, WithFee([line], 0m), draft);
    }

    private static async Task<(IResult? Error, PricedBasket? Basket, PurchaseDraft? Purchase)> LoadCardAsync(
        NpgsqlConnection conn,
        FarmContext farm,
        Guid variantId,
        int? weekday,
        string[] varieties,
        SavedAddress address,
        CancellationToken cancellationToken)
    {
        string? name = null;
        var grams = 0;
        var boxes = 0;
        var price = 0m;
        var active = false;
        var foundVariant = false;
        await using (var cmd = new NpgsqlCommand("""
            select name, box_size_grams, deliveries_total, price_total, is_active
            from public.customer_subscription_variants
            where id = @id and organization_id = @org_id
            """, conn))
        {
            cmd.Parameters.AddWithValue("id", variantId);
            cmd.Parameters.AddWithValue("org_id", farm.Id);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                foundVariant = true;
                name = reader.GetString(0);
                grams = reader.GetInt32(1);
                boxes = reader.GetInt32(2);
                price = reader.GetDecimal(3);
                active = reader.GetBoolean(4);
            }
        }

        if (!foundVariant)
        {
            return await LoadBrandedPlanAsync(conn, farm, variantId, weekday, varieties, cancellationToken);
        }

        if (!active)
        {
            return (Conflict("That card is not for sale."), null, null);
        }

        var mode = "farm_assigns";
        short[] days = [1, 2, 3, 4, 5];
        var feeMode = "included";
        decimal? customFee = null;
        await using (var cmd = new NpgsqlCommand("""
            select delivery_days_mode, delivery_weekdays, delivery_fee_mode, delivery_fee_custom_amount
            from public.customer_subscription_settings
            where organization_id = @org_id
            """, conn))
        {
            cmd.Parameters.AddWithValue("org_id", farm.Id);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                mode = reader.GetString(0);
                days = reader.IsDBNull(1) ? [] : reader.GetFieldValue<short[]>(1);
                feeMode = reader.GetString(2);
                customFee = reader.IsDBNull(3) ? null : reader.GetDecimal(3);
            }
        }

        short? storedWeekday = null;
        if (mode == "customer_picks")
        {
            if (weekday is not int day)
            {
                return (Conflict("Pick a delivery day."), null, null);
            }

            if (days.Length == 0)
            {
                return (Conflict("This farm has not set delivery days."), null, null);
            }

            if (day is < 0 or > 6 || !days.Contains((short)day))
            {
                return (Conflict("That day is not a delivery day."), null, null);
            }

            storedWeekday = (short)day;
        }
        else if (weekday is int day)
        {
            if (day is < 0 or > 6 || (days.Length > 0 && !days.Contains((short)day)))
            {
                return (Conflict("That day is not a delivery day."), null, null);
            }

            storedWeekday = (short)day;
        }

        decimal fee;
        if (feeMode is "custom")
        {
            fee = customFee ?? 0m;
        }
        else if (feeMode is "per_delivery" or "zone_times_deliveries")
        {
            var profile = await HouseholdDeliveryEndpoints.LoadPricingProfileAsync(
                conn, farm.Id, HouseholdDeliveryPricing.ChannelSubscription, cancellationToken);
            var resolution = HouseholdDeliveryPricing.Resolve(
                profile,
                farm.Origin,
                address.Latitude is { } la ? (double)la : null,
                address.Longitude is { } lo ? (double)lo : null,
                productSubtotal: 0m);
            fee = resolution.AppliedFee * boxes;
        }
        else
        {
            fee = 0m;
        }

        var line = new PricedLine(null, SalesOrderLineKinds.Product, name!.Trim(), "CARD", 1, OrderAmounts.Line(1, price, 0m, 0m), null);
        var draft = new PurchaseDraft(variantId, boxes, grams, storedWeekday, varieties, price, false);
        return (null, WithFee([line], fee), draft);
    }

    /// <summary>
    /// One-time baskets only. Prepaid plan purchases ignore the household minimum.
    /// </summary>
    private static IResult? BelowMinimum(FarmContext farm, PricedBasket basket)
    {
        if (farm.MinimumOrderAmount is not { } minimum || minimum <= 0)
        {
            return null;
        }

        if (basket.ProductSubtotalBeforeCoupon >= minimum)
        {
            return null;
        }

        var shortBy = minimum - basket.ProductSubtotalBeforeCoupon;
        return Conflict($"Add {shortBy:0.##} more to reach the minimum order of {minimum:0.##}.");
    }

    private static PricedBasket WithFee(
        IReadOnlyList<PricedLine> lines,
        decimal fee,
        decimal? productSubtotalBeforeCoupon = null,
        StorefrontCouponPricing.AppliedCoupon? coupon = null)
    {
        var all = lines.ToList();
        if (fee > 0)
        {
            all.Add(new PricedLine(null, SalesOrderLineKinds.DeliveryFee, SalesOrderLineKinds.DeliveryFeeName, "", 1, OrderAmounts.DeliveryFee(fee), null));
        }

        var header = OrderAmounts.Header(all.Select(l => l.Amounts));
        var productSubtotal = lines.Sum(l => l.Amounts.Shown);
        var feeTotal = fee > 0 ? all[^1].Amounts.Total : 0m;
        return new PricedBasket(
            productSubtotalBeforeCoupon ?? productSubtotal,
            header.TaxOnTop,
            feeTotal,
            header.Total,
            header,
            all,
            coupon);
    }

    private static async Task<Person?> LoadPersonAsync(
        NpgsqlConnection conn, Guid userId, string scope, Guid organizationId, CancellationToken cancellationToken)
    {
        string? name = null;
        string? phone = null;
        string? email = null;
        await using (var cmd = new NpgsqlCommand("""
            select name, phone, email from public.shiso_customers where user_id = @id
            """, conn))
        {
            cmd.Parameters.AddWithValue("id", userId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            name = reader.GetString(0);
            phone = reader.GetString(1);
            email = reader.IsDBNull(2) ? null : reader.GetString(2);
        }

        await using var account = new NpgsqlCommand("""
            select 1 from public.app_accounts where user_id = @user_id and app_id = @app_id
            """, conn);
        account.Parameters.AddWithValue("user_id", userId);
        account.Parameters.AddWithValue("app_id", scope == "shiso" ? "shiso" : $"branded:{organizationId:D}");
        if (await account.ExecuteScalarAsync(cancellationToken) is null)
        {
            return null;
        }

        return new Person(name!, phone!, email);
    }

    private static async Task<IResult> PersonErrorAsync(
        NpgsqlConnection conn, Guid userId, CancellationToken cancellationToken, string activity = "ordering")
    {
        await using var cmd = new NpgsqlCommand("select 1 from public.shiso_customers where user_id = @id", conn);
        cmd.Parameters.AddWithValue("id", userId);
        if (await cmd.ExecuteScalarAsync(cancellationToken) is null)
        {
            var detail = $"Add your name and mobile before {activity}.";
            return activity == "ordering"
                ? Conflict(detail)
                : Results.Problem(detail, statusCode: StatusCodes.Status409Conflict, title: "Profile required");
        }

        return Results.Problem(
            $"Join this app before {activity}.",
            statusCode: StatusCodes.Status403Forbidden,
            title: "Not in this app");
    }

    private static async Task<FarmContext?> LoadFarmAsync(NpgsqlConnection conn, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select o.name, btrim(o.currency), o.branded_app_status,
                   (now() at time zone coalesce(nullif(o.timezone, ''), 'UTC'))::date,
                   f.id,
                   f.pickup_latitude,
                   f.pickup_longitude,
                   coalesce(s.online_payments_enabled, true),
                   coalesce(s.cod_enabled, true),
                   'farm' in (select private.organization_module_codes(o.id))
            from public.organizations o
            left join lateral (
                select id, pickup_latitude, pickup_longitude
                from public.facilities
                where organization_id = o.id
                order by created_at
                limit 1
            ) f on true
            left join public.branded_app_settings s on s.organization_id = o.id
            where o.id = @id
            """, conn);
        cmd.Parameters.AddWithValue("id", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var name = reader.GetString(0);
        var currency = reader.GetString(1);
        var branded = reader.GetString(2);
        var today = reader.GetFieldValue<DateOnly>(3);
        var facilityId = reader.IsDBNull(4) ? (Guid?)null : reader.GetGuid(4);
        double? originLat = reader.IsDBNull(5) ? null : reader.GetDouble(5);
        double? originLng = reader.IsDBNull(6) ? null : reader.GetDouble(6);
        var online = reader.GetBoolean(7);
        var cod = reader.GetBoolean(8);
        var grows = reader.GetBoolean(9);
        await reader.DisposeAsync();

        var profile = await HouseholdDeliveryEndpoints.LoadPricingProfileAsync(
            conn, organizationId, HouseholdDeliveryPricing.ChannelOneTime, cancellationToken);
        var origin = originLat is { } la && originLng is { } lo
            ? new HouseholdDeliveryPricing.Origin(la, lo)
            : null;

        return new FarmContext(
            organizationId,
            name,
            currency,
            branded,
            today,
            facilityId,
            HouseholdDeliveryPricing.DisplayCharge(profile),
            profile?.FreeDeliveryLimit,
            profile?.MinimumOrderAmount,
            online,
            cod,
            origin,
            grows);
    }

    private static async Task<SavedAddress?> LoadAddressAsync(
        NpgsqlConnection conn, Guid userId, Guid addressId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select line1, line2, city, pincode, instructions, latitude, longitude
            from public.app_customer_addresses
            where id = @id and user_id = @user_id
            """, conn);
        cmd.Parameters.AddWithValue("id", addressId);
        cmd.Parameters.AddWithValue("user_id", userId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new SavedAddress(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetDecimal(5),
            reader.IsDBNull(6) ? null : reader.GetDecimal(6));
    }

    private static async Task<bool> GatewayReadyAsync(
        NpgsqlDataSource dataSource, SecretBox secrets, Guid organizationId, CancellationToken cancellationToken)
    {
        if (await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, organizationId, cancellationToken) is not null)
        {
            return true;
        }

        return await StripeEndpoints.CredentialsAsync(dataSource, secrets, organizationId, cancellationToken) is not null;
    }

    private static async Task<string> FarmNameAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, "select name from public.organizations where id = @id");
        cmd.Parameters.AddWithValue("id", organizationId);
        return (string)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task LockAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string key, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, "select pg_advisory_xact_lock(hashtextextended(@key, 0))");
        cmd.Parameters.AddWithValue("key", key);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static IResult? ValidateBasket(
        string? scope,
        Guid organizationId,
        Guid addressId,
        DateOnly deliveryDate,
        List<AppLineRequest>? lines,
        string? method,
        Guid? clientRequestId,
        bool requirePlace)
    {
        if (NormalizeScope(scope) is null)
        {
            return EndpointHelpers.Invalid("scope", "Scope must be shiso or branded.");
        }

        if (organizationId == Guid.Empty)
        {
            return EndpointHelpers.Invalid("organizationId", "Pick the farm.");
        }

        if (addressId == Guid.Empty)
        {
            return EndpointHelpers.Invalid("addressId", "Choose one of your saved places.");
        }

        if (deliveryDate == default)
        {
            return EndpointHelpers.Invalid("deliveryDate", "Pick a delivery date.");
        }

        if (lines is not { Count: > 0 })
        {
            return EndpointHelpers.Invalid("lines", "Add at least one product.");
        }

        if (lines.Count > MaxLines)
        {
            return EndpointHelpers.Invalid("lines", $"A basket can have at most {MaxLines} products.");
        }

        if (lines.Any(l => l.ProductId == Guid.Empty || l.Quantity is < 1 or > MaxQuantity))
        {
            return EndpointHelpers.Invalid("lines", $"Each product needs a quantity from 1 to {MaxQuantity}.");
        }

        if (lines.Select(l => l.ProductId).Distinct().Count() != lines.Count)
        {
            return EndpointHelpers.Invalid("lines", "Each product can only be in the basket once.");
        }

        if (!requirePlace)
        {
            return null;
        }

        if (NormalizeMethod(method) is null)
        {
            return EndpointHelpers.Invalid("method", "Pay online or pay on delivery.");
        }

        if (clientRequestId is null || clientRequestId == Guid.Empty)
        {
            return EndpointHelpers.Invalid("clientRequestId", "Send an idempotency key for this checkout.");
        }

        return null;
    }

    private static string[]? NormalizeVarieties(List<string>? varieties)
    {
        if (varieties is null || varieties.Count == 0)
        {
            return [];
        }

        var names = varieties.Select(v => v.Trim()).Where(v => v.Length > 0).ToArray();
        if (names.Length > 40 || names.Any(name => name.Length > 40))
        {
            return null;
        }

        return names;
    }

    private static bool Matches(PlacedOrder placed, CheckoutIntent intent)
    {
        if (placed.Method != intent.Method || placed.Kind != intent.Kind || placed.NoteScope != intent.Scope
            || (intent.Kind == "basket" && placed.AddressId != intent.AddressId)
            || !string.Equals(placed.CouponCode, intent.CouponCode, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (intent.Kind == "basket")
        {
            if (placed.DeliveryDate != intent.DeliveryDate || placed.Lines.Count != intent.Lines!.Count)
            {
                return false;
            }

            for (var i = 0; i < intent.Lines.Count; i++)
            {
                if (placed.Lines[i].ProductId != intent.Lines[i].ProductId || placed.Lines[i].Quantity != intent.Lines[i].Quantity)
                {
                    return false;
                }
            }

            return true;
        }

        var cards = intent.Purchases!;
        return placed.PlanIds.SequenceEqual(cards.Select(card => card.VariantId))
            && placed.Weekday == cards[0].Weekday
            && placed.Varieties.SequenceEqual(cards[0].Varieties);
    }

    private static string CheckoutNote(string scope, string method, Guid addressId, string kind, string? couponCode)
    {
        var coupon = string.IsNullOrWhiteSpace(couponCode) ? "" : $" coupon={couponCode.Trim()}";
        return $"app-checkout method={method} address={addressId:D} kind={kind} scope={scope}{coupon}\nPlaced in {(scope == "shiso" ? "Shiso" : "the farm app")}.";
    }

    private static void TryParseNote(
        string? notes, out string? method, out Guid? addressId, out string? kind, out string? scope, out string? couponCode)
    {
        method = null;
        addressId = null;
        kind = null;
        scope = null;
        couponCode = null;
        var line = notes?.Split('\n', 2)[0];
        if (line is null || !line.StartsWith("app-checkout ", StringComparison.Ordinal))
        {
            return;
        }

        foreach (var token in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = token.Split('=', 2);
            if (split.Length != 2)
            {
                continue;
            }

            switch (split[0])
            {
                case "method" when split[1] is "online" or "cod":
                    method = split[1];
                    break;
                case "address" when Guid.TryParse(split[1], out var id):
                    addressId = id;
                    break;
                case "kind" when split[1] is "basket" or "prepaid":
                    kind = split[1];
                    break;
                case "scope" when split[1] is "shiso" or "branded":
                    scope = split[1];
                    break;
                case "coupon" when split[1].Length is >= 1 and <= 20:
                    couponCode = split[1];
                    break;
            }
        }
    }

    private static string? NormalizeScope(string? scope) => scope?.Trim().ToLowerInvariant() switch
    {
        "shiso" => "shiso",
        "branded" => "branded",
        _ => null,
    };

    private static string? NormalizeMethod(string? method) => method?.Trim().ToLowerInvariant() switch
    {
        "online" => "online",
        "cod" => "cod",
        _ => null,
    };

    private static AppQuoteResponse Quote(
        PricedBasket basket,
        FarmContext farm,
        bool gateway,
        HouseholdDeliveryPricing.Resolution? resolution) => new(
        basket.ProductSubtotalBeforeCoupon,
        basket.Tax,
        basket.DeliveryFee,
        basket.Coupon?.DiscountAmount ?? basket.Header.Discount,
        basket.Total,
        farm.Currency,
        farm.OnlineFlag && gateway,
        farm.CodFlag,
        resolution?.DisplayCharge ?? farm.DeliveryCharge,
        farm.FreeDeliveryLimit,
        farm.MinimumOrderAmount,
        resolution?.RateName,
        resolution?.DistanceKm,
        basket.Coupon?.Code,
        basket.Header.TaxIncluded);

    private static AppOrderResponse ToResponse(PlacedOrder order, CheckoutPaymentResponse? payment) => new(
        order.Id,
        order.Number,
        order.Status,
        order.PaymentStatus,
        order.Subtotal,
        order.Tax,
        order.DeliveryFee,
        order.Discount,
        order.Total,
        order.Currency,
        order.Method ?? "online",
        payment,
        order.CouponCode,
        order.SubscriptionConfirmations ?? [],
        order.TaxIncluded);

    private static IResult Conflict(string detail) =>
        Results.Problem(detail, statusCode: StatusCodes.Status409Conflict, title: "Cannot check out");

    private static IResult Mismatch() =>
        Results.Problem(
            "This checkout was already placed with different items. Start a new one.",
            statusCode: StatusCodes.Status422UnprocessableEntity,
            title: "Checkout already placed");

    private const string NotPaidInTimeMessage = "This order wasn't paid in time, so it was cancelled. Order again.";

    private const string PaymentOnItsWayMessage =
        "The payment for your last order is still being checked. Wait a few minutes before you order again, so you don't pay twice.";

    private static IResult MissingFarm() => EndpointHelpers.NotFound("No farm with that id.");

    private static IResult NotInApp() => EndpointHelpers.NotFound("This farm is not in the app.");

    private static IResult MissingOrder() => EndpointHelpers.NotFound("No order with that id.");

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];

    private sealed record Person(string Name, string Phone, string? Email);

    private sealed record FarmContext(
        Guid Id,
        string Name,
        string Currency,
        string BrandedStatus,
        DateOnly Today,
        Guid? FacilityId,
        decimal DeliveryCharge,
        decimal? FreeDeliveryLimit,
        decimal? MinimumOrderAmount,
        bool OnlineFlag,
        bool CodFlag,
        HouseholdDeliveryPricing.Origin? Origin,
        bool Grows);

    private sealed record SavedAddress(
        string Line1,
        string? Line2,
        string City,
        string Pincode,
        string? Instructions,
        decimal? Latitude,
        decimal? Longitude);

    private sealed record CatalogProduct(
        Guid Id,
        string Name,
        string Sku,
        decimal PriceToday,
        decimal TaxRatePercent,
        bool PriceIncludesTax,
        bool SoldOut,
        bool IsActive,
        bool Published);

    private sealed record PricedLine(Guid? ProductId, string Kind, string Name, string Sku, int Quantity, OrderLineAmounts Amounts, string? Note);

    private sealed record PricedBasket(
        decimal ProductSubtotalBeforeCoupon,
        decimal Tax,
        decimal DeliveryFee,
        decimal Total,
        OrderHeaderAmounts Header,
        IReadOnlyList<PricedLine> Lines,
        StorefrontCouponPricing.AppliedCoupon? Coupon);

    private sealed record PurchaseDraft(
        Guid VariantId,
        int Boxes,
        int BoxGrams,
        short? Weekday,
        string[] Varieties,
        decimal CardAmount,
        bool Branded);

    private sealed record CheckoutIntent(
        string Scope,
        string Method,
        Guid AddressId,
        DateOnly DeliveryDate,
        IReadOnlyList<(Guid ProductId, int Quantity)>? Lines,
        IReadOnlyList<PurchaseDraft>? Purchases,
        string Kind,
        string? CouponCode);

    private sealed record PlacedOrder(
        Guid Id,
        Guid OrganizationId,
        string Number,
        string Status,
        string PaymentStatus,
        string Currency,
        DateOnly DeliveryDate,
        decimal Subtotal,
        decimal Tax,
        decimal DeliveryFee,
        decimal Total,
        string? Method,
        Guid? AddressId,
        string? Kind,
        string? NoteScope,
        string AppScope,
        Guid? VariantId,
        short? Weekday,
        string[] Varieties,
        IReadOnlyList<Guid> PlanIds,
        IReadOnlyList<(Guid? ProductId, int Quantity)> Lines,
        string? CouponCode,
        decimal Discount,
        IReadOnlyList<AppSubscriptionConfirmation>? SubscriptionConfirmations = null,
        decimal TaxIncluded = 0m,
        bool NotPaidInTime = false);
}

public sealed record AppLineRequest(Guid ProductId, int Quantity);

public sealed record AppQuoteRequest(
    string? Scope,
    Guid OrganizationId,
    Guid AddressId,
    DateOnly DeliveryDate,
    List<AppLineRequest>? Lines,
    string? CouponCode = null);

public sealed record AppCheckoutRequest(
    string? Scope,
    Guid OrganizationId,
    Guid AddressId,
    DateOnly DeliveryDate,
    List<AppLineRequest>? Lines,
    string? Method,
    Guid? ClientRequestId,
    string? CouponCode = null);

public sealed record AppPrepaidPlanRequest(Guid VariantId, int Quantity);

public sealed record AppPrepaidQuoteRequest(
    string? Scope,
    Guid OrganizationId,
    Guid? VariantId,
    Guid AddressId,
    int? DeliveryWeekday,
    List<string>? Varieties,
    string? CouponCode = null,
    List<AppPrepaidPlanRequest>? Plans = null);

public sealed record AppPrepaidRequest(
    string? Scope,
    Guid OrganizationId,
    Guid? VariantId,
    Guid AddressId,
    int? DeliveryWeekday,
    List<string>? Varieties,
    Guid? ClientRequestId,
    string? Method,
    string? CouponCode = null,
    List<AppPrepaidPlanRequest>? Plans = null);

/// <param name="Subtotal">Products before the coupon, at the prices shoppers see. The delivery fee is separate.</param>
/// <param name="Tax">Tax to add on top. Zero when every price already includes it.</param>
/// <param name="TaxIncluded">GST already inside <paramref name="Subtotal"/>, so not added to the total.</param>
/// <param name="Discount">Rupees taken off product lines by the coupon. Zero when none.</param>
public sealed record AppQuoteResponse(
    decimal Subtotal,
    decimal Tax,
    decimal DeliveryFee,
    decimal Discount,
    decimal Total,
    string Currency,
    bool Online,
    bool Cod,
    decimal DeliveryCharge,
    decimal? FreeDeliveryLimit,
    decimal? MinimumOrderAmount,
    string? DeliveryRateName = null,
    decimal? DeliveryDistanceKm = null,
    string? AppliedCouponCode = null,
    decimal TaxIncluded = 0m);

/// <param name="Price">What it costs today: the offer while one runs. With GST when <paramref name="PriceIncludesTax"/>.</param>
/// <param name="GroupId">The product this is a size of. Sizes of one product share it.</param>
/// <param name="ProductName">The name without the size.</param>
/// <param name="SizeLabel">What sets this size apart, such as "500 g" or "Blue, M". Null when nothing does.</param>
/// <param name="PriceBefore">
/// The price to show crossed out: the lowest of the 30 days before the offer that runs today. Null without
/// an offer, or when that price wasn't higher.
/// </param>
public sealed record AppShopProduct(
    Guid Id,
    string Name,
    string Sku,
    decimal Price,
    decimal TaxRatePercent,
    bool SoldOut,
    string? ImageUrl,
    bool PriceIncludesTax = false,
    decimal? Mrp = null,
    Guid? GroupId = null,
    string? ProductName = null,
    string? SizeLabel = null,
    decimal? PriceBefore = null);

/// <param name="Description">The words without formatting.</param>
/// <param name="DescriptionBody">The same as a TipTap document. Null when the brand typed plain words.</param>
/// <param name="Photos">Every photo once, the cover first.</param>
/// <param name="SizePhotos">For each size, which of Photos to show and in what order, counting from 0. A size of a product without photos isn't here.</param>
public sealed record AppShopProductPage(
    Guid GroupId,
    string Name,
    string? Description,
    JsonElement? DescriptionBody,
    IReadOnlyList<ProductDetailSectionResponse> DetailSections,
    IReadOnlyList<AppShopPhoto> Photos,
    IReadOnlyDictionary<Guid, int[]> SizePhotos);

public sealed record AppShopPhoto(string PublicUrl, string? AltText);

public sealed record AppShopResponse(
    Guid OrganizationId,
    string FarmName,
    string Currency,
    decimal DeliveryCharge,
    decimal? FreeDeliveryLimit,
    decimal? MinimumOrderAmount,
    bool Online,
    bool Cod,
    IReadOnlyList<AppShopProduct> Products);

public sealed record AppSubscriptionConfirmation(Guid PlanId, string Status, DateOnly? FirstDeliveryDate);

public sealed record AppOrderResponse(
    Guid OrderId,
    string OrderNumber,
    string Status,
    string PaymentStatus,
    decimal Subtotal,
    decimal Tax,
    decimal DeliveryFee,
    decimal Discount,
    decimal Total,
    string Currency,
    string Method,
    CheckoutPaymentResponse? Payment,
    string? AppliedCouponCode = null,
    IReadOnlyList<AppSubscriptionConfirmation>? SubscriptionConfirmations = null,
    decimal TaxIncluded = 0m);
