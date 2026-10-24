using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Platform SaaS billing: the farm pays MicroFarm Manager. INR goes to the
/// platform Razorpay account; other currencies go to Dodo Payments. Farm
/// Razorpay/Stripe keys stay on customer invoices and are not used here.
/// The browser return is not the source of truth — webhooks are.
/// </summary>
public static class BillingEndpoints
{
    private const int MaxWebhookBytes = 1_048_576;

    public static IEndpointRouteBuilder MapBillingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/billing").RequireAuthorization().RequireActiveMember();

        group.MapGet("/subscription", GetSubscriptionAsync)
            .WithName("GetBillingSubscription")
            .RequirePermission("billing:view", "billing:manage")
            .Produces<BillingSubscriptionResponse>(StatusCodes.Status200OK);

        group.MapPost("/checkout", CreateCheckoutAsync)
            .WithName("CreateBillingCheckout")
            .RequirePermission("billing:manage")
            .Produces<BillingCheckoutResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/cancel", CancelSubscriptionAsync)
            .WithName("CancelBillingSubscription")
            .RequirePermission("billing:manage")
            .Produces<BillingSubscriptionResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/portal", CreatePortalAsync)
            .WithName("CreateBillingPortal")
            .RequirePermission("billing:manage")
            .Produces<BillingCheckoutResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem();

        group.MapPost("/coupon", ApplyCouponAsync)
            .WithName("ApplyBillingCoupon")
            .RequirePermission("billing:manage")
            .Produces<BillingCouponResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/v1/billing/webhooks/razorpay", RazorpayWebhookAsync)
            .AllowAnonymous()
            .DisableAntiforgery()
            .WithName("BillingRazorpayWebhook");

        app.MapPost("/api/v1/billing/webhooks/dodo", DodoWebhookAsync)
            .AllowAnonymous()
            .DisableAntiforgery()
            .WithName("BillingDodoWebhook");

