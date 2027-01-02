using System.Globalization;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// What a brand pays us: the price its owner agrees to, this month so far, the months that are over, and the orders behind
/// each. Farms have plans of their own, so they get nothing here.
/// </summary>
public static class BrandPlanEndpoints
{
    internal const int MaxPage = 100;
    private const int DefaultPage = 50;

    public static IEndpointRouteBuilder MapBrandPlanEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/brand-plan").RequireAuthorization().RequireActiveMember();
        group.MapGet("/", GetAsync).WithName("GetBrandPlan").RequirePermission("billing:view", "billing:manage")
            .Produces<BrandPlanResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPost("/agree", AgreeAsync).WithName("AgreeToBrandPlan").RequirePermission("billing:manage")
            .Produces<BrandPlanResponse>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        // Everybody in the brand may wonder why no orders come in, so this one isn't only for who sees the bills.
        group.MapGet("/online-orders", OnlineOrdersAsync).WithName("GetBrandOnlineOrders").Produces<BrandOnlineOrdersResponse>();
        group.MapGet("/orders", ListOrdersAsync).WithName("ListBrandPlanOrders").RequirePermission("billing:view", "billing:manage")
            .Produces<BrandPlanOrdersResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status404NotFound);
        return app;
    }

    private static Task<IResult> GetAsync(
        [FromServices] ITenantContext tenant, [FromServices] ICallerContext caller, [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, (conn, tx) =>
            PlanAsync(conn, tx, tenant.FarmId.Value, cancellationToken), cancellationToken);

    private static Task<IResult> OnlineOrdersAsync(
        [FromServices] ITenantContext tenant, [FromServices] ICallerContext caller, [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (conn, tx) =>
            Results.Ok(new BrandOnlineOrdersResponse((await BrandPauses.OpenAsync(conn, tx, tenant.FarmId.Value, cancellationToken))?.At)), cancellationToken);

    private static async Task<IResult> AgreeAsync(
        AgreeToPlanRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (conn, tx) =>
        {
            await PlatformFees.LockAsync(conn, tx, orgId, cancellationToken);
            if (await PlatformFees.LoadAsync(conn, tx, orgId, cancellationToken) is not { } brand)
            {
                return NoPlan();
            }

            if (brand.AgreedAt is null)
            {
                // They agree to what they saw. Our team may have set another price since.
                if (request.RatePercent != brand.Price.RatePercent
                    || request.MinimumAmount != brand.Price.MinimumAmount
                    || request.MaximumAmount != brand.Price.MaximumAmount)
                {
                    return Results.Problem(
                        title: "The price changed",
                        detail: "Your price changed while this page was open. Look at it again before you agree.",
                        statusCode: StatusCodes.Status409Conflict,
                        extensions: new Dictionary<string, object?> { ["code"] = "price_changed" });
                }

                await using var agree = EndpointHelpers.Sql(conn, tx, """
                    insert into public.platform_fee_prices (organization_id, starts_on, rate_percent, minimum_amount, maximum_amount)
                    select @org_id, @month, @rate, @minimum, @maximum where not @has_price;

                    insert into public.platform_fee_accounts (
                        organization_id, agreed_by, agreed_name, agreed_rate_percent, agreed_minimum_amount, agreed_maximum_amount)
                    select @org_id, u.id,
                           left(coalesce(
                               (select nullif(btrim(m.display_name), '') from public.organization_memberships m
                                where m.organization_id = @org_id and m.user_id = u.id and m.status = 'active' limit 1),
                               nullif(btrim(u.email), ''), nullif(btrim(u.phone), ''), 'Owner'), 200),
                           @rate, @minimum, @maximum
                    from auth.users u where u.id = @user_id
                    """);
                agree.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("user_id", NpgsqlDbType.Uuid, caller.UserId)
                    .AddTyped("month", NpgsqlDbType.Date, brand.Month)
                    .AddTyped("has_price", NpgsqlDbType.Boolean, brand.PriceSince is not null)
                    .AddTyped("rate", NpgsqlDbType.Numeric, brand.Price.RatePercent)
                    .AddTyped("minimum", NpgsqlDbType.Numeric, brand.Price.MinimumAmount)
                    .AddTyped("maximum", NpgsqlDbType.Numeric, brand.Price.MaximumAmount);
                await agree.ExecuteNonQueryAsync(cancellationToken);
            }

            return await PlanAsync(conn, tx, orgId, cancellationToken);
        }, cancellationToken);
    }

    private static Task<IResult> ListOrdersAsync(
        string? month,
        string? show,
        int? limit,
        int? offset,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        OrdersAsync(dataSource, caller.UserId, tenant.FarmId.Value, month, show, limit, offset, cancellationToken);

    /// <summary>The orders behind a month, for the brand and for our own team. Nothing in it says who bought.</summary>
    internal static async Task<IResult> OrdersAsync(
        NpgsqlDataSource dataSource, Guid? userId, Guid organizationId, string? month, string? show, int? limit, int? offset,
        CancellationToken cancellationToken)
    {
        DateOnly? first = null;
        if (month is not null)
        {
            if (!DateOnly.TryParseExact($"{month}-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                return EndpointHelpers.Invalid(nameof(month), "Write the month like 2027-04.");
            }

            first = day;
        }

        if (show is not (null or "counted" or "not_counted"))
        {
            return EndpointHelpers.Invalid(nameof(show), "Choose counted or not_counted.");
        }

        if (limit is <= 0 or > MaxPage)
        {
            return EndpointHelpers.Invalid(nameof(limit), $"Limit must be between 1 and {MaxPage}.");
        }

        if (offset is < 0)
        {
            return EndpointHelpers.Invalid(nameof(offset), "Offset can't be negative.");
        }

        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            if (await PlatformFees.LoadAsync(conn, tx, organizationId, cancellationToken) is not { } brand)
            {
                return NoPlan();
            }

            var asked = first ?? brand.Month;
            FeePrice price;
            FeeSum sum;
            if (asked == brand.Month)
            {
                var sales = await PlatformFees.SalesAsync(conn, tx, [brand], cancellationToken);
                (price, sum) = (brand.Price, PlatformFees.SoFar(brand, sales.GetValueOrDefault(organizationId, FeeSales.None)));
            }
            else if ((await PlatformFees.MonthsAsync(conn, tx, organizationId, cancellationToken)).Find(m => m.Month == asked) is { } closed)
            {
                (price, sum) = (closed.Price, closed.Sum);
            }
            else
            {
                return EndpointHelpers.NotFound("Nothing counted in that month.");
            }

            var (rows, counted, notCounted) = await PlatformFees.OrdersAsync(
                conn, tx, brand, asked, show == "not_counted", limit ?? DefaultPage, offset ?? 0, cancellationToken);
            return Results.Ok(new BrandPlanOrdersResponse(
                Written(asked), price.RatePercent, sum.Sales, sum.PercentAmount, sum.CarriedIn, counted, notCounted, rows));
        }, cancellationToken);
    }

    private static async Task<IResult> PlanAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, CancellationToken cancellationToken)
    {
        if (await PlatformFees.LoadAsync(conn, tx, orgId, cancellationToken) is not { } brand)
        {
            return NoPlan();
        }

        var sales = (await PlatformFees.SalesAsync(conn, tx, [brand], cancellationToken)).GetValueOrDefault(orgId, FeeSales.None);
        var months = await PlatformFees.MonthsAsync(conn, tx, orgId, cancellationToken);
        await BillNotices.MakeDueAsync(conn, tx, orgId, cancellationToken);
        var bills = await PlatformBills.OfAsync(conn, tx, orgId, cancellationToken);
        return Results.Ok(new BrandPlanResponse(
            brand.Price, brand.AgreedAt, brand.AgreedName, brand.StartsOn, NextOf(brand),
            brand.HasStarted ? SoFarOf(brand, sales) : null,
            [.. months.Select(PastOf)],
            [.. bills.Select(b => BrandBillEndpoints.RowOf(b, brand.Today))],
            brand.StopsOn?.AddDays(-1), brand.ResumesOn, (await BrandPauses.OpenAsync(conn, tx, orgId, cancellationToken))?.At));
    }

    internal static BrandPlanNextPrice? NextOf(FeeBrand brand) =>
        brand is { Next: { } next, NextFrom: { } from } ? new(from, next.RatePercent, next.MinimumAmount, next.MaximumAmount) : null;

    internal static BrandPlanMonth SoFarOf(FeeBrand brand, FeeSales sales)
    {
        var sum = PlatformFees.SoFar(brand, sales);
        return new(
            Written(brand.Month), brand.StartsOn is { } starts && starts > brand.Month ? starts : brand.Month, brand.Month.AddMonths(1),
            sales.Orders, sum.Sold, sum.Returned, sum.CarriedIn, sum.Sales, brand.Price.RatePercent, sum.PercentAmount, sum.MinimumDue,
            brand.Price.MaximumAmount, sum.Amount,
            FeeMath.DaysThatCount(brand.Month, brand.StartsOn > brand.Month ? brand.StartsOn.Value : brand.Month, brand.DaysOff));
    }

    internal static BrandPlanMonth PastOf(FeeMonth month) => new(
        Written(month.Month), month.From, month.Month.AddMonths(1), month.Orders, month.Sum.Sold, month.Sum.Returned, month.Sum.CarriedIn,
        month.Sum.Sales, month.Price.RatePercent, month.Sum.PercentAmount, month.Sum.MinimumDue, month.Price.MaximumAmount, month.Sum.Amount,
        FeeMath.DaysThatCount(month.Month, month.From, month.DaysOff));

    internal static string Written(DateOnly month) => month.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    internal static IResult NoPlan() => EndpointHelpers.NotFound("This one doesn't pay a part of its online sales.");
}

