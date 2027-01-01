using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Operations;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <summary>Which UPI QR a counter shows: the values of <c>pos_settings.upi_by</c>.</summary>
internal static class PosUpiBy
{
    /// <summary>The brand's own UPI ID. Staff look in their UPI app to see that the money came.</summary>
    public const string Own = "own";

    /// <summary>One that Razorpay makes for each sale and says is paid.</summary>
    public const string Razorpay = "razorpay";

    public static readonly string[] All = [Own, Razorpay];
}

/// <summary>Where a QR is: the values of <c>pos_upi_qrs.status</c>.</summary>
internal static class PosUpiQrStatus
{
    public const string Open = "open";

    /// <summary>The money is there for the sale.</summary>
    public const string Paid = "paid";

    /// <summary>It's over. Money that comes now goes back to the customer.</summary>
    public const string Closed = "closed";
}

/// <param name="SaleId">The sale the device showed it for. It may not be saved.</param>
/// <param name="OrderId">The sale it's on, once that's saved.</param>
/// <param name="RefundStatus">One of <see cref="RefundStates"/>. Null when nothing goes back.</param>
public sealed record PosUpiQr(
    Guid Id,
    Guid OrganizationId,
    Guid SaleId,
    string ExternalId,
    bool GatewayLive,
    decimal Amount,
    string? Content,
    string? ImageUrl,
    string Status,
    DateTimeOffset ExpiresAt,
    string? PaymentId,
    decimal? Fee,
    DateTimeOffset? PaidAt,
    Guid? OrderId,
    string? RefundStatus,
    string? RefundId);

/// <summary>
/// The UPI QRs that Razorpay makes for a counter. Each is for one payment of one exact amount. Razorpay is asked whether it's
/// paid while it's on the screen, and for a day after, in case someone pays late. Money is either on a sale or goes back to the
/// customer: what came for a QR nobody used is sent back without anyone having to notice.
/// </summary>
public sealed class PosUpiQrs(NpgsqlDataSource dataSource, SecretBox secrets, IRazorpayClient razorpay, ILogger<PosUpiQrs> logger)
{
    /// <summary>Razorpay doesn't send back less than this, so a QR is never for less.</summary>
    public const decimal Smallest = 1m;

    private static readonly TimeSpan OpenFor = TimeSpan.FromMinutes(20);

    /// <summary>A payment that started in time can take a moment to finish.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);

    private const string Columns = """
        q.id, q.organization_id, q.sale_id, q.external_id, q.gateway_live, q.amount, q.content, q.image_url, q.status, q.expires_at,
        q.payment_id, q.fee, q.paid_at, q.sales_order_id, q.refund_status, q.refund_id
        """;

    /// <summary>Makes a QR at Razorpay and keeps it. An id that was used before gives the QR it made then.</summary>
    /// <returns>Null when Razorpay isn't connected.</returns>
    /// <exception cref="RazorpayApiException">Razorpay said no or didn't answer, and there's no QR.</exception>
    public async Task<PosUpiQr?> MakeAsync(
        Guid organizationId, Guid deviceId, Guid counterId, Guid id, Guid saleId, decimal amount, string brand, string shop, CancellationToken cancellationToken)
    {
        if (await FindAsync(organizationId, id, cancellationToken) is { } there)
        {
            return there;
        }

        if (await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, organizationId, cancellationToken) is not { } account)
        {
            return null;
        }

        var expiresAt = DateTimeOffset.UtcNow + OpenFor;
        RazorpayQr made;
        try
        {
            made = await razorpay.CreateQrAsync(
                account.Credentials,
                new RazorpayQrRequest(
                    amount, Short(brand), Short($"Sale at {shop}"), expiresAt,
                    new Dictionary<string, string> { ["pos_qr"] = id.ToString(), ["pos_sale"] = saleId.ToString() }),
                cancellationToken);
        }
        catch (JsonException)
        {
            throw new RazorpayApiException("Razorpay sent a QR we couldn't read.");
        }

        if (made.Content is null && made.ImageUrl is null)
        {
            throw new RazorpayApiException("Razorpay sent a QR we couldn't read.");
        }

