using System.Security.Claims;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Our own team's pages: every brand, what it sold online, what it comes to and its price. Nothing here says who a brand's
/// customers are.
/// </summary>
public static class PlatformBrandEndpoints
{
    private const decimal MaxAmount = 10_000_000m;
    private const int MaxReason = 300;

    public static IEndpointRouteBuilder MapPlatformBrandEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/admin/brands").RequirePlatformTeam();
        group.MapGet("/", ListAsync).WithName("ListPlatformBrands").Produces<PlatformBrandsResponse>();
        group.MapGet("/{id:guid}", GetAsync).WithName("GetPlatformBrand")
            .Produces<PlatformBrandResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPut("/{id:guid}/price", SetPriceAsync).WithName("SetPlatformBrandPrice")
            .Produces<PlatformBrandResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status404NotFound);
        group.MapDelete("/{id:guid}/price/next", CancelNextPriceAsync).WithName("CancelPlatformBrandNextPrice")
            .Produces<PlatformBrandResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPut("/{id:guid}/start", SetStartAsync).WithName("SetPlatformBrandStart")
            .Produces<PlatformBrandResponse>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        group.MapGet("/{id:guid}/orders", ListOrdersAsync).WithName("ListPlatformBrandOrders")
            .Produces<BrandPlanOrdersResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status404NotFound);
        return app;
    }

    private static async Task<IResult> ListAsync(
        [FromServices] NpgsqlDataSource dataSource, [FromServices] ILoggerFactory logs, CancellationToken cancellationToken)
    {
        var log = logs.CreateLogger(nameof(PlatformFees));
        await PlatformFees.CloseDueAsync(
            dataSource, (id, exception) => log.LogError(exception, "Working out a month for {Organization} failed.", id), cancellationToken);
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await BillNotices.MakeDueAsync(conn, null, null, cancellationToken);
        var brands = await PlatformFees.AllAsync(conn, null, cancellationToken);
        var sales = await PlatformFees.SalesAsync(conn, null, brands, cancellationToken);
        var bills = await PlatformBills.OpenAsync(conn, cancellationToken);
        var paused = await BrandPauses.AllAsync(conn, cancellationToken);
        return Results.Ok(new PlatformBrandsResponse(
            [.. brands.Select(b => RowOf(
                b, sales.GetValueOrDefault(b.OrganizationId, FeeSales.None), [.. bills[b.OrganizationId]], paused.Contains(b.OrganizationId)))],
            await PlatformBills.DetailsAsync(conn, null, cancellationToken) is not null));
    }

    internal static Task<IResult> GetAsync(
        Guid id, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        EndpointHelpers.ExecuteAsCallerAsync(
            dataSource, OrganizationAuthorization.CallerId(user), (conn, tx) => BrandAsync(conn, tx, id, cancellationToken), cancellationToken);

    /// <summary>
    /// A brand that has agreed gets a new price from the next month, so a month never has two and never changes once it began.
    /// Before that there's nothing to protect, and its owner agrees to the new one.
    /// </summary>
    private static Task<IResult> SetPriceAsync(
        Guid id, SetBrandPriceRequest request, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        ChangeAsync(dataSource, user, id, async (conn, tx, brand, userId) =>
        {
            var errors = new Dictionary<string, string[]>();
            foreach (var (field, amount) in new[] { (nameof(request.MinimumAmount), request.MinimumAmount), (nameof(request.MaximumAmount), request.MaximumAmount) })
            {
                if (amount is null or < 0 or > MaxAmount || amount != Math.Round(amount.Value, 2))
                {
                    errors[field] = ["Type an amount in rupees."];
                }
            }

            if (errors.Count == 0 && request.MaximumAmount < request.MinimumAmount)
            {
                errors[nameof(request.MaximumAmount)] = ["The maximum can't be less than the minimum."];
            }

            var reason = EndpointHelpers.TrimOrNull(request.Reason);
            if (reason?.Length > MaxReason)
            {
                errors[nameof(request.Reason)] = [$"Keep it to {MaxReason} letters."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var price = brand.Price with { MinimumAmount = request.MinimumAmount!.Value, MaximumAmount = request.MaximumAmount!.Value };
            var from = brand.AgreedAt is null ? brand.Month : brand.Month.AddMonths(1);
            if (price == brand.Next || (price == brand.Price && (brand.AgreedAt is null || brand.Next is null)))
            {
                return null;
            }

            await CancelFromAsync(conn, tx, id, brand.AgreedAt is null ? null : from, userId, cancellationToken);
            if (price == brand.Price && brand.AgreedAt is not null)
            {
                // Back to what it is today: taking the coming one away is all it needs.
                return null;
            }

            await using var add = EndpointHelpers.Sql(conn, tx, """
                insert into public.platform_fee_prices (organization_id, starts_on, rate_percent, minimum_amount, maximum_amount, reason, set_by)
                values (@org_id, @from, @rate, @minimum, @maximum, @reason, @user_id)
                """);
            add.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, id)
                .AddTyped("from", NpgsqlDbType.Date, from)
                .AddTyped("rate", NpgsqlDbType.Numeric, price.RatePercent)
                .AddTyped("minimum", NpgsqlDbType.Numeric, price.MinimumAmount)
                .AddTyped("maximum", NpgsqlDbType.Numeric, price.MaximumAmount)
                .AddTyped("reason", NpgsqlDbType.Text, reason)
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId);
            await add.ExecuteNonQueryAsync(cancellationToken);
            return null;
        }, cancellationToken);

    private static Task<IResult> CancelNextPriceAsync(
        Guid id, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        ChangeAsync(dataSource, user, id, async (conn, tx, brand, userId) =>
        {
            await CancelFromAsync(conn, tx, id, brand.Month.AddMonths(1), userId, cancellationToken);
            return null;
        }, cancellationToken);

    /// <summary>Takes back the prices that start in a month or later, or every one.</summary>
    private static async Task CancelFromAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, DateOnly? from, Guid? userId, CancellationToken cancellationToken)
    {
        await using var cancel = EndpointHelpers.Sql(conn, tx, """
            update public.platform_fee_prices set cancelled_at = now(), cancelled_by = @user_id
            where organization_id = @org_id and cancelled_at is null and (@from::date is null or starts_on >= @from)
            """);
        cancel.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, id).AddTyped("user_id", NpgsqlDbType.Uuid, userId).AddTyped("from", NpgsqlDbType.Date, from);
        await cancel.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The first day that counts. Left empty, it's the day of the first paid order again.</summary>
    private static Task<IResult> SetStartAsync(
        Guid id, SetBrandStartRequest request, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        ChangeAsync(dataSource, user, id, async (conn, tx, brand, userId) =>
        {
            if (brand.AgreedAt is null)
            {
                return Conflict("not_agreed", "Its owner hasn't agreed to the price yet, so nothing can start.");
            }

            if (brand.LastClosed is not null)
            {
                return Conflict("month_over", "Its first month is over, so the day it started stays as it was.");
            }

            await using (var check = EndpointHelpers.Sql(conn, tx, """
                select (a.agreed_at at time zone o.timezone)::date from public.platform_fee_accounts a
                join public.organizations o on o.id = a.organization_id where a.organization_id = @org_id
                """))
            {
                check.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, id);
                await using var reader = await check.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                var agreed = reader.GetFieldValue<DateOnly>(0);
                if (request.StartsOn < agreed)
                {
                    return EndpointHelpers.Invalid(nameof(request.StartsOn), "It can't start before the day its owner agreed.");
                }

                if (request.StartsOn > brand.Today.AddYears(1))
                {
                    return EndpointHelpers.Invalid(nameof(request.StartsOn), "Choose a day in the next year.");
                }
            }

            await using var save = EndpointHelpers.Sql(conn, tx, """
                update public.platform_fee_accounts
                set starts_on = @day, starts_set_at = case when @day::date is null then null else now() end,
                    starts_set_by = case when @day::date is null then null else @user_id end
                where organization_id = @org_id
                """);
            save.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, id)
                .AddTyped("day", NpgsqlDbType.Date, request.StartsOn)
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId);
            await save.ExecuteNonQueryAsync(cancellationToken);
            return null;
        }, cancellationToken);

    private static Task<IResult> ListOrdersAsync(
        Guid id,
        string? month,
        string? show,
        int? limit,
        int? offset,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        BrandPlanEndpoints.OrdersAsync(
            dataSource, OrganizationAuthorization.CallerId(user), id, month, show, limit, offset, cancellationToken);

    /// <summary>Changes one brand while nothing else can, and answers with how it is then.</summary>
    /// <param name="change">Answers why it can't be done, or null when it's done.</param>
    internal static Task<IResult> ChangeAsync(
        NpgsqlDataSource dataSource,
        ClaimsPrincipal user,
        Guid id,
        Func<NpgsqlConnection, NpgsqlTransaction, FeeBrand, Guid?, Task<IResult?>> change,
        CancellationToken cancellationToken)
    {
        var userId = OrganizationAuthorization.CallerId(user);
        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            await PlatformFees.LockAsync(conn, tx, id, cancellationToken);
            if (await PlatformFees.LoadAsync(conn, tx, id, cancellationToken) is not { } brand)
            {
                return EndpointHelpers.NotFound("There's no brand like that.");
            }

            return await change(conn, tx, brand, userId) ?? await BrandAsync(conn, tx, id, cancellationToken);
        }, cancellationToken);
    }

    private static async Task<IResult> BrandAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, CancellationToken cancellationToken)
    {
        if (await PlatformFees.LoadAsync(conn, tx, id, cancellationToken) is not { } brand)
        {
            return EndpointHelpers.NotFound("There's no brand like that.");
        }

        var sales = (await PlatformFees.SalesAsync(conn, tx, [brand], cancellationToken)).GetValueOrDefault(id, FeeSales.None);
        var months = await PlatformFees.MonthsAsync(conn, tx, id, cancellationToken);
        await BillNotices.MakeDueAsync(conn, tx, id, cancellationToken);
        var bills = await PlatformBills.OfAsync(conn, tx, id, cancellationToken);
        var notices = await BillNotices.OfAsync(conn, tx, id, cancellationToken);
        var pause = await BrandPauses.OpenAsync(conn, tx, id, cancellationToken);
        var owner = await OwnerAsync(conn, tx, id, cancellationToken);
        var extras = await PlatformBills.WaitingAsync(conn, tx, id, cancellationToken);
        var prices = new List<PlatformBrandPrice>();
        await using (var load = EndpointHelpers.Sql(conn, tx, """
            select p.starts_on, p.rate_percent, p.minimum_amount, p.maximum_amount, p.reason, p.created_at, p.cancelled_at,
                   coalesce(nullif(btrim(u.email), ''), nullif(btrim(u.phone), ''))
            from public.platform_fee_prices p
            left join auth.users u on u.id = p.set_by
            where p.organization_id = @org_id
            order by p.created_at desc, p.starts_on desc
            """))
        {
            load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, id);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                prices.Add(new(
                    reader.GetFieldValue<DateOnly>(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5), !reader.IsDBNull(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
            }
        }

        return Results.Ok(new PlatformBrandResponse(
            RowOf(brand, sales, bills, pause is not null), brand.AgreedAt, brand.AgreedName, brand.Agreed, brand.StartChosen, brand.LastClosed is null,
            brand.HasStarted ? BrandPlanEndpoints.SoFarOf(brand, sales) : null, BrandPlanEndpoints.NextOf(brand),
            [.. months.Select(BrandPlanEndpoints.PastOf)], prices,
            [.. bills.Select(b => BrandBillEndpoints.RowOf(b, brand.Today))],
            [.. extras.Select(e => new PlatformBrandExtra(e.Id, e.Kind, e.Label, e.Left, e.AddedOn))],
            brand.StopsOn?.AddDays(-1), brand.ResumesOn, brand.Today,
            await PlatformBills.DetailsAsync(conn, tx, cancellationToken) is not null,
            [.. notices.Select(n => new PlatformBrandNotice(n.Kind, BrandPlanEndpoints.Written(n.Month), n.PauseFrom, n.MadeAt, n.EmailedAt))],
            pause is null ? null : new(pause.At, pause.By), owner));
    }

    /// <summary>Who to write to about a bill. An owner who signs in with a phone number comes first, because that number is theirs.</summary>
    private static async Task<PlatformBrandOwner?> OwnerAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(conn, tx, """
            select nullif(btrim(m.display_name), ''), coalesce('+' || nullif(ltrim(btrim(u.phone), '+'), ''), nullif(btrim(o.contact_phone), ''))
            from public.organization_memberships m
            join public.membership_roles mr on mr.membership_id = m.id
            join public.roles r on r.id = mr.role_id and r.code = 'owner'
            join public.organizations o on o.id = m.organization_id
            join auth.users u on u.id = m.user_id
            where m.organization_id = @org_id and m.status = 'active'
            order by nullif(btrim(u.phone), '') is null, m.created_at limit 1
            """);
        load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, id);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1))
            : null;
    }

    /// <param name="bills">Newest first: all of them, or at least the newest and every one that isn't paid.</param>
    private static PlatformBrandRow RowOf(FeeBrand brand, FeeSales sales, IReadOnlyList<PlatformBill> bills, bool isPaused)
    {
        var sum = PlatformFees.SoFar(brand, sales);
        var all = sum.Sold - sum.Returned + sales.ByHand;
        return new(
            brand.OrganizationId, brand.Name,
            brand.AgreedAt is null ? PlatformBrandSteps.NotAgreed
                : brand.IsStopped ? PlatformBrandSteps.Stopped
                : brand.HasStarted ? PlatformBrandSteps.Counting : PlatformBrandSteps.NotStarted,
            brand.StartsOn, brand.Price, BrandPlanEndpoints.Written(brand.Month),
            brand.HasStarted ? sum.Sales : 0m, brand.HasStarted ? sum.Amount : 0m,
            sales.ByHand, all > 0m ? (int)Math.Round(sales.ByHand / all * 100m, MidpointRounding.AwayFromZero) : 0,
            bills.Count > 0 ? BrandBillEndpoints.RowOf(bills[0], brand.Today) : null,
            bills.Count(b => b.StepOn(brand.Today) == BillSteps.Checking),
            bills.Sum(b => b.Left),
            bills.Where(b => b.StepOn(brand.Today) == BillSteps.Late).Sum(b => b.Left),
            bills.Where(b => b.StepOn(brand.Today) == BillSteps.Late).Select(b => brand.Today.DayNumber - b.DueOn.DayNumber).DefaultIfEmpty(0).Max(),
            isPaused, !isPaused && bills.Any(b => b.MayPauseOn(brand.Today)));
    }

    internal static IResult Conflict(string code, string detail) => Results.Problem(
        title: "Can't change that", detail: detail, statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}