        return app;
    }

    private static async Task<IResult> GetSubscriptionAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var row = await LoadAsync(dataSource, tenant.FarmId.Value, cancellationToken);
        return Results.Ok(row ?? BillingSubscriptionResponse.None());
    }

    private static async Task<IResult> CreateCheckoutAsync(
        [FromBody] BillingCheckoutRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IConfiguration configuration,
        [FromServices] IPlatformRazorpayClient razorpay,
        [FromServices] IDodoPaymentsClient dodo,
        CancellationToken cancellationToken)
    {
        var planCode = SaaSBilling.CanonicalPlanCode(request.PlanCode);
        var interval = (request.Interval ?? "monthly").Trim().ToLowerInvariant();
        if (!SaaSBilling.IsPaidPlan(planCode))
        {
            return EndpointHelpers.Invalid(nameof(request.PlanCode), "Pick Grower, Commercial or Scale.");
        }

        if (!SaaSBilling.IsPaidInterval(interval))
        {
            return EndpointHelpers.Invalid(nameof(request.Interval), "Billing is monthly or annual.");
        }

        var couponCode = SaaSBilling.NormalizeCouponCode(request.CouponCode);
        if (request.CouponCode is { Length: > 0 } && (couponCode is null || !SaaSBilling.IsCouponCodeShape(couponCode)))
        {
            return EndpointHelpers.Invalid(nameof(request.CouponCode), SaaSBilling.CouponShape);
        }

        if (couponCode is not null && interval == "annual")
        {
            return EndpointHelpers.Invalid(nameof(request.CouponCode), SaaSBilling.CouponAnnual);
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var current = await LoadAsync(conn, orgId, cancellationToken);
        if (current is { Status: "active", PlanCode: var currentCode } && currentCode == planCode)
        {
            return EndpointHelpers.InUse("This farm is already on that plan.");
        }

        var currency = current?.Currency ?? await LoadCurrencyAsync(conn, orgId, cancellationToken) ?? "USD";
        var provider = SaaSBilling.ProviderForCurrency(currency);
        var price = await LoadPriceAsync(conn, planCode, currency, interval, provider, configuration, cancellationToken);
        if (price is null)
        {
            return Unavailable("That plan is not priced for this farm yet.");
        }

        if (string.IsNullOrWhiteSpace(price.ProviderPriceId))
        {
            return Unavailable("Checkout is not connected yet. Add the Razorpay plan or Dodo product id, then try again.");
        }

        var returnUrl = ReturnUrl(configuration);
        var notes = new Dictionary<string, string>
        {
            ["organization_id"] = orgId.ToString(),
            ["plan_code"] = planCode,
            ["interval"] = interval,
        };
        if (couponCode is not null)
        {
            notes["coupon_code"] = couponCode;
        }

        var email = EndpointHelpers.TrimOrNull(user.FindFirstValue("email"));
        var farmName = current?.OrganizationName ?? "MicroFarm Manager farm";

        try
        {
            if (provider == SaaSBilling.Razorpay)
            {
                string? offerId = null;
                if (couponCode is not null)
                {
                    offerId = await razorpay.FindOfferIdByCouponAsync(couponCode, cancellationToken);
                    if (offerId is null)
                    {
                        return EndpointHelpers.Invalid(nameof(request.CouponCode), SaaSBilling.CouponMissing);
                    }
                }

                var totalCount = interval == "annual" ? 10 : 120;
                var subscription = await razorpay.CreateSubscriptionAsync(
                    price.ProviderPriceId, email, totalCount, notes, cancellationToken, offerId);
                if (string.IsNullOrWhiteSpace(subscription.ShortUrl))
                {
                    return Unavailable("Razorpay did not return a checkout URL for this plan.");
                }

                return Results.Ok(new BillingCheckoutResponse(subscription.ShortUrl));
            }

            var checkoutUrl = await dodo.CreateCheckoutSessionAsync(
                new DodoCheckoutRequest(
                    price.ProviderPriceId,
                    returnUrl,
                    email,
                    farmName,
                    notes,
                    couponCode is null ? null : [couponCode]),
                cancellationToken);
            return Results.Ok(new BillingCheckoutResponse(checkoutUrl));
        }
        catch (RazorpayApiException exception)
        {
            return MapProviderError(exception.Message, exception.Status is System.Net.HttpStatusCode.ServiceUnavailable or null);
        }
        catch (DodoPaymentsApiException exception)
        {
            return MapProviderError(exception.Message, exception.Status is System.Net.HttpStatusCode.ServiceUnavailable or null);
        }
    }

    private static async Task<IResult> ApplyCouponAsync(
        [FromBody] BillingCouponRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IConfiguration configuration,
        [FromServices] IPlatformRazorpayClient razorpay,
        [FromServices] IDodoPaymentsClient dodo,
        CancellationToken cancellationToken)
    {
        var couponCode = SaaSBilling.NormalizeCouponCode(request.Code);
        if (couponCode is null || !SaaSBilling.IsCouponCodeShape(couponCode))
        {
            return EndpointHelpers.Invalid(nameof(request.Code), SaaSBilling.CouponShape);
        }

        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var current = await LoadAsync(conn, orgId, cancellationToken);
        if (current is null || current.Status is "canceled" or "none" || !SaaSBilling.IsPaidPlan(SaaSBilling.CanonicalPlanCode(current.PlanCode)))
        {
            return EndpointHelpers.Invalid(nameof(request.Code), SaaSBilling.CouponFree);
        }

        if (current.CancelAtPeriodEnd)
        {
            return EndpointHelpers.Invalid(nameof(request.Code), SaaSBilling.CouponCanceling);
        }

        if (current.Status == "past_due")
        {
            return EndpointHelpers.Invalid(nameof(request.Code), SaaSBilling.CouponPastDue);
        }

        if (current.Interval == "annual")
        {
            return EndpointHelpers.Invalid(nameof(request.Code), SaaSBilling.CouponAnnual);
        }

        var provider = SaaSBilling.ProviderForCurrency(current.Currency);
        var price = await LoadPriceAsync(
            conn, SaaSBilling.CanonicalPlanCode(current.PlanCode), current.Currency, "monthly", provider, configuration, cancellationToken);
        var needsCard = current.Status == "trialing"
            && (current.Provider == SaaSBilling.System || string.IsNullOrWhiteSpace(current.ProviderSubscriptionId));

        try
        {
            int? cycles = null;
            if (provider == SaaSBilling.Razorpay)
            {
                var offerId = await razorpay.FindOfferIdByCouponAsync(couponCode, cancellationToken);
                if (offerId is null)
                {
                    return EndpointHelpers.Invalid(nameof(request.Code), SaaSBilling.CouponMissing);
                }

                if (!needsCard)
                {
                    if (current.Provider != SaaSBilling.Razorpay || string.IsNullOrWhiteSpace(current.ProviderSubscriptionId))
                    {
                        return EndpointHelpers.Invalid(nameof(request.Code), SaaSBilling.CouponNeedsCard);
                    }

                    await razorpay.ApplyOfferAsync(current.ProviderSubscriptionId, offerId, cancellationToken);
                }
            }
            else
            {
                var discount = await dodo.RetrieveDiscountByCodeAsync(couponCode, cancellationToken);
                if (discount is null)
                {
                    return EndpointHelpers.Invalid(nameof(request.Code), SaaSBilling.CouponMissing);
                }

                if (!SaaSBilling.CouponAllowsProduct(discount.RestrictedTo, price?.ProviderPriceId))
                {
                    return EndpointHelpers.Invalid(nameof(request.Code), SaaSBilling.CouponWrongPlan);
                }

                cycles = discount.SubscriptionCycles;
                if (!needsCard)
                {
                    if (current.Provider != SaaSBilling.Dodo || string.IsNullOrWhiteSpace(current.ProviderSubscriptionId))
                    {
                        return EndpointHelpers.Invalid(nameof(request.Code), SaaSBilling.CouponNeedsCard);
                    }

                    var productId = await dodo.GetSubscriptionProductIdAsync(current.ProviderSubscriptionId, cancellationToken)
                        ?? price?.ProviderPriceId;
                    if (string.IsNullOrWhiteSpace(productId))
                    {
                        return Unavailable("Checkout is not connected yet. Add the Razorpay plan or Dodo product id, then try again.");
                    }

                    await dodo.ApplyDiscountAsync(current.ProviderSubscriptionId, productId, couponCode, cancellationToken);
                }
            }

            var endsAt = SaaSBilling.CouponEndsAt(cycles ?? 12, current.CurrentPeriodEndsAt);
            return Results.Ok(new BillingCouponResponse(
                Applied: !needsCard,
                NeedsCard: needsCard,
                CouponCode: couponCode,
                CouponEndsAt: endsAt,
                Message: needsCard ? SaaSBilling.CouponNeedsCard : SaaSBilling.CouponApplied));
        }
        catch (RazorpayApiException exception)
        {
            return MapProviderError(exception.Message, exception.Status is System.Net.HttpStatusCode.ServiceUnavailable or null);
        }
        catch (DodoPaymentsApiException exception)
        {
            return MapProviderError(exception.Message, exception.Status is System.Net.HttpStatusCode.ServiceUnavailable or null);
        }
    }

    private static async Task<IResult> CancelSubscriptionAsync(
        [FromBody] BillingCancelRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IPlatformRazorpayClient razorpay,
        [FromServices] IDodoPaymentsClient dodo,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var current = await LoadAsync(conn, orgId, cancellationToken);
        if (current is null || current.Status is "canceled" or "none" || current.ProviderSubscriptionId is null)
        {
            return EndpointHelpers.Invalid("subscription", "There is no paid subscription to cancel.");
        }

        var atPeriodEnd = request.AtPeriodEnd ?? true;
        try
        {
            if (current.Provider == SaaSBilling.Razorpay)
            {
                await razorpay.CancelSubscriptionAsync(current.ProviderSubscriptionId, atPeriodEnd, cancellationToken);
            }
            else if (current.Provider == SaaSBilling.Dodo)
            {
                await dodo.CancelSubscriptionAsync(current.ProviderSubscriptionId, atPeriodEnd, cancellationToken);
            }
            else
            {
                await MarkCancelAtPeriodEndAsync(conn, orgId, cancellationToken);
                return Results.Ok((await LoadAsync(conn, orgId, cancellationToken))!);
            }
        }
        catch (RazorpayApiException exception)
        {
            return MapProviderError(exception.Message, false);
        }
        catch (DodoPaymentsApiException exception)
        {
            return MapProviderError(exception.Message, false);
        }

        await MarkCancelAtPeriodEndAsync(conn, orgId, cancellationToken);
        return Results.Ok((await LoadAsync(conn, orgId, cancellationToken))!);
    }

    private static async Task<IResult> CreatePortalAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IConfiguration configuration,
        [FromServices] IDodoPaymentsClient dodo,
        CancellationToken cancellationToken)
    {
        var current = await LoadAsync(dataSource, tenant.FarmId.Value, cancellationToken);
        if (current?.ProviderCustomerId is null)
        {
            return EndpointHelpers.Invalid("subscription", "There is no saved payment method to manage yet.");
        }

        if (current.Provider != SaaSBilling.Dodo)
        {
            return EndpointHelpers.Invalid("provider", "Card changes for Indian billing happen on Razorpay's hosted page. Use Upgrade.");
        }

        try
        {
            var url = await dodo.CreateCustomerPortalAsync(current.ProviderCustomerId, ReturnUrl(configuration), cancellationToken);
            return Results.Ok(new BillingCheckoutResponse(url));
        }
        catch (DodoPaymentsApiException exception)
        {
            return MapProviderError(exception.Message, false);
        }
    }

    private static async Task<IResult> RazorpayWebhookAsync(
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IConfiguration configuration,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var secret = configuration["RAZORPAY_PLATFORM_WEBHOOK_SECRET"] ?? configuration["Razorpay:Platform:WebhookSecret"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var body = await StorefrontImportEndpoints.ReadBodyAsync(http.Request, MaxWebhookBytes, cancellationToken);
        if (body is null)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        if (!RazorpayEndpoints.IsValidSignature(body, http.Request.Headers["X-Razorpay-Signature"].ToString(), secret))
        {
            return Results.Unauthorized();
        }

        JsonElement payload;
        try
        {
            using var document = JsonDocument.Parse(body);
            payload = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }

        var eventType = Text(payload, "event") ?? "";
        var eventId = EndpointHelpers.TrimOrNull(http.Request.Headers["X-Razorpay-Event-Id"].ToString())
            ?? $"rzp-{Guid.NewGuid():N}";
        var entity = Entity(payload, "subscription") ?? Entity(payload, "payload");
        if (entity is null)
        {
            return Results.Ok();
        }

        var notes = entity.Value.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.Object ? n : default;
        if (!TryOrgId(notes, entity.Value, out var orgId))
        {
            loggerFactory.CreateLogger(typeof(BillingEndpoints)).LogWarning("Razorpay billing {Event} had no organization_id.", eventType);
            return Results.Ok();
        }

        var status = SaaSBilling.MapRazorpayStatus(Text(entity.Value, "status"));
        if (eventType is "subscription.cancelled" or "subscription.completed")
        {
            status = "canceled";
        }
        else if (eventType is "subscription.halted" or "subscription.pending")
        {
            status = "past_due";
        }
        else if (eventType is "subscription.activated" or "subscription.charged")
        {
            status = "active";
        }

        await ApplyWebhookAsync(
            dataSource,
            orgId,
            SaaSBilling.Razorpay,
            eventId,
            Text(entity.Value, "id"),
            Text(entity.Value, "plan_id"),
            Text(entity.Value, "customer_id"),
            Meta(notes, "plan_code"),
            Meta(notes, "interval"),
            status,
            Unix(entity.Value, "current_start"),
            Unix(entity.Value, "current_end"),
            status == "canceled",
            cancellationToken);

        return Results.Ok();
    }

    private static async Task<IResult> DodoWebhookAsync(
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IConfiguration configuration,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var secret = configuration["DODO_PAYMENTS_WEBHOOK_KEY"] ?? configuration["DodoPayments:WebhookKey"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var body = await StorefrontImportEndpoints.ReadBodyAsync(http.Request, MaxWebhookBytes, cancellationToken);
        if (body is null)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        if (!Integrations.DodoWebhook.IsValidSignature(
            body,
            http.Request.Headers["webhook-id"].ToString(),
            http.Request.Headers["webhook-timestamp"].ToString(),
            http.Request.Headers["webhook-signature"].ToString(),
            secret))
        {
            return Results.Unauthorized();
        }

        JsonElement payload;
        try
        {
            using var document = JsonDocument.Parse(body);
            payload = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }

        var eventType = Text(payload, "type") ?? "";
        if (!eventType.StartsWith("subscription.", StringComparison.Ordinal)
            && eventType != "payment.succeeded"
            && eventType != "payment.failed")
        {
            return Results.Ok();
        }

        var data = payload.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : payload;
        var metadata = data.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object ? m : default;
        if (!TryOrgId(metadata, data, out var orgId))
        {
            loggerFactory.CreateLogger(typeof(BillingEndpoints)).LogWarning("Dodo billing {Event} had no organization_id.", eventType);
            return Results.Ok();
        }

        var status = SaaSBilling.MapDodoStatus(Text(data, "status"));
        if (eventType is "subscription.cancelled" or "subscription.expired")
        {
            status = "canceled";
        }
        else if (eventType is "subscription.on_hold" or "subscription.failed" or "payment.failed")
        {
            status = "past_due";
        }
        else if (eventType is "subscription.active" or "subscription.renewed" or "payment.succeeded")
        {
            status = "active";
        }

        var customerId = data.TryGetProperty("customer", out var customer) && customer.ValueKind == JsonValueKind.Object
            ? Text(customer, "customer_id")
            : Text(data, "customer_id");
        var eventId = EndpointHelpers.TrimOrNull(http.Request.Headers["webhook-id"].ToString()) ?? $"dodo-{Guid.NewGuid():N}";

        await ApplyWebhookAsync(
            dataSource,
            orgId,
            SaaSBilling.Dodo,
            eventId,
            Text(data, "subscription_id"),
            Text(data, "product_id"),
            customerId,
            Meta(metadata, "plan_code"),
            Meta(metadata, "interval"),
            status,
            Instant(data, "previous_billing_date") ?? Instant(data, "created_at"),
            Instant(data, "next_billing_date"),
            Text(data, "cancel_at_next_billing_date") == "true"
                || (data.TryGetProperty("cancel_at_next_billing_date", out var cancelFlag) && cancelFlag.ValueKind == JsonValueKind.True),
            cancellationToken);

        return Results.Ok();
    }

    private static async Task ApplyWebhookAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        string provider,
        string eventId,
        string? providerSubscriptionId,
        string? providerPriceId,
        string? providerCustomerId,
        string? planCodeHint,
        string? intervalHint,
        string status,
        DateTimeOffset? periodStart,
        DateTimeOffset? periodEnd,
        bool cancelAtPeriodEnd,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        await using (var seen = new NpgsqlCommand("""
            insert into public.payment_webhook_events (provider, event_id, organization_id)
            values (@provider, @event_id, @org_id)
            on conflict do nothing
            """, conn, tx))
        {
            seen.Parameters.AddWithValue("provider", provider);
            seen.Parameters.AddWithValue("event_id", eventId.Length > 100 ? eventId[..100] : eventId);
            seen.Parameters.AddWithValue("org_id", organizationId);
            if (await seen.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                await tx.CommitAsync(cancellationToken);
                return;
            }
        }

        Guid? planId = null;
        if (!string.IsNullOrWhiteSpace(providerPriceId))
        {
            await using var price = new NpgsqlCommand("""
                select plan_id from public.plan_prices
                where provider = @provider and provider_price_id = @price_id
                limit 1
                """, conn, tx);
            price.Parameters.AddWithValue("provider", provider);
            price.Parameters.AddWithValue("price_id", providerPriceId);
            planId = await price.ExecuteScalarAsync(cancellationToken) as Guid?;
        }

        if (planId is null && SaaSBilling.IsPaidPlan(SaaSBilling.CanonicalPlanCode(planCodeHint)))
        {
            await using var plan = new NpgsqlCommand("select id from public.plans where code = @code", conn, tx);
            plan.Parameters.AddWithValue("code", SaaSBilling.CanonicalPlanCode(planCodeHint));
            planId = await plan.ExecuteScalarAsync(cancellationToken) as Guid?;
        }

        Guid? billingCustomerId = null;
        if (providerCustomerId is { Length: > 0 })
        {
            billingCustomerId = await UpsertBillingCustomerAsync(
                conn, organizationId, provider, providerCustomerId, null, cancellationToken, tx);
        }

        await using (var update = new NpgsqlCommand("""
            update public.subscriptions
            set plan_id = coalesce(@plan_id, plan_id),
                provider = @provider,
                provider_subscription_id = coalesce(@provider_sub_id, provider_subscription_id),
                billing_customer_id = coalesce(@billing_customer_id, billing_customer_id),
                status = @status,
                current_period_starts_at = coalesce(@period_start, current_period_starts_at),
                current_period_ends_at = coalesce(@period_end, current_period_ends_at),
                cancel_at_period_end = @cancel_at_period_end,
                canceled_at = case when @status = 'canceled' then coalesce(canceled_at, now()) else null end,
                updated_at = now()
            where id = (
                select id from public.subscriptions
                where organization_id = @org_id
                order by case when status in ('trialing', 'active', 'past_due', 'paused') then 0 else 1 end, created_at desc
                limit 1
            )
            """, conn, tx))
        {
            update.Parameters.AddWithValue("org_id", organizationId);
            update.Parameters.AddWithValue("provider", provider);
            update.Parameters.AddWithValue("status", status);
            update.Parameters.AddWithValue("cancel_at_period_end", cancelAtPeriodEnd || status == "canceled");
            update.Parameters.AddWithValue("plan_id", (object?)planId ?? DBNull.Value);
            update.Parameters.AddWithValue("provider_sub_id", (object?)providerSubscriptionId ?? DBNull.Value);
            update.Parameters.AddWithValue("billing_customer_id", (object?)billingCustomerId ?? DBNull.Value);
            update.Parameters.AddWithValue("period_start", NpgsqlDbType.TimestampTz, (object?)periodStart ?? DBNull.Value);
            update.Parameters.AddWithValue("period_end", NpgsqlDbType.TimestampTz, (object?)periodEnd ?? DBNull.Value);
            var updated = await update.ExecuteNonQueryAsync(cancellationToken);
            if (updated == 0 && planId is not null)
            {
                await using var insert = new NpgsqlCommand("""
                    insert into public.subscriptions (
                        organization_id, plan_id, billing_customer_id, provider, provider_subscription_id,
                        status, current_period_starts_at, current_period_ends_at, cancel_at_period_end)
                    values (@org_id, @plan_id, @billing_customer_id, @provider, @provider_sub_id,
                            @status, @period_start, @period_end, @cancel_at_period_end)
                    """, conn, tx);
                insert.Parameters.AddWithValue("org_id", organizationId);
                insert.Parameters.AddWithValue("plan_id", planId.Value);
                insert.Parameters.AddWithValue("billing_customer_id", (object?)billingCustomerId ?? DBNull.Value);
                insert.Parameters.AddWithValue("provider", provider);
                insert.Parameters.AddWithValue("provider_sub_id", (object?)providerSubscriptionId ?? DBNull.Value);
                insert.Parameters.AddWithValue("status", status);
                insert.Parameters.AddWithValue("period_start", NpgsqlDbType.TimestampTz, (object?)periodStart ?? DBNull.Value);
                insert.Parameters.AddWithValue("period_end", NpgsqlDbType.TimestampTz, (object?)periodEnd ?? DBNull.Value);
                insert.Parameters.AddWithValue("cancel_at_period_end", cancelAtPeriodEnd || status == "canceled");
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        _ = intervalHint;
        await tx.CommitAsync(cancellationToken);
    }

    private static async Task<BillingSubscriptionResponse?> LoadAsync(
        NpgsqlDataSource dataSource, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        return await LoadAsync(conn, organizationId, cancellationToken);
    }

    private static async Task<BillingSubscriptionResponse?> LoadAsync(
        NpgsqlConnection conn, Guid organizationId, CancellationToken cancellationToken, NpgsqlTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            select p.code, p.name, s.status, s.provider, s.provider_subscription_id,
                   s.trial_starts_at, s.trial_ends_at, s.current_period_starts_at, s.current_period_ends_at,
                   s.cancel_at_period_end, s.canceled_at, o.currency, o.name,
                   pp.amount, pp.billing_interval, bc.provider_customer_id
            from public.subscriptions s
            join public.plans p on p.id = s.plan_id
            join public.organizations o on o.id = s.organization_id
            left join public.billing_customers bc on bc.id = s.billing_customer_id
            left join lateral (
                select amount, billing_interval
                from public.plan_prices
                where plan_id = s.plan_id
                  and currency = o.currency
                  and provider in (s.provider, 'system')
                order by
                  case when billing_interval = case
                    when s.current_period_ends_at is not null
                     and s.current_period_starts_at is not null
                     and (s.current_period_ends_at - s.current_period_starts_at) > interval '60 days'
                    then 'annual' else 'monthly' end then 0 else 1 end,
                  case when provider = s.provider then 0 else 1 end
                limit 1
            ) pp on true
            where s.organization_id = @org_id
              and (
                  s.status in ('active', 'past_due', 'paused')
                  or (
                      s.status = 'trialing'
                      and (s.trial_ends_at is null or s.trial_ends_at > now())
                  )
              )
            order by s.created_at desc
            limit 1
            """;
        cmd.Parameters.AddWithValue("org_id", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var amountMinor = reader.IsDBNull(13) ? 0 : reader.GetInt32(13);
        var status = reader.GetString(2);
        var provider = reader.GetString(3);
        var providerSubscriptionId = reader.IsDBNull(4) ? null : reader.GetString(4);
        var needsCard = status == "trialing"
            && (provider == SaaSBilling.System || string.IsNullOrWhiteSpace(providerSubscriptionId));
        return new BillingSubscriptionResponse(
            reader.GetString(0),
            reader.GetString(1),
            status,
            provider,
            providerSubscriptionId,
            reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
            reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
            reader.GetBoolean(9),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            reader.GetString(11).Trim(),
            reader.GetString(12),
            amountMinor,
            amountMinor / 100m,
            reader.IsDBNull(14) ? "monthly" : reader.GetString(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            null,
            null,
            needsCard);
    }

    private static async Task<string?> LoadCurrencyAsync(NpgsqlConnection conn, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("select currency from public.organizations where id = @id", conn);
        cmd.Parameters.AddWithValue("id", organizationId);
        return (await cmd.ExecuteScalarAsync(cancellationToken) as string)?.Trim();
    }

    private static async Task<PlanPriceRow?> LoadPriceAsync(
        NpgsqlConnection conn,
        string planCode,
        string currency,
        string interval,
        string provider,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select pp.id, pp.amount, pp.provider_price_id
            from public.plan_prices pp
            join public.plans p on p.id = pp.plan_id
            where p.code = @code and pp.currency = @currency and pp.billing_interval = @interval and pp.provider = @provider
            limit 1
            """, conn);
        cmd.Parameters.AddWithValue("code", planCode);
        cmd.Parameters.AddWithValue("currency", currency.Trim().ToUpperInvariant());
        cmd.Parameters.AddWithValue("interval", interval);
        cmd.Parameters.AddWithValue("provider", provider);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var configured = configuration[$"Billing:PriceIds:{provider}:{planCode}:{interval}"];
        var providerPriceId = EndpointHelpers.TrimOrNull(configured) ?? (reader.IsDBNull(2) ? null : reader.GetString(2));
        return new PlanPriceRow(reader.GetGuid(0), reader.GetInt32(1), providerPriceId);
    }

    private static async Task<Guid> UpsertBillingCustomerAsync(
        NpgsqlConnection conn,
        Guid organizationId,
        string provider,
        string providerCustomerId,
        string? email,
        CancellationToken cancellationToken,
        NpgsqlTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            insert into public.billing_customers (organization_id, provider, provider_customer_id, email)
            values (@org_id, @provider, @customer_id, coalesce(@email, ''))
            on conflict (organization_id, provider) do update
                set provider_customer_id = excluded.provider_customer_id,
                    email = case when excluded.email = '' then billing_customers.email else excluded.email end,
                    updated_at = now()
            returning id
            """;
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("provider", provider);
        cmd.Parameters.AddWithValue("customer_id", providerCustomerId);
        cmd.Parameters.AddWithValue("email", (object?)email ?? DBNull.Value);
        return (Guid)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task MarkCancelAtPeriodEndAsync(NpgsqlConnection conn, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            update public.subscriptions
            set cancel_at_period_end = true, updated_at = now()
            where organization_id = @org_id and status in ('trialing', 'active', 'past_due', 'paused')
            """, conn);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string ReturnUrl(IConfiguration configuration)
    {
        var baseUrl = configuration["App:WebUrl"] is { Length: > 0 } url
            ? url.TrimEnd('/')
            : SupabaseInviteEmailSender.WebUrl(configuration) ?? ReferralEndpoints.DefaultAppUrl;
        return $"{baseUrl}/settings?tab=subscription";
    }

    private static IResult Unavailable(string detail) => Results.Problem(
        title: "Billing unavailable",
        detail: detail,
        statusCode: StatusCodes.Status503ServiceUnavailable);

    private static IResult MapProviderError(string message, bool asUnavailable) =>
        asUnavailable || message.Contains("not configured", StringComparison.OrdinalIgnoreCase)
            ? Unavailable(message)
            : EndpointHelpers.Invalid("checkout", message);

    private static bool TryOrgId(JsonElement metadata, JsonElement fallback, out Guid organizationId)
    {
        var raw = Meta(metadata, "organization_id") ?? Text(fallback, "organization_id");
        return Guid.TryParse(raw, out organizationId);
    }

    private static JsonElement? Entity(JsonElement payload, string name)
    {
        if (!payload.TryGetProperty("payload", out var payloadNode) || payloadNode.ValueKind != JsonValueKind.Object)
        {
            payloadNode = payload;
        }

        if (payloadNode.TryGetProperty(name, out var named) && named.ValueKind == JsonValueKind.Object)
        {
            if (named.TryGetProperty("entity", out var entity) && entity.ValueKind == JsonValueKind.Object)
            {
                return entity;
            }

            return named;
        }

        return payloadNode.TryGetProperty("entity", out var direct) && direct.ValueKind == JsonValueKind.Object
            ? direct
            : null;
    }

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static string? Meta(JsonElement element, string key)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
    }

    private static DateTimeOffset? Unix(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds) && seconds > 0)
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        return null;
    }

    private static DateTimeOffset? Instant(JsonElement element, string property)
    {
        var text = Text(element, property);
        return DateTimeOffset.TryParse(text, out var value) ? value : null;
    }

    private sealed record PlanPriceRow(Guid Id, int Amount, string? ProviderPriceId);
}