        // Asked for twice at once, the first one saved is the one that's shown. The other closes by itself, and nobody saw it.
        await using var save = dataSource.CreateCommand("""
            insert into public.pos_upi_qrs (
                id, organization_id, counter_id, device_id, sale_id, external_id, gateway_live, amount, content, image_url, expires_at, check_at)
            values (
                @id, @org_id, @counter_id, @device_id, @sale_id, @external_id, @live, @amount, @content, @image_url, @expires_at,
                now() + interval '1 minute')
            on conflict (id) do nothing
            """);
        save.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("counter_id", NpgsqlDbType.Uuid, counterId)
            .AddTyped("device_id", NpgsqlDbType.Uuid, deviceId)
            .AddTyped("sale_id", NpgsqlDbType.Uuid, saleId)
            .AddTyped("external_id", NpgsqlDbType.Text, made.Id)
            .AddTyped("live", NpgsqlDbType.Boolean, GatewayMode.IsLiveKeyId(account.Credentials.KeyId))
            .AddTyped("amount", NpgsqlDbType.Numeric, amount)
            .AddTyped("content", NpgsqlDbType.Text, made.Content)
            .AddTyped("image_url", NpgsqlDbType.Text, made.ImageUrl)
            .AddTyped("expires_at", NpgsqlDbType.TimestampTz, (made.ExpiresAt ?? expiresAt).ToUniversalTime());
        await save.ExecuteNonQueryAsync(cancellationToken);
        return await FindAsync(organizationId, id, cancellationToken);