internal static class PlatformBrandSteps
{
    public const string NotAgreed = "not_agreed";

    /// <summary>The owner agreed, and there's no paid order yet or its first day is still to come.</summary>
    public const string NotStarted = "not_started";
    public const string Counting = "counting";

    /// <summary>Our team stopped charging it.</summary>
    public const string Stopped = "stopped";
}

public sealed record SetBrandPriceRequest
{
    public decimal? MinimumAmount { get; init; }

    public decimal? MaximumAmount { get; init; }

    /// <summary>For our own list. The brand never sees it.</summary>
    public string? Reason { get; init; }
}

public sealed record SetBrandStartRequest
{
    public DateOnly? StartsOn { get; init; }
}

/// <param name="HasDetails">Our own details are saved. No bill is made before that.</param>
public sealed record PlatformBrandsResponse(IReadOnlyList<PlatformBrandRow> Items, bool HasDetails);

/// <param name="Step">not_agreed, not_started, counting or stopped.</param>
/// <param name="Price">What holds this month, or what its owner is asked to agree to.</param>
/// <param name="Sales">Online sales this month so far, before GST.</param>
/// <param name="Amount">What this month comes to so far, before GST.</param>
/// <param name="ByHand">What staff added themselves in the same days, before GST. It doesn't count.</param>
/// <param name="ByHandPercent">That as a part of everything, so a brand that hides its online sales stands out.</param>
/// <param name="LastBill">Its newest bill.</param>
/// <param name="ToCheck">How many bills it says it paid that our team hasn't looked at.</param>
/// <param name="ToCollect">What's still to pay on all of its bills, late ones too.</param>
/// <param name="Late">The part of that which is past its day.</param>
/// <param name="DaysLate">How many days the oldest of those is late.</param>
/// <param name="IsPaused">Customers can't place online orders with it.</param>
/// <param name="CanPause">Its owner was told a day, that day has come, and the bill still isn't paid.</param>
public sealed record PlatformBrandRow(
    Guid Id,
    string Name,
    string Step,
    DateOnly? StartsOn,
    FeePrice Price,
    string Month,
    decimal Sales,
    decimal Amount,
    decimal ByHand,
    int ByHandPercent,
    BrandBillRow? LastBill,
    int ToCheck,
    decimal ToCollect,
    decimal Late,
    int DaysLate,
    bool IsPaused,
    bool CanPause);

