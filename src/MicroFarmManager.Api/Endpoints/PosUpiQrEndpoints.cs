using System.Security.Claims;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The Razorpay QR on a POS device: make one for a sale, ask whether it's paid, stop it, and give its money back. What happens
/// to the money is in <see cref="PosUpiQrs"/>.
/// </summary>
public static class PosUpiQrEndpoints
{
    public static IEndpointRouteBuilder MapPosUpiQrEndpoints(this IEndpointRouteBuilder app)
    {
        var device = app.MapGroup($"{PosDevices.Path}/upi-qrs").RequireAuthorization(PosDevices.Policy).RequirePosSwitchedOn();
        device.MapPost("/", MakeAsync).WithName("MakePosUpiQr").Produces<PosUpiQrResponse>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        device.MapGet("/{id:guid}", GetAsync).WithName("CheckPosUpiQr").Produces<PosUpiQrResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        device.MapPost("/{id:guid}/close", CloseAsync).WithName("ClosePosUpiQr").Produces<PosUpiQrResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        device.MapPost("/{id:guid}/refund", GiveBackAsync).WithName("GiveBackPosUpiQr").Produces<PosUpiQrResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }

    private static async Task<IResult> MakeAsync(
        PosUpiQrRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] PosUpiQrs qrs,
        CancellationToken cancellationToken)
    {
        if (request.Id == Guid.Empty || request.SaleId == Guid.Empty)
        {
            return EndpointHelpers.Invalid(nameof(request.Id), "The QR and its sale need an id.");
        }

        if (request.Amount is not { } amount || amount < PosUpiQrs.Smallest || amount > PosSales.MostMoney || decimal.Round(amount, 2) != amount)
        {
            return EndpointHelpers.Invalid(nameof(request.Amount), "A Razorpay QR is for 1 rupee or more.");
        }

        var (deviceId, counterId) = PosDevices.Of(user);
        PosShop? shop;
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            shop = (await PosShop.LoadAsync(conn, null, tenant.FarmId.Value, counterId, cancellationToken)).SingleOrDefault();
        }

        if (shop is null)
        {
            return Results.Unauthorized();
        }

        if (!shop.UsesRazorpayQr)
        {
            return Off();
        }

        PosUpiQr? qr;
        try
        {
            qr = await qrs.MakeAsync(
                shop.OrganizationId, deviceId, counterId, request.Id, request.SaleId, amount, shop.Brand, shop.ShopName, cancellationToken);
        }
        catch (RazorpayApiException exception) when (GatewayRefunds.IsRefusal(exception))
        {
            return PosProblems.Conflict("qr_refused", "Razorpay couldn't make the QR", WhyRefused(exception.Message));
        }
        catch (RazorpayApiException)
        {
            return NoAnswer();
        }

        return qr is null ? Off()
            : qr.SaleId != request.SaleId || qr.Amount != amount
                ? PosProblems.Conflict("qr_id", "Make the QR again", "That QR id is already used.")
                : Results.Ok(Of(qr));
    }

    /// <summary>The device asks this every few seconds while the QR is on the screen.</summary>
    private static async Task<IResult> GetAsync(
        Guid id, [FromServices] ITenantContext tenant, [FromServices] PosUpiQrs qrs, CancellationToken cancellationToken)
    {
        try
        {
            return Answer(await qrs.CheckAsync(tenant.FarmId.Value, id, cancellationToken));
        }
        catch (RazorpayApiException)
        {
            // It asks again in a moment. Razorpay may have told us meanwhile.
            return Answer(await qrs.FindAsync(tenant.FarmId.Value, id, cancellationToken));
        }
    }

    private static async Task<IResult> CloseAsync(
        Guid id, [FromServices] ITenantContext tenant, [FromServices] PosUpiQrs qrs, CancellationToken cancellationToken)
    {
        try
        {
            return Answer(await qrs.CloseAsync(tenant.FarmId.Value, id, cancellationToken));
        }
        catch (RazorpayApiException)
        {
            return NoAnswer();
        }
    }

    private static async Task<IResult> GiveBackAsync(
        Guid id, [FromServices] ITenantContext tenant, [FromServices] PosUpiQrs qrs, CancellationToken cancellationToken)
    {
        var (qr, refused) = await qrs.GiveBackAsync(tenant.FarmId.Value, id, cancellationToken);
        return refused is not null
            ? PosProblems.Conflict("refund_refused", "Razorpay couldn't send it back", $"{refused} Finish this sale, then return it.")
            : qr?.OrderId is not null
                ? PosProblems.Conflict("qr_used", "It's on a bill", "This payment is on a bill already. Give it back under Returns.")
                : Answer(qr);
    }

    /// <summary>What Razorpay says to an account it hasn't switched QR codes on for would mean nothing to anyone in a shop.</summary>
    private static string WhyRefused(string message) =>
        message.Contains("requested URL was not found", StringComparison.OrdinalIgnoreCase)
            ? "Razorpay hasn't switched on QR codes for this account. The owner can ask Razorpay for them."
            : message;

    internal static IResult NoAnswer() =>
        PosProblems.NotNow("razorpay_no_answer", "Razorpay didn't answer", "Razorpay didn't answer. Try again in a moment.");

    private static IResult Off() =>
        PosProblems.Conflict("razorpay_off", "No Razorpay QR here", "This shop doesn't use Razorpay QRs any more.");

    private static IResult Answer(PosUpiQr? qr) => qr is null ? EndpointHelpers.NotFound("That QR isn't there.") : Results.Ok(Of(qr));

    private static PosUpiQrResponse Of(PosUpiQr qr) => new(
        qr.Id, qr.Amount, qr.Status, qr.Content, qr.ImageUrl, qr.ExpiresAt, qr.RefundStatus);
}

/// <param name="Id">Made by the device. Asking again with it gives the same QR.</param>
/// <param name="SaleId">The id the device has given the sale.</param>
/// <param name="Amount">What the customer pays with it, which can be a part of the bill.</param>
public sealed record PosUpiQrRequest(Guid Id, Guid SaleId, decimal? Amount);

/// <param name="Status">open while it can be paid, paid, or closed.</param>
/// <param name="Content">What to draw. Null when there's only Razorpay's picture.</param>
/// <param name="ImageUrl">Razorpay's picture of it.</param>
/// <param name="RefundStatus">waiting, on_its_way, refunded or failed, when its money goes back. Null when nothing does.</param>
public sealed record PosUpiQrResponse(
    Guid Id, decimal Amount, string Status, string? Content, string? ImageUrl, DateTimeOffset ExpiresAt, string? RefundStatus);
