using System.Security.Claims;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Returns at the counter, on the device. Somebody has to have entered their PIN to look at a sale, and it takes a manager to
/// give money back. What's returned is in <see cref="PosReturns"/>.
/// </summary>
public static class PosReturnEndpoints
{
    public static IEndpointRouteBuilder MapPosReturnEndpoints(this IEndpointRouteBuilder app)
    {
        var device = app.MapGroup($"{PosDevices.Path}/returns").RequireAuthorization(PosDevices.Policy).RequirePosSwitchedOn();
        device.MapGet("/bills", FindAsync).WithName("FindPosBills").Produces<List<PosSoldBill>>();
        device.MapGet("/bills/{saleId:guid}", GetAsync).WithName("GetPosBillToReturn").Produces<PosReturnBill>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        device.MapPost("/", ReturnAsync).WithName("ReturnAtPos").Produces<PosReturnResponse>();
        return app;
    }

    private static Task<IResult> FindAsync(
        Guid unlockId,
        string? number,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        LookAsync(unlockId, user, tenant, dataSource, async (conn, tx, orgId, counterId) =>
            Results.Ok(await PosReturns.FindAsync(conn, tx, orgId, counterId, number, cancellationToken)), cancellationToken);

    private static Task<IResult> GetAsync(
        Guid saleId,
        Guid unlockId,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        LookAsync(unlockId, user, tenant, dataSource, async (conn, tx, orgId, _) =>
            await PosReturns.LoadBillAsync(conn, tx, orgId, saleId, cancellationToken) is { } bill
                ? Results.Ok(bill)
                : EndpointHelpers.NotFound("That sale isn't there."), cancellationToken);

    /// <summary>Nobody reads what was sold on a device that's locked.</summary>
    private static Task<IResult> LookAsync(
        Guid unlockId,
        ClaimsPrincipal user,
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        Func<NpgsqlConnection, NpgsqlTransaction, Guid, Guid, Task<IResult>> look,
        CancellationToken cancellationToken)
    {
        var (deviceId, counterId) = PosDevices.Of(user);
        var orgId = tenant.FarmId.Value;
        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, null, async (conn, tx) =>
            await PosSales.SellerAsync(conn, tx, orgId, deviceId, unlockId, PosEndpoints.LongestUnlockHours, cancellationToken) is null
                ? PosProblems.Refused("locked", "The POS is locked", "Enter your PIN again.")
                : await look(conn, tx, orgId, counterId), cancellationToken);
    }

    private static async Task<IResult> ReturnAsync(
        PosReturnRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IRealtimeEventService realtime,
        [FromServices] ILoggerFactory logs,
        CancellationToken cancellationToken)
    {
        if (PosReturns.Check(request) is { } bad)
        {
            return bad;
        }

        var (deviceId, counterId) = PosDevices.Of(user);
        var orgId = tenant.FarmId.Value;
        Guid? facilityId = null;
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, null, async (conn, tx) =>
        {
            var (problem, newAt) = await PosReturns.MakeAsync(
                conn, tx, orgId, deviceId, counterId, PosEndpoints.LongestUnlockHours, request, cancellationToken);
            facilityId = newAt;
            return problem ?? Results.Ok();
        }, cancellationToken);
        if (!EndpointHelpers.IsSuccess(saved))
        {
            return saved;
        }

        // The money is given back by now, so its credit note can't refuse it. One that was missed is made when it's sent again.
        await OrderBills.FollowAsync(dataSource, logs.CreateLogger("OrderBills"), orgId, request.SaleId, null, OrderBills.ItemsRefunded);
        if (facilityId is { } facility)
        {
            OrderEndpoints.PublishOrder(realtime, orgId, OrderEndpoints.OrderUpdated, request.SaleId, facility);
            var payments = await OrderPayments.LoadSummaryAsync(dataSource, orgId, request.SaleId, CancellationToken.None);
            GatewayRefunds.Publish(realtime, orgId, request.SaleId, payments?.PaymentStatus);
        }

        await using var conn = await dataSource.OpenConnectionAsync(CancellationToken.None);
        return Results.Ok(await PosReturns.LoadAsync(conn, orgId, request.Id, CancellationToken.None));
    }
}