/// <param name="Agreed">The price its owner saw when they agreed.</param>
/// <param name="StartChosen">Our team chose the day it starts.</param>
/// <param name="CanMoveStart">No month is over yet.</param>
/// <param name="Prices">Every price it was given, newest first.</param>
/// <param name="Bills">Every bill, newest first.</param>
/// <param name="Extras">The lines that wait for its next bill, oldest first.</param>
/// <param name="LastDay">The last day that counts, when our team stopped charging it.</param>
/// <param name="ResumesOn">The first day that counts again after that.</param>
/// <param name="HasDetails">Our own details are saved. No bill is made before that.</param>
/// <param name="Notices">What its owner was told about the bills that aren't paid, newest first.</param>
/// <param name="Pause">Null while it takes online orders.</param>
public sealed record PlatformBrandResponse(
    PlatformBrandRow Brand,
    DateTimeOffset? AgreedAt,
    string? AgreedBy,
    FeePrice? Agreed,
    bool StartChosen,
    bool CanMoveStart,
    BrandPlanMonth? ThisMonth,
    BrandPlanNextPrice? NextPrice,
    IReadOnlyList<BrandPlanMonth> Months,
    IReadOnlyList<PlatformBrandPrice> Prices,
    IReadOnlyList<BrandBillRow> Bills,
    IReadOnlyList<PlatformBrandExtra> Extras,
    DateOnly? LastDay,
    DateOnly? ResumesOn,
    DateOnly Today,
    bool HasDetails,
    IReadOnlyList<PlatformBrandNotice> Notices,
    PlatformBrandPause? Pause,
    PlatformBrandOwner? Owner);

