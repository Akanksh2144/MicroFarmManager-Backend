using System.Net;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Application.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <summary>Where the money of one part of a refund is: the values of <c>order_refund_payments.status</c>.</summary>
public static class RefundStates
{
    /// <summary>Saved, and Razorpay hasn't answered. It may have it or not.</summary>
    public const string Waiting = "waiting";
    public const string OnItsWay = "on_its_way";
    public const string Refunded = "refunded";
    public const string Failed = "failed";

    /// <summary>Recorded by hand by mistake.</summary>
    public const string TakenBack = "taken_back";

    public static string FromRazorpay(string status) => status switch
    {
        "processed" => Refunded,
        "failed" => Failed,
        _ => OnItsWay,
    };
}

/// <summary>Whether Razorpay could tell us about a refund.</summary>
public enum RefundLookup
{
    Known,

    /// <summary>It didn't answer. It may in a moment.</summary>
    NotNow,

    /// <summary>It isn't connected, or this isn't the account the customer paid to. Someone has to look there.</summary>
    CantKnow,
}

/// <summary>One part of a refund that Razorpay makes. It is always saved before Razorpay hears about it.</summary>
/// <param name="Id">Our own record. Razorpay knows this try by it, so asking twice makes one refund.</param>
/// <param name="PaymentId">Razorpay's number for the payment it goes back to.</param>
/// <param name="RefundId">Razorpay's number for the refund, once it has one.</param>
public sealed record GatewayRefundPart(
    Guid Id, Guid OrganizationId, Guid OrderId, string Status, decimal Amount, string PaymentId, string? RefundId);

