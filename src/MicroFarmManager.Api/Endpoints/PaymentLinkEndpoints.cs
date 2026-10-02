using System.Security.Claims;
using System.Security.Cryptography;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Razorpay payment links for one sales order. Razorpay texts and emails the
/// link to the customer; the farm can also copy it, check its status or cancel
/// it. Payments arrive by webhook, or by "Check status" when a webhook is late.
/// </summary>
public static class PaymentLinkEndpoints
{
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromDays(7);

    private sealed record OrderRow(
        Guid Id,
        string OrderNumber,
        string Status,
        string PaymentStatus,
        decimal TotalAmount,
        string Currency,
        string? CustomerName,
        string? CustomerEmail,
        string? CustomerPhone);

    public static IEndpointRouteBuilder MapPaymentLinkEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/orders/{orderId:guid}/payment-links").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            Guid orderId,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = new NpgsqlCommand($"""
                select {RazorpayPayments.LinkColumns}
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
                links.Add(RazorpayPayments.ReadLink(reader).ToDto());
            }

            return Results.Ok(links);
        }).RequirePermission("orders:view");

        group.MapPost("/", async (
            Guid orderId,
            ClaimsPrincipal user,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IRazorpayClient razorpay,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var order = await LoadOrderAsync(dataSource, orgId, orderId, cancellationToken);
            if (order is null)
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

            var keys = await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, orgId, cancellationToken);
            if (keys is null)
            {
                return RazorpayEndpoints.NotConnected();
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            var open = await OpenLinkAsync(conn, orgId, orderId, cancellationToken);
            if (open is not null)
            {
                return Results.Ok(open.ToDto());
            }

            var paidSoFar = await PaidSoFarAsync(conn, orgId, orderId, cancellationToken);
            var amount = order.TotalAmount - paidSoFar;
            if (amount < 1m)
            {
                return Conflict("Nothing is left to pay on this order.");
            }

            var expiresAt = DateTimeOffset.UtcNow.Add(LinkLifetime);
            var reference = $"{Clip(order.OrderNumber, 33)}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
            RazorpayPaymentLink created;
            try
            {
                created = await razorpay.CreatePaymentLinkAsync(keys.Value.Credentials, new RazorpayLinkRequest(
                    amount,
                    order.Currency,
                    reference,
                    $"Order {order.OrderNumber}",
                    Clip(order.CustomerName, 100),
                    order.CustomerEmail,
                    order.CustomerPhone,
                    expiresAt,
                    new Dictionary<string, string>
                    {
                        ["order_id"] = order.Id.ToString(),
                        ["order_number"] = order.OrderNumber,
                    }), cancellationToken);
            }
            catch (RazorpayApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Razorpay error");
            }

            var link = await RazorpayPayments.InsertAsync(
                conn, null, orgId, orderId, keys.Value.Connection.Id, RazorpayPayments.LinkKind, created.Id, created.ShortUrl,
                amount, order.Currency, created.ExpiresAt ?? expiresAt, OrganizationAuthorization.CallerId(user), cancellationToken);
            return Results.Created($"/api/v1/orders/{orderId}/payment-links/{link.Id}", link.ToDto());
        }).RequirePermission("orders:edit");

        group.MapPost("/{linkId:guid}/refresh", async (
            Guid orderId,
            Guid linkId,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IRazorpayClient razorpay,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var keys = await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, orgId, cancellationToken);
            if (keys is null)
            {
                return RazorpayEndpoints.NotConnected();
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            var link = await RazorpayPayments.FindAsync(conn, null, orgId, orderId, linkId, cancellationToken);
            if (link is null)
            {
                return EndpointHelpers.NotFound("Payment link not found.");
            }

            string status;
            decimal amountPaid;
            IReadOnlyList<RazorpayPayment> payments;
            try
            {
                if (link.Kind == RazorpayPayments.CheckoutKind)
                {
                    var remote = await razorpay.GetOrderAsync(keys.Value.Credentials, link.ExternalId, cancellationToken);
                    payments = await razorpay.GetOrderPaymentsAsync(keys.Value.Credentials, link.ExternalId, cancellationToken);
                    status = remote.Status == "paid" ? "paid" : link.Status;
                    amountPaid = remote.AmountPaid;
                }
                else
                {
                    var remote = await razorpay.GetPaymentLinkAsync(keys.Value.Credentials, link.ExternalId, cancellationToken);
                    payments = remote.Payments;
                    status = remote.Status;
                    amountPaid = remote.AmountPaid;
                }
            }
            catch (RazorpayApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Razorpay error");
            }

            var saved = await ApplyAndReloadAsync(conn, link, status, amountPaid, payments, realtime, cancellationToken);
            return Results.Ok(saved.ToDto());
        }).RequirePermission("orders:view");

        group.MapPost("/{linkId:guid}/cancel", async (
            Guid orderId,
            Guid linkId,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] SecretBox secrets,
            [FromServices] IRazorpayClient razorpay,
            [FromServices] IRealtimeEventService realtime,
            CancellationToken cancellationToken) =>
        {
            var orgId = tenant.FarmId.Value;
            var keys = await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, orgId, cancellationToken);
            if (keys is null)
            {
                return RazorpayEndpoints.NotConnected();
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            var link = await RazorpayPayments.FindAsync(conn, null, orgId, orderId, linkId, cancellationToken);
            if (link is null)
            {
                return EndpointHelpers.NotFound("Payment link not found.");
            }

            if (link.Kind != RazorpayPayments.LinkKind || link.Status is not ("created" or "partially_paid"))
            {
                return Conflict("Only an unpaid payment link can be cancelled.");
            }

            RazorpayPaymentLink remote;
            try
            {
                remote = await razorpay.CancelPaymentLinkAsync(keys.Value.Credentials, link.ExternalId, cancellationToken);
            }
            catch (RazorpayApiException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Razorpay error");
            }

            var saved = await ApplyAndReloadAsync(conn, link, remote.Status, remote.AmountPaid, remote.Payments, realtime, cancellationToken);
            return Results.Ok(saved.ToDto());
        }).RequirePermission("orders:edit");

        return app;
    }

    private static async Task<RazorpayPayments.LinkRow> ApplyAndReloadAsync(
        NpgsqlConnection conn,
        RazorpayPayments.LinkRow link,
        string status,
        decimal amountPaid,
        IReadOnlyList<RazorpayPayment> payments,
        IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        RazorpayPayments.Outcome outcome;
        RazorpayPayments.LinkRow saved;
        await using (var tx = await conn.BeginTransactionAsync(cancellationToken))
        {
            var locked = await RazorpayPayments.FindByExternalIdAsync(conn, tx, link.OrganizationId, link.ExternalId, cancellationToken) ?? link;
            outcome = await RazorpayPayments.ApplyAsync(conn, tx, locked, status, amountPaid, payments, cancellationToken);
            saved = await RazorpayPayments.FindAsync(conn, tx, link.OrganizationId, link.SalesOrderId, link.Id, cancellationToken) ?? locked;
            await tx.CommitAsync(cancellationToken);
        }

        if (outcome.OrderPaymentStatus is not null || outcome.LinkStatus != link.Status)
        {
            realtime.Publish(link.OrganizationId, RazorpayEndpoints.PaymentEvent, new
            {
                orderId = link.SalesOrderId,
                linkStatus = outcome.LinkStatus,
                paymentStatus = outcome.OrderPaymentStatus,
            });
        }

        return saved;
    }

    private static async Task<RazorpayPayments.LinkRow?> OpenLinkAsync(
        NpgsqlConnection conn,
        Guid organizationId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand($"""
            select {RazorpayPayments.LinkColumns}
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
        return await reader.ReadAsync(cancellationToken) ? RazorpayPayments.ReadLink(reader) : null;
    }

    private static async Task<decimal> PaidSoFarAsync(NpgsqlConnection conn, Guid organizationId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select coalesce(sum(amount_paid), 0)
            from public.payment_links
            where sales_order_id = @order_id and organization_id = @org_id
            """, conn);
        cmd.Parameters.AddWithValue("order_id", orderId);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        return (decimal)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<OrderRow?> LoadOrderAsync(NpgsqlDataSource dataSource, Guid organizationId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand("""
            select so.id, so.order_number, so.status::text, so.payment_status::text, so.total_amount, so.currency,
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
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetDecimal(4),
            reader.GetString(5).Trim(),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8));
    }

    private static IResult Conflict(string detail) => Results.Problem(detail, statusCode: StatusCodes.Status409Conflict, title: "Cannot request payment");

    private static string? Clip(string? value, int max)
    {
        var trimmed = EndpointHelpers.TrimOrNull(value);
        return trimmed is not null && trimmed.Length > max ? trimmed[..max] : trimmed;
    }
}