/// <summary>The price as the owner saw it, so nobody agrees to another one by accident.</summary>
public sealed record AgreeToPlanRequest
{
    public decimal? RatePercent { get; init; }

    public decimal? MinimumAmount { get; init; }

    public decimal? MaximumAmount { get; init; }
}

/// <param name="Price">What holds this month, or what the owner is asked to agree to.</param>
/// <param name="AgreedAt">Null until the owner agrees. Nothing counts before that.</param>
/// <param name="StartsOn">The first day that counts. Null until the first paid order.</param>
/// <param name="NextPrice">A price that starts in a later month.</param>
/// <param name="ThisMonth">Null until it starts.</param>
/// <param name="Months">The months that are over, newest first.</param>
/// <param name="Bills">Our bills, newest first. A month that came to nothing has none.</param>
/// <param name="LastDay">The last day that counts, when our team stopped charging the brand.</param>
/// <param name="ResumesOn">The first day that counts again after that.</param>
/// <param name="PausedAt">When our team paused its online orders because of a bill. Null while it takes them.</param>
public sealed record BrandPlanResponse(
    FeePrice Price,
    DateTimeOffset? AgreedAt,
    string? AgreedBy,
    DateOnly? StartsOn,
    BrandPlanNextPrice? NextPrice,
    BrandPlanMonth? ThisMonth,
    IReadOnlyList<BrandPlanMonth> Months,
    IReadOnlyList<BrandBillRow> Bills,
    DateOnly? LastDay,
    DateOnly? ResumesOn,
    DateTimeOffset? PausedAt);