/// <summary>
/// Asks Razorpay for refunds and keeps ours in step with what it says. When an answer doesn't come, the refund
/// stays <see cref="RefundStates.Waiting"/> and is looked for at Razorpay before it's asked for again.
/// </summary>
public sealed class GatewayRefunds(
    NpgsqlDataSource dataSource,
    SecretBox secrets,
    IRazorpayClient razorpay,
    IRealtimeEventService realtime,
    ILogger<GatewayRefunds> logger)
{
    private const string NotConnected = "Razorpay isn't connected, so this refund didn't go. Connect it in Settings and try again.";
    private const string NoReason = "Razorpay couldn't make this refund.";

    /// <summary>Sends a refund that was just saved.</summary>
    public async Task SendAsync(GatewayRefundPart part, CancellationToken cancellationToken)
    {
        if (await KeysAsync(part.OrganizationId, cancellationToken) is not { } keys)
        {
            await SaveAsync(part, RefundStates.Failed, null, NotConnected, cancellationToken);
            return;
        }

        await SendAsync(keys, part, cancellationToken);
    }

    /// <summary>
    /// Asks Razorpay where a refund is. One it never got is sent again, with the same key. Without an answer it stays
    /// as it is, and its money keeps counting as gone, so nobody gives it back a second time on a guess.
    /// </summary>
    public async Task<(string Status, RefundLookup Lookup)> CheckAsync(GatewayRefundPart part, CancellationToken cancellationToken)
    {
        if (await KeysAsync(part.OrganizationId, cancellationToken) is not { } keys)
        {
            return (part.Status, RefundLookup.CantKnow);
        }

        RazorpayRefund? found;
        try
        {
            found = await FindAsync(keys, part, cancellationToken);
        }
        catch (Exception exception) when (exception is RazorpayApiException or JsonException)
        {
            logger.LogWarning(exception, "Razorpay couldn't say where refund {RefundPartId} is.", part.Id);
            // The key stopped working, or the brand has changed its Razorpay account since.
            var isForGood = exception is RazorpayApiException
            {
                Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest or HttpStatusCode.NotFound,
            };
            return (part.Status, isForGood ? RefundLookup.CantKnow : RefundLookup.NotNow);
        }

        if (found is not null)
        {
            return (await SaveAsync(part, RefundStates.FromRazorpay(found.Status), found.Id, null, cancellationToken), RefundLookup.Known);
        }

        return (part.Status == RefundStates.Waiting ? await SendAsync(keys, part, cancellationToken) : part.Status, RefundLookup.Known);
    }

    /// <summary>
    /// Whether one that Razorpay refused went through after all. It's asked before a refund is tried again, so nobody
    /// gets their money back twice. Only a clear no makes a refund fail, so when it can't be asked now, it didn't.
    /// </summary>
    public async Task<bool> WentThroughAsync(GatewayRefundPart part, CancellationToken cancellationToken)
    {
        // With a number of its own, it's a refund Razorpay started and couldn't finish. That's final.
        if (part.RefundId is not null || await KeysAsync(part.OrganizationId, cancellationToken) is not { } keys)
        {
            return false;
        }

        try
        {
            return await FindAsync(keys, part, cancellationToken) is { } found
                && RefundStates.FromRazorpay(found.Status) is not RefundStates.Failed and var status
                && await SaveAsync(part, status, found.Id, null, cancellationToken) == status;
        }
        catch (Exception exception) when (exception is RazorpayApiException or JsonException)
        {
            logger.LogWarning(exception, "Razorpay couldn't say whether refund {RefundPartId} went through.", part.Id);
            return false;
        }
    }

    /// <summary>What a webhook says about a refund: one of ours, or one the brand made in Razorpay itself.</summary>
    public static async Task<(Guid OrderId, string PaymentStatus)?> ApplyAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, RazorpayRefund refund, CancellationToken cancellationToken)
    {
        await using var save = EndpointHelpers.Sql(conn, tx, """
            select order_id, payment_status
            from private.record_gateway_refund(@org_id, @payment_id, @refund_id, @amount, @status, @ours, null)
            where changed
            """);
        save.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("payment_id", NpgsqlDbType.Text, refund.PaymentId)
            .AddTyped("refund_id", NpgsqlDbType.Text, refund.Id)
            .AddTyped("amount", NpgsqlDbType.Numeric, refund.Amount)
            .AddTyped("status", NpgsqlDbType.Text, RefundStates.FromRazorpay(refund.Status))
            .AddTyped("ours", NpgsqlDbType.Uuid, refund.OurId);
        await using var reader = await save.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetGuid(0), reader.GetString(1)) : null;
    }

    public static void Publish(IRealtimeEventService realtime, Guid organizationId, Guid orderId, string? paymentStatus) =>
        realtime.Publish(organizationId, GatewayPayments.PaymentEvent, new { orderId, linkStatus = (string?)null, paymentStatus });

    private async Task<string> SendAsync(RazorpayCredentials keys, GatewayRefundPart part, CancellationToken cancellationToken)
    {
        RazorpayRefund refund;
        try
        {
            refund = await razorpay.CreateRefundAsync(keys, part.PaymentId, part.Amount, part.Id, part.OrderId, cancellationToken);
        }
        catch (RazorpayApiException exception) when (IsRefusal(exception))
        {
            return await SaveAsync(part, RefundStates.Failed, null, exception.Message, cancellationToken);
        }
        catch (Exception exception) when (exception is RazorpayApiException or JsonException)
        {
            // It may have gone through. The next check looks for it before asking again.
            logger.LogWarning(exception, "No clear answer from Razorpay for refund {RefundPartId}.", part.Id);
            return await SaveAsync(part, RefundStates.Waiting, null, null, cancellationToken);
        }

        return await SaveAsync(part, RefundStates.FromRazorpay(refund.Status), refund.Id, null, cancellationToken);
    }

    /// <summary>
    /// Razorpay said no, so no money moves. Not being reached, being too busy, still working on the same request, or
    /// already having a refund with our number isn't a no.
    /// </summary>
    internal static bool IsRefusal(RazorpayApiException exception) =>
        exception.Status is { } status
        && (int)status is >= 400 and < 500
        && status is not (HttpStatusCode.RequestTimeout or HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests)
        && !exception.Message.Contains("in progress", StringComparison.OrdinalIgnoreCase)
        && !exception.Message.Contains("duplicate receipt", StringComparison.OrdinalIgnoreCase);

    private async Task<RazorpayRefund?> FindAsync(RazorpayCredentials keys, GatewayRefundPart part, CancellationToken cancellationToken) =>
        part.RefundId is { } refundId
            ? await razorpay.GetRefundAsync(keys, refundId, cancellationToken)
            : (await razorpay.GetPaymentRefundsAsync(keys, part.PaymentId, cancellationToken)).FirstOrDefault(r => r.OurId == part.Id);

    private async Task<RazorpayCredentials?> KeysAsync(Guid organizationId, CancellationToken cancellationToken) =>
        (await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, organizationId, cancellationToken))?.Credentials;

    private async Task<string> SaveAsync(
        GatewayRefundPart part, string status, string? refundId, string? error, CancellationToken cancellationToken)
    {
        await using var save = dataSource.CreateCommand("""
            select payment_status, changed from private.record_refund_answer(@org_id, @id, @status, @refund_id, @error)
            """);
        save.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, part.OrganizationId)
            .AddTyped("id", NpgsqlDbType.Uuid, part.Id)
            .AddTyped("status", NpgsqlDbType.Text, status)
            .AddTyped("refund_id", NpgsqlDbType.Text, refundId)
            .AddTyped("error", NpgsqlDbType.Text, status == RefundStates.Failed ? error ?? NoReason : null);
        await using var reader = await save.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken) && reader.GetBoolean(1))
        {
            Publish(realtime, part.OrganizationId, part.OrderId, reader.GetString(0));
            return status;
        }

        return part.Status;
    }
}