        static string Short(string text) => text.Length <= 50 ? text : text[..50].TrimEnd();
    }

    public async Task<PosUpiQr?> FindAsync(Guid organizationId, Guid id, CancellationToken cancellationToken)
    {
        await using var find = dataSource.CreateCommand($"select {Columns} from public.pos_upi_qrs q where q.id = @id and q.organization_id = @org_id");
        find.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        return await ReadAsync(find, cancellationToken);
    }

    /// <summary>
    /// Asks Razorpay about a QR when there's still something to ask, and does what follows from the answer. It's for the device
    /// while it shows the QR, for a sale that's about to be saved, and for the check that runs by itself.
    /// </summary>
    /// <param name="forSale">A sale says this QR paid it. Then money that came late is for that sale, and doesn't go back.</param>
    /// <returns>The QR as it is now. Null when this brand has no such QR.</returns>
    /// <exception cref="RazorpayApiException">Razorpay didn't answer. Nothing changed.</exception>
    public async Task<PosUpiQr?> CheckAsync(Guid organizationId, Guid id, CancellationToken cancellationToken, bool forSale = false)
    {
        if (await FindAsync(organizationId, id, cancellationToken) is not { } qr || qr.Status == PosUpiQrStatus.Paid || qr.OrderId is not null)
        {
            return await FindAsync(organizationId, id, cancellationToken);
        }

        if (qr.PaymentId is null)
        {
            qr = await LookForPaymentAsync(qr, forSale, cancellationToken);
        }

        if (qr is { Status: PosUpiQrStatus.Open } && qr.ExpiresAt + Grace < DateTimeOffset.UtcNow)
        {
            qr = await CloseRowAsync(qr, cancellationToken);
        }

        return !forSale && qr.RefundStatus is RefundStates.Waiting or RefundStates.OnItsWay ? await SendBackAsync(qr, cancellationToken) : qr;
    }

    /// <summary>
    /// Staff don't want it any more. Nobody can pay it after this, and if the customer just did, that's the answer: paid.
    /// </summary>
    /// <exception cref="RazorpayApiException">Razorpay didn't answer, so it may still be paid. It stays open.</exception>
    public async Task<PosUpiQr?> CloseAsync(Guid organizationId, Guid id, CancellationToken cancellationToken)
    {
        if (await FindAsync(organizationId, id, cancellationToken) is not { Status: PosUpiQrStatus.Open } qr)
        {
            return await FindAsync(organizationId, id, cancellationToken);
        }

        if (await KeysAsync(organizationId, cancellationToken) is { } keys)
        {
            try
            {
                await razorpay.CloseQrAsync(keys, qr.ExternalId, cancellationToken);
            }
            catch (RazorpayApiException exception) when (GatewayRefunds.IsRefusal(exception))
            {
                // It closes by itself once it's paid or too old. What matters is whether it's paid.
                logger.LogInformation(exception, "Razorpay didn't close POS QR {QrId}.", id);
            }
            catch (JsonException)
            {
                // It did answer.
            }

            qr = await LookForPaymentAsync(qr, forSale: false, cancellationToken);
        }

        return qr.Status == PosUpiQrStatus.Open ? await CloseRowAsync(qr, cancellationToken) : qr;
    }

    /// <summary>
    /// The money came, and staff took it off the bill. It goes back to the customer. When Razorpay clearly says no, it's still
    /// on the bill.
    /// </summary>
    /// <returns>The QR as it is now, and Razorpay's words when it said no.</returns>
    public async Task<(PosUpiQr? Qr, string? Refused)> GiveBackAsync(Guid organizationId, Guid id, CancellationToken cancellationToken)
    {
        await using (var take = dataSource.CreateCommand($"""
            update public.pos_upi_qrs q
            set status = '{PosUpiQrStatus.Closed}', refund_status = '{RefundStates.Waiting}', check_at = now() + interval '1 minute'
            where q.id = @id and q.organization_id = @org_id and q.status = '{PosUpiQrStatus.Paid}' and q.sales_order_id is null
            """))
        {
            take.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
            await take.ExecuteNonQueryAsync(cancellationToken);
        }

        // From here it's finished even if the device stops listening.
        if (await FindAsync(organizationId, id, CancellationToken.None) is not { RefundStatus: RefundStates.Waiting } qr)
        {
            return (await FindAsync(organizationId, id, CancellationToken.None), null);
        }

        try
        {
            return (await SendBackAsync(qr, CancellationToken.None, whenRefused: PosUpiQrStatus.Paid), null);
        }
        catch (RazorpayApiException exception) when (GatewayRefunds.IsRefusal(exception))
        {
            return (await FindAsync(organizationId, id, CancellationToken.None), exception.Message);
        }
        catch (RazorpayApiException exception)
        {
            // It may have it. The check that runs by itself looks for it before it asks again.
            logger.LogWarning(exception, "No clear answer from Razorpay for the money of POS QR {QrId}.", id);
            return (qr, null);
        }
    }

    /// <summary>A payment Razorpay tells us about. It's kept once, whoever hears of it first.</summary>
    /// <param name="forSale">See <see cref="CheckAsync"/>.</param>
    internal static async Task SavePaymentAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        string externalId,
        RazorpayPayment payment,
        CancellationToken cancellationToken,
        bool forSale = false)
    {
        if (payment.Status != "captured")
        {
            return;
        }

        await using var save = new NpgsqlCommand($"""
            update public.pos_upi_qrs q
            set payment_id = @payment_id, fee = @fee, paid_at = now(),
                status = case when q.status = '{PosUpiQrStatus.Open}' or q.sales_order_id is not null or @for_sale
                              then '{PosUpiQrStatus.Paid}' else q.status end,
                refund_status = case when q.status = '{PosUpiQrStatus.Open}' or q.sales_order_id is not null or @for_sale
                                     then null else '{RefundStates.Waiting}' end,
                check_at = case when q.status = '{PosUpiQrStatus.Open}' or q.sales_order_id is not null or @for_sale then null else now() end
            where q.external_id = @external_id and q.organization_id = @org_id and q.payment_id is null and q.amount = @amount
            """, conn, tx);
        save.Parameters
            .AddTyped("payment_id", NpgsqlDbType.Text, payment.Id)
            .AddTyped("fee", NpgsqlDbType.Numeric, payment.Fee)
            .AddTyped("amount", NpgsqlDbType.Numeric, payment.Amount)
            .AddTyped("for_sale", NpgsqlDbType.Boolean, forSale)
            .AddTyped("external_id", NpgsqlDbType.Text, externalId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await save.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Puts the money of a paid QR on the sale that's being saved. Two sales can't have the same money, and nobody can send it
    /// back meanwhile.
    /// </summary>
    /// <returns>Null when there's no such money: it isn't paid, it's another amount, or it's on another sale.</returns>
    internal static async Task<PosUpiQr?> TakeAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid id, Guid orderId, decimal amount, CancellationToken cancellationToken)
    {
        await using var take = EndpointHelpers.Sql(conn, tx, $"""
            update public.pos_upi_qrs q set sales_order_id = @order_id, check_at = null
            where q.id = @id and q.organization_id = @org_id and q.status = '{PosUpiQrStatus.Paid}' and q.sales_order_id is null and q.amount = @amount
            returning {Columns}
            """);
        take.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("order_id", NpgsqlDbType.Uuid, orderId)
            .AddTyped("amount", NpgsqlDbType.Numeric, amount);
        return await ReadAsync(take, cancellationToken);
    }

    /// <summary>
    /// The sale is saved. A QR it said was paid, and that Razorpay hadn't shown as paid, stays with it, so money that comes late
    /// isn't sent back. Money on any other QR made for it goes back.
    /// </summary>
    internal static async Task FinishSaleAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid orderId, Guid[] unseen, CancellationToken cancellationToken)
    {
        await using var finish = EndpointHelpers.Sql(conn, tx, $"""
            update public.pos_upi_qrs q
            set status = '{PosUpiQrStatus.Closed}', sales_order_id = @order_id, check_at = null
            where q.id = any(@unseen) and q.organization_id = @org_id and q.payment_id is null and q.sales_order_id is null;

            update public.pos_upi_qrs q
            set status = '{PosUpiQrStatus.Closed}', refund_status = case when q.payment_id is not null then '{RefundStates.Waiting}' end, check_at = now()
            where q.sale_id = @order_id and q.organization_id = @org_id and q.sales_order_id is null and q.status <> '{PosUpiQrStatus.Closed}';
            """);
        finish.Parameters
            .AddTyped("order_id", NpgsqlDbType.Uuid, orderId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("unseen", NpgsqlDbType.Array | NpgsqlDbType.Uuid, unseen);
        await finish.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The QRs the database says it's time to ask about.</summary>
    public async Task<int> CheckDueAsync(CancellationToken cancellationToken)
    {
        var due = new List<(Guid Id, Guid OrganizationId)>();
        await using (var claim = dataSource.CreateCommand("select qr_id, organization_id from private.claim_pos_upi_qr_checks()"))
        {
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                due.Add((reader.GetGuid(0), reader.GetGuid(1)));
            }
        }

        foreach (var (id, organizationId) in due)
        {
            try
            {
                await CheckAsync(organizationId, id, cancellationToken);
            }
            catch (RazorpayApiException exception)
            {
                logger.LogWarning(exception, "Razorpay couldn't say about POS QR {QrId}. It's asked again later.", id);
            }
        }

        return due.Count;
    }

    private async Task<PosUpiQr> LookForPaymentAsync(PosUpiQr qr, bool forSale, CancellationToken cancellationToken)
    {
        if (await KeysAsync(qr.OrganizationId, cancellationToken) is not { } keys)
        {
            return qr;
        }

        IReadOnlyList<RazorpayPayment> payments;
        try
        {
            payments = await razorpay.GetQrPaymentsAsync(keys, qr.ExternalId, cancellationToken);
        }
        catch (JsonException)
        {
            throw new RazorpayApiException("Razorpay sent an answer we couldn't read.");
        }

        if (payments.FirstOrDefault(p => p.Status == "captured") is not { } payment)
        {
            return qr;
        }

        if (payment.Amount != qr.Amount)
        {
            logger.LogError("POS QR {QrId} is for {Amount} and Razorpay says {Paid} was paid on it.", qr.Id, qr.Amount, payment.Amount);
            return qr;
        }

        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            await SavePaymentAsync(conn, null, qr.OrganizationId, qr.ExternalId, payment, cancellationToken, forSale);
        }

        return (await FindAsync(qr.OrganizationId, qr.Id, cancellationToken))!;
    }

    private async Task<PosUpiQr> CloseRowAsync(PosUpiQr qr, CancellationToken cancellationToken)
    {
        await using var close = dataSource.CreateCommand($"""
            update public.pos_upi_qrs q set status = '{PosUpiQrStatus.Closed}', check_at = coalesce(q.check_at, now() + interval '1 minute')
            where q.id = @id and q.organization_id = @org_id and q.status = '{PosUpiQrStatus.Open}'
            """);
        close.Parameters.AddTyped("id", NpgsqlDbType.Uuid, qr.Id).AddTyped("org_id", NpgsqlDbType.Uuid, qr.OrganizationId);
        await close.ExecuteNonQueryAsync(cancellationToken);
        return (await FindAsync(qr.OrganizationId, qr.Id, cancellationToken))!;
    }

    /// <summary>
    /// Sends the money of a QR back, once. Razorpay knows it by our id, and one that may have gone is looked for first. When
    /// Razorpay says no, often because the account is empty today, it's tried again later.
    /// </summary>
    /// <param name="whenRefused">What the QR goes back to when Razorpay says no and staff are waiting for the answer.</param>
    private async Task<PosUpiQr> SendBackAsync(PosUpiQr qr, CancellationToken cancellationToken, string? whenRefused = null)
    {
        if (await KeysAsync(qr.OrganizationId, cancellationToken) is not { } keys)
        {
            return qr;
        }

        RazorpayRefund refund;
        try
        {
            refund = qr.RefundId is { } refundId
                ? await razorpay.GetRefundAsync(keys, refundId, cancellationToken)
                : (await razorpay.GetPaymentRefundsAsync(keys, qr.PaymentId!, cancellationToken)).FirstOrDefault(r => r.OurId == qr.Id)
                    ?? await razorpay.CreateRefundAsync(keys, qr.PaymentId!, qr.Amount, qr.Id, qr.SaleId, cancellationToken);
        }
        catch (JsonException)
        {
            throw new RazorpayApiException("Razorpay sent an answer we couldn't read.");
        }
        catch (RazorpayApiException exception) when (whenRefused is not null && GatewayRefunds.IsRefusal(exception))
        {
            await using var undo = dataSource.CreateCommand("""
                update public.pos_upi_qrs q set status = @status, refund_status = null, check_at = null
                where q.id = @id and q.organization_id = @org_id and q.refund_id is null
                """);
            undo.Parameters
                .AddTyped("status", NpgsqlDbType.Text, whenRefused)
                .AddTyped("id", NpgsqlDbType.Uuid, qr.Id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, qr.OrganizationId);
            await undo.ExecuteNonQueryAsync(CancellationToken.None);
            throw;
        }

        var status = RefundStates.FromRazorpay(refund.Status);
        if (status == RefundStates.Failed)
        {
            logger.LogError("Razorpay couldn't send back the money of POS QR {QrId}. Someone has to look at it in Razorpay.", qr.Id);
        }

        await using var save = dataSource.CreateCommand($"""
            update public.pos_upi_qrs q
            set refund_status = @status, refund_id = @refund_id,
                check_at = case when @status = '{RefundStates.OnItsWay}' then coalesce(q.check_at, now() + interval '1 hour') end
            where q.id = @id and q.organization_id = @org_id and q.status = '{PosUpiQrStatus.Closed}'
            """);
        save.Parameters
            .AddTyped("status", NpgsqlDbType.Text, status)
            .AddTyped("refund_id", NpgsqlDbType.Text, refund.Id)
            .AddTyped("id", NpgsqlDbType.Uuid, qr.Id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, qr.OrganizationId);
        await save.ExecuteNonQueryAsync(CancellationToken.None);
        return (await FindAsync(qr.OrganizationId, qr.Id, CancellationToken.None))!;
    }

    private async Task<RazorpayCredentials?> KeysAsync(Guid organizationId, CancellationToken cancellationToken) =>
        (await RazorpayEndpoints.CredentialsAsync(dataSource, secrets, organizationId, cancellationToken))?.Credentials;

    private static async Task<PosUpiQr?> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        return new PosUpiQr(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetString(3),
            reader.GetBoolean(4),
            reader.GetDecimal(5),
            Text(6),
            Text(7),
            reader.GetString(8),
            reader.GetFieldValue<DateTimeOffset>(9),
            Text(10),
            reader.IsDBNull(11) ? null : reader.GetDecimal(11),
            reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
            reader.IsDBNull(13) ? null : reader.GetGuid(13),
            Text(14),
            Text(15));
    }
}

/// <summary>
/// Asks Razorpay about QRs that no device is asking about any more: someone may have paid one after staff left it, and money
/// may be on its way back.
/// </summary>
public sealed class PosUpiQrWorker(
    ILogger<PosUpiQrWorker> logger,
    IServiceScopeFactory scopeFactory,
    WorkerHeartbeats heartbeats) : BackgroundService
{
    private const string Name = "POS UPI QRs";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        heartbeats.Expect(Name, Interval * 10);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<PosUpiQrs>().CheckDueAsync(stoppingToken).ConfigureAwait(false);
                heartbeats.Succeeded(Name);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                heartbeats.Failed(Name);
                logger.LogError(exception, "Checking POS QRs with Razorpay failed.");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
