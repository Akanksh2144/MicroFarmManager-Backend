using System.Security.Claims;
using System.Security.Cryptography;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Payment links for one sales order, through the farm's Razorpay or Stripe account.
/// Razorpay texts and emails its link to the customer; a Stripe link is a Checkout page
/// the farm copies and shares. The farm can check a link's status or cancel it. Payments
/// arrive by webhook, or by "Check status" when a webhook is late.
/// </summary>
public static class PaymentLinkEndpoints
{
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromDays(7);

    /// <summary>Stripe Checkout Sessions last at most 24 hours from creation.</summary>
    public static readonly TimeSpan StripeLinkLifetime = TimeSpan.FromHours(23).Add(TimeSpan.FromMinutes(55));

    /// <param name="Provider">razorpay or stripe; by default Razorpay when connected, else Stripe.</param>
    public sealed record CreateLinkRequest(string? Provider);

    private sealed record OrderRow(
        Guid Id,
        Guid FacilityId,
        string OrderNumber,
        string Status,
        string PaymentStatus,
        decimal TotalAmount,
        string Currency,
        string? CustomerName,
        string? CustomerEmail,
        string? CustomerPhone);

    private sealed record GatewayState(string Status, decimal AmountPaid, IReadOnlyList<GatewayPayments.CapturedPayment> Payments);

    public static IEndpointRouteBuilder MapPaymentLinkEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/orders/{orderId:guid}/payment-links").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            Guid orderId,
            HttpContext http,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            if (!await OrderInScopeAsync(conn, http, tenant.FarmId.Value, orderId, cancellationToken))
            {
                return EndpointHelpers.NotFound("Order not found.");
            }