/// <param name="Kind">due_soon, late, may_pause, paused or started.</param>
/// <param name="Month">The month of the bill it's about.</param>
/// <param name="PauseFrom">The day it named, for may_pause.</param>
/// <param name="EmailedAt">Null when no email reached anybody.</param>
public sealed record PlatformBrandNotice(string Kind, string Month, DateOnly? PauseFrom, DateTimeOffset MadeAt, DateTimeOffset? EmailedAt);

/// <param name="By">Who on our team paused it.</param>
public sealed record PlatformBrandPause(DateTimeOffset PausedAt, string? By);

/// <param name="Phone">The number they sign in with, or the one in the brand's settings.</param>
public sealed record PlatformBrandOwner(string? Name, string? Phone);

/// <param name="Kind">setup, extra or off.</param>
/// <param name="Left">What no bill has yet, before GST. Never below zero, also for something off.</param>
public sealed record PlatformBrandExtra(Guid Id, string Kind, string Label, decimal Left, DateOnly AddedOn);

/// <param name="StartsOn">The first month it holds for.</param>
/// <param name="IsCancelled">It was taken back or replaced before it was used.</param>
/// <param name="SetBy">Who on our team set it. Null for the usual price.</param>
public sealed record PlatformBrandPrice(
    DateOnly StartsOn,
    decimal RatePercent,
    decimal MinimumAmount,
    decimal MaximumAmount,
    string? Reason,
    DateTimeOffset SetAt,
    bool IsCancelled,
    string? SetBy);
