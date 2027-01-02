using System.Security.Claims;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Our own team pauses a brand's online orders when a bill is long overdue, and starts them again. Nothing pauses by itself,
/// and not before the day its owner was told about. Paying ends it too, which <see cref="PlatformBillEndpoints"/> does.
/// </summary>
public static class PlatformPauseEndpoints
{
    public static IEndpointRouteBuilder MapPlatformPauseEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/admin/brands/{id:guid}/pause").RequirePlatformTeam();
        group.MapPost("/", PauseAsync).WithName("PausePlatformBrand")
            .Produces<PlatformBrandResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        group.MapDelete("/", EndAsync).WithName("EndPlatformBrandPause")
            .Produces<PlatformBrandResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        return app;
    }

    private static Task<IResult> PauseAsync(
        Guid id, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, [FromServices] OwnerNews news, CancellationToken cancellationToken) =>
        ThenTellAsync(dataSource, user, id, news, async (conn, tx, brand, userId) =>
        {
            if (await BrandPauses.OpenAsync(conn, tx, id, cancellationToken) is not null)
            {
                return null;
            }

            var bills = await PlatformBills.OfAsync(conn, tx, id, cancellationToken);
            if (bills.LastOrDefault(b => b.MayPauseOn(brand.Today)) is not { } oldest)
            {
                return bills.Exists(b => b.IsChecking && b.PauseFrom <= brand.Today)
                    ? PlatformBrandEndpoints.Conflict("checking", "The brand says it paid. Look at that payment first.")
                    : PlatformBrandEndpoints.Conflict("not_yet", "Its owner has to be told a day first, and that day hasn't come.");
            }

            await BrandPauses.StartAsync(conn, tx, oldest, userId, cancellationToken);
            return null;
        }, cancellationToken);

    private static Task<IResult> EndAsync(
        Guid id, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, [FromServices] OwnerNews news, CancellationToken cancellationToken) =>
        ThenTellAsync(dataSource, user, id, news, async (conn, tx, _, userId) =>
        {
            await BrandPauses.EndAsync(conn, tx, id, PauseEnds.Team, userId, cancellationToken);
            return null;
        }, cancellationToken);

    /// <summary>The owner is emailed once it's saved, and the answer says whether that worked.</summary>
    private static async Task<IResult> ThenTellAsync(
        NpgsqlDataSource dataSource, ClaimsPrincipal user, Guid id, OwnerNews news,
        Func<NpgsqlConnection, NpgsqlTransaction, FeeBrand, Guid?, Task<IResult?>> change, CancellationToken cancellationToken)
    {
        var result = await PlatformBrandEndpoints.ChangeAsync(dataSource, user, id, change, cancellationToken);
        return result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK } && await news.SendAsync(id, cancellationToken)
            ? await PlatformBrandEndpoints.GetAsync(id, user, dataSource, cancellationToken)
            : result;
    }
}