            await using var cmd = new NpgsqlCommand($"""
                select {GatewayPayments.LinkColumns}
                from public.payment_links
                where sales_order_id = @order_id and organization_id = @org_id
                order by created_at desc
                limit 20
                """, conn);
            cmd.Parameters.AddWithValue("order_id", orderId);
            cmd.Parameters.AddWithValue("org_id", tenant.FarmId.Value);
            var links = new List<object>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                links.Add(GatewayPayments.ReadLink(reader).ToDto());
            }

            return Results.Ok(links);
        }).RequirePermission("orders:view");

        group.MapPost("/", async (
            Guid orderId,
            [FromBody] CreateLinkRequest? request,
            HttpContext http,
            ClaimsPrincipal user,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IRazorpayClient razorpay,
            [FromServices] IStripeClient stripe,
            [FromServices] IConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            var requested = EndpointHelpers.TrimOrNull(request?.Provider)?.ToLowerInvariant();
            if (requested is not null && !GatewayPayments.Providers.Contains(requested))
            {
                return EndpointHelpers.Invalid("provider", "Provider must be razorpay or stripe.");
            }

            var orgId = tenant.FarmId.Value;
            var order = await LoadOrderAsync(dataSource, orgId, orderId, cancellationToken);
            if (order is null || !(await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(order.FacilityId))
            {
                return EndpointHelpers.NotFound("Order not found.");
            }

            if (order.Status == "cancelled")
            {
                return Conflict("This order is cancelled, so it cannot be paid.");
            }

            if (order.PaymentStatus is "paid" or "refunded" or "voided")
            {
                return Conflict("This order is already settled.");
            }

            var razorpayKeys = requested is null or GatewayPayments.Razorpay
                ? await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, orgId, cancellationToken)
                : null;
            var stripeKeys = razorpayKeys is null && requested is null or GatewayPayments.Stripe
                ? await StripeEndpoints.CredentialsAsync(dataSource, secrets, orgId, cancellationToken)
                : null;
            if (razorpayKeys is null && stripeKeys is null)
            {
                return requested switch
                {
                    GatewayPayments.Razorpay => RazorpayEndpoints.NotConnected(),
                    GatewayPayments.Stripe => StripeEndpoints.NotConnected(),
                    _ => StorefrontImportEndpoints.NotConnected("Razorpay or Stripe"),
                };
            }

            var provider = razorpayKeys is not null ? GatewayPayments.Razorpay : GatewayPayments.Stripe;
            var gatewayLive = razorpayKeys is { } rz
                ? GatewayMode.IsLiveKeyId(rz.Connection.KeyId)
                : GatewayMode.IsLiveStripeSecret(stripeKeys!.Value.Credentials.SecretKey);
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            var open = await OpenLinkAsync(conn, orgId, orderId, cancellationToken);
            if (open is not null)
            {
                return open.Provider == provider
                    ? Results.Ok(open.ToDto())
                    : Conflict($"This order already has an open {GatewayPayments.DisplayName(open.Provider)} payment link. " +
                        $"Cancel it to send a {GatewayPayments.DisplayName(provider)} link instead.");
            }

            var paidSoFar = await OrderPayments.PaidSoFarAsync(conn, null, orgId, orderId, cancellationToken);
            var amount = order.TotalAmount - paidSoFar;
            if (amount < 1m)
            {
                return Conflict("Nothing is left to pay on this order.");
            }

            var reference = $"{Clip(order.OrderNumber, 33)}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
            var metadata = new Dictionary<string, string>
            {
                ["order_id"] = order.Id.ToString(),
                ["order_number"] = order.OrderNumber,
            };
            Guid connectionId;
            string externalId;
            string? shortUrl;
            DateTimeOffset expiresAt;
            if (razorpayKeys is { } keys)
            {
                expiresAt = DateTimeOffset.UtcNow.Add(LinkLifetime);
                RazorpayPaymentLink created;
                try
                {
                    created = await razorpay.CreatePaymentLinkAsync(keys.Credentials, new RazorpayLinkRequest(
                        amount,
                        order.Currency,
                        reference,
                        $"Order {order.OrderNumber.ToUpperInvariant()}",
                        Clip(order.CustomerName, 100),
                        order.CustomerEmail,
                        order.CustomerPhone,
                        expiresAt,
                        metadata), cancellationToken);
                }
                catch (RazorpayApiException exception)
                {
                    return GatewayError(GatewayPayments.Razorpay, exception.Message);
                }

                (connectionId, externalId, shortUrl, expiresAt) = (keys.Connection.Id, created.Id, created.ShortUrl, created.ExpiresAt ?? expiresAt);
            }
            else
            {
                var stripeAccount = stripeKeys!.Value;
                expiresAt = DateTimeOffset.UtcNow.Add(StripeLinkLifetime);
                var (success, cancel) = StripeEndpoints.ReturnUrls(http, configuration);
                StripeCheckoutSession created;
                try
                {
                    created = await stripe.CreateCheckoutSessionAsync(stripeAccount.Credentials, new StripeCheckoutRequest(
                        amount,
                        order.Currency,
                        $"Order {order.OrderNumber.ToUpperInvariant()}",
                        reference,
                        order.CustomerEmail,
                        success,
                        cancel,
                        expiresAt,
                        metadata), cancellationToken);
                }
                catch (StripeApiException exception)
                {
                    return GatewayError(GatewayPayments.Stripe, exception.Message);
                }

                (connectionId, externalId, shortUrl, expiresAt) = (stripeAccount.Connection.Id, created.Id, created.Url, created.ExpiresAt ?? expiresAt);
            }

            Task<GatewayPayments.LinkRow> SaveAsync(NpgsqlTransaction? tx) => GatewayPayments.InsertAsync(
                conn, tx, orgId, orderId, connectionId, provider, GatewayPayments.LinkKind, externalId, shortUrl,
                amount, order.Currency, expiresAt, OrganizationAuthorization.CallerId(user), gatewayLive, cancellationToken);

            // The order may have changed while the gateway answered, and this link asks for the old total.
            await using (var tx = await conn.BeginTransactionAsync(cancellationToken))
            {
                if (await DueNowAsync(conn, tx, orgId, orderId, cancellationToken) == amount)
                {
                    var link = await SaveAsync(tx);
                    await tx.CommitAsync(cancellationToken);
                    return Results.Created($"/api/v1/orders/{orderId}/payment-links/{link.Id}", link.ToDto());
                }
            }

            try
            {
                if (razorpayKeys is { } account)
                {
                    await razorpay.CancelPaymentLinkAsync(account.Credentials, externalId, cancellationToken);
                }
                else
                {
                    await stripe.ExpireCheckoutSessionAsync(stripeKeys!.Value.Credentials, externalId, cancellationToken);
                }
            }
            catch (Exception exception) when (exception is RazorpayApiException or StripeApiException)
            {
                // Still open at the gateway, so staff need to see it to cancel it.
                await SaveAsync(null);
                return Conflict("This order changed while its payment link was being made. Cancel that link, then send a new one.");
            }

            return Conflict("This order changed while its payment link was being made. Send a new link.");
        }).RequirePermission("orders:edit");

        group.MapPost("/{linkId:guid}/refresh", async (
            Guid orderId,
            Guid linkId,
            HttpContext http,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IRazorpayClient razorpay,
            [FromServices] IStripeClient stripe,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            var link = await OrderInScopeAsync(conn, http, orgId, orderId, cancellationToken)
                ? await GatewayPayments.FindAsync(conn, null, orgId, orderId, linkId, cancellationToken)
                : null;
            if (link is null)
            {
                return EndpointHelpers.NotFound("Payment link not found.");
            }

            GatewayState state;
            if (link.Provider == GatewayPayments.Stripe)
            {
                if (await StripeEndpoints.CredentialsAsync(dataSource, secrets, orgId, cancellationToken) is not { } keys)
                {
                    return StripeEndpoints.NotConnected();
                }

                try
                {
                    var session = await stripe.GetCheckoutSessionAsync(keys.Credentials, link.ExternalId, cancellationToken);
                    state = new GatewayState(session.LinkStatus, session.AmountPaid, session.Payments);
                }
                catch (StripeApiException exception)
                {
                    return GatewayError(GatewayPayments.Stripe, exception.Message);
                }
            }
            else
            {
                if (await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, orgId, cancellationToken) is not { } keys)
                {
                    return RazorpayEndpoints.NotConnected();
                }

                try
                {
                    if (link.Kind == GatewayPayments.CheckoutKind)
                    {
                        var remote = await razorpay.GetOrderAsync(keys.Credentials, link.ExternalId, cancellationToken);
                        var payments = await razorpay.GetOrderPaymentsAsync(keys.Credentials, link.ExternalId, cancellationToken);
                        state = new GatewayState(remote.Status == "paid" ? "paid" : link.Status, remote.AmountPaid, [.. GatewayPayments.Captured(payments)]);
                    }
                    else
                    {
                        var remote = await razorpay.GetPaymentLinkAsync(keys.Credentials, link.ExternalId, cancellationToken);
                        state = new GatewayState(remote.Status, remote.AmountPaid, [.. GatewayPayments.Captured(remote.Payments)]);
                    }
                }
                catch (RazorpayApiException exception)
                {
                    return GatewayError(GatewayPayments.Razorpay, exception.Message);
                }
            }

            var (_, saved) = await GatewayPayments.ApplyAndPublishAsync(
                conn, link, state.Status, state.AmountPaid, state.Payments, realtime, cancellationToken);
            return Results.Ok(saved.ToDto());
        }).RequirePermission("orders:view");

        group.MapPost("/{linkId:guid}/cancel", async (
            Guid orderId,
            Guid linkId,
            HttpContext http,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IRazorpayClient razorpay,
            [FromServices] IStripeClient stripe,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            var link = await OrderInScopeAsync(conn, http, orgId, orderId, cancellationToken)
                ? await GatewayPayments.FindAsync(conn, null, orgId, orderId, linkId, cancellationToken)
                : null;
            if (link is null)
            {
                return EndpointHelpers.NotFound("Payment link not found.");
            }

            if (link.Kind != GatewayPayments.LinkKind || link.Status is not ("created" or "partially_paid"))
            {
                return Conflict("Only an unpaid payment link can be cancelled.");
            }

            GatewayState state;
            if (link.Provider == GatewayPayments.Stripe)
            {
                if (await StripeEndpoints.CredentialsAsync(dataSource, secrets, orgId, cancellationToken) is not { } keys)
                {
                    return StripeEndpoints.NotConnected();
                }

                try
                {
                    var session = await stripe.ExpireCheckoutSessionAsync(keys.Credentials, link.ExternalId, cancellationToken);
                    state = new GatewayState(session.Paid ? "paid" : "cancelled", session.AmountPaid, session.Payments);
                }
                catch (StripeApiException exception)
                {
                    return GatewayError(GatewayPayments.Stripe, exception.Message);
                }
            }
            else
            {
                if (await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, orgId, cancellationToken) is not { } keys)
                {
                    return RazorpayEndpoints.NotConnected();
                }

                try
                {
                    var remote = await razorpay.CancelPaymentLinkAsync(keys.Credentials, link.ExternalId, cancellationToken);
                    state = new GatewayState(remote.Status, remote.AmountPaid, [.. GatewayPayments.Captured(remote.Payments)]);
                }
                catch (RazorpayApiException exception)
                {
                    return GatewayError(GatewayPayments.Razorpay, exception.Message);
                }
            }

            var (_, saved) = await GatewayPayments.ApplyAndPublishAsync(
                conn, link, state.Status, state.AmountPaid, state.Payments, realtime, cancellationToken);
            return Results.Ok(saved.ToDto());
        }).RequirePermission("orders:edit");

        return app;
    }

    private static async Task<GatewayPayments.LinkRow?> OpenLinkAsync(
        NpgsqlConnection conn,
        Guid organizationId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select {GatewayPayments.LinkColumns}
            from public.payment_links
            where sales_order_id = @order_id and organization_id = @org_id and kind = 'link'
              and status in ('created', 'partially_paid')
              and (expires_at is null or expires_at > now())
            order by created_at desc
            limit 1
            """, conn);
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? GatewayPayments.ReadLink(reader) : null;
    }

    /// <summary>What's left to pay, with the order held so it can't change until the link is saved. Null when it can't be paid.</summary>
    private static async Task<decimal?> DueNowAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid orderId, CancellationToken cancellationToken)
    {
        await using (var hold = EndpointHelpers.Sql(conn, tx, """
            select 1 from public.sales_orders where id = @order_id and organization_id = @org_id for update
            """))
        {
            hold.Parameters.AddWithValue("order_id", orderId);
            hold.Parameters.AddWithValue("org_id", organizationId);
            await hold.ExecuteScalarAsync(cancellationToken);
        }

        await using var due = EndpointHelpers.Sql(conn, tx, $"""
            select so.total_amount - {OrderPayments.PaidSql("so")}
            from public.sales_orders so
            where so.id = @order_id and so.organization_id = @org_id
              and so.status <> 'cancelled' and so.payment_status not in ('paid', 'refunded', 'voided')
            """);
        due.Parameters.AddWithValue("order_id", orderId);
        due.Parameters.AddWithValue("org_id", organizationId);
        return await due.ExecuteScalarAsync(cancellationToken) as decimal?;
    }

    /// <summary>The order is this farm's and sits in a facility the caller can see.</summary>
    private static async Task<bool> OrderInScopeAsync(
        NpgsqlConnection conn,
        HttpContext http,
        Guid organizationId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "select facility_id from public.sales_orders where id = @order_id and organization_id = @org_id", conn);
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is Guid facilityId
            && (await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false)).Allows(facilityId);
    }

    private static async Task<OrderRow?> LoadOrderAsync(NpgsqlDataSource dataSource, Guid organizationId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand("""
            select so.id, so.facility_id, so.order_number, so.status::text, so.payment_status::text, so.total_amount, so.currency,
                   coalesce(nullif(btrim(c.contact_name), ''), c.name),
                   coalesce(nullif(btrim(so.delivery_email), ''), nullif(btrim(c.email), ''), nullif(btrim(c.billing_email), '')),
                   coalesce(nullif(btrim(so.delivery_phone), ''), nullif(btrim(c.phone), ''))
            from public.sales_orders so
            join public.customers c on c.id = so.customer_id
            where so.id = @order_id and so.organization_id = @org_id
            """, conn);
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new OrderRow(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetDecimal(5),
            reader.GetString(6).Trim(),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9));
    }

    public static IResult GatewayError(string provider, string detail) =>
        Results.Problem(detail, statusCode: StatusCodes.Status502BadGateway, title: $"{GatewayPayments.DisplayName(provider)} error");

    private static IResult Conflict(string detail) => Results.Problem(detail, statusCode: StatusCodes.Status409Conflict, title: "Cannot request payment");

    private static string? Clip(string? value, int max)
    {
        var trimmed = EndpointHelpers.TrimOrNull(value);
        return trimmed is not null && trimmed.Length > max ? trimmed[..max] : trimmed;
    }
}