/// <param name="PausedAt">Null while customers can place online orders.</param>
public sealed record BrandOnlineOrdersResponse(DateTimeOffset? PausedAt);

public sealed record BrandPlanNextPrice(DateOnly StartsOn, decimal RatePercent, decimal MinimumAmount, decimal MaximumAmount);

/// <param name="Month">Such as <c>2027-04</c>.</param>
/// <param name="From">The first day that counts in it.</param>
/// <param name="EndsOn">The first day after it, when it's worked out for good.</param>
/// <param name="Orders">How many orders started to count in it.</param>
/// <param name="Sold">Items only, before GST and after discounts.</param>
/// <param name="Returned">What refunds took off, also from older orders.</param>
/// <param name="CarriedIn">Refunds the month before couldn't take off, as zero or less.</param>
/// <param name="Sales">The online sales it's worked out on.</param>
/// <param name="PercentAmount">The part of them that's ours, before the minimum and maximum.</param>
/// <param name="MinimumAmount">The minimum for the days that count.</param>
/// <param name="Amount">What it comes to, before GST.</param>
/// <param name="Days">How many of its days count.</param>
public sealed record BrandPlanMonth(
    string Month,
    DateOnly From,
    DateOnly EndsOn,
    int Orders,
    decimal Sold,
    decimal Returned,
    decimal CarriedIn,
    decimal Sales,
    decimal RatePercent,
    decimal PercentAmount,
    decimal MinimumAmount,
    decimal MaximumAmount,
    decimal Amount,
    int Days);

/// <param name="Sales">What the counted rows add up to, with what the month before left over.</param>
/// <param name="Counted">How many rows count. A refund has one of its own.</param>
public sealed record BrandPlanOrdersResponse(
    string Month,
    decimal RatePercent,
    decimal Sales,
    decimal PercentAmount,
    decimal CarriedIn,
    int Counted,
    int NotCounted,
    IReadOnlyList<FeeOrder> Items);