public sealed record BillingCheckoutRequest(string? PlanCode, string? Interval, string? CouponCode = null);

public sealed record BillingCouponRequest(string? Code);

public sealed record BillingCouponResponse(
    bool Applied,
    bool NeedsCard,
    string CouponCode,
    DateTimeOffset? CouponEndsAt,
    string Message);

public sealed record BillingCancelRequest(bool? AtPeriodEnd);

public sealed record BillingCheckoutResponse(string Url);

public sealed record BillingSubscriptionResponse(
    string PlanCode,
    string PlanName,
    string Status,
    string Provider,
    string? ProviderSubscriptionId,
    DateTimeOffset? TrialStartsAt,
    DateTimeOffset? TrialEndsAt,
    DateTimeOffset? CurrentPeriodStartsAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool CancelAtPeriodEnd,
    DateTimeOffset? CanceledAt,
    string Currency,
    string OrganizationName,
    int AmountMinor,
    decimal Amount,
    string Interval,
    string? ProviderCustomerId,
    string? CouponCode = null,
    DateTimeOffset? CouponEndsAt = null,
    bool NeedsCard = false)
{
    public static BillingSubscriptionResponse None() => new(
        "free", "Free", "none", "system", null, null, null, null, null, false, null, "USD", "", 0, 0, "monthly", null);
}
