using System.Security.Claims;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The bill of a brand's order. It's made by itself when the order is packed. These are for when that couldn't happen, for
/// a bill that's wrong, and for printing.
/// </summary>
public static partial class OrderEndpoints
{
    private const int MaxBillsToPrint = 200;
    private const int MaxBillReason = 300;

    private static void MapBillRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/bills", BillsToPrintAsync).WithName("GetOrderBills").RequirePermission("orders:view").Produces<List<OrderBillToPrint>>();
        group.MapPost("/{id:guid}/bill", MakeBillAsync).WithName("MakeOrderBill").RequirePermission("orders:fulfill", "bills:manage").WithIdempotency()
            .Produces<OrderBillResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        group.MapPost("/{id:guid}/bill/replace", ReplaceBillAsync).WithName("ReplaceOrderBill").RequirePermission("bills:manage").WithIdempotency()
            .Produces<OrderBillResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
    }

    /// <summary>
    /// Makes the bill of a packed order that has none, dated today. Whoever presses it can give what was missing: the state
    /// it goes to, and the business it's for.
    /// </summary>
    private static async Task<IResult> MakeBillAsync(
        Guid id,
        MakeBillRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (BuyerBusiness.Check(request.BusinessName, request.BusinessGstNumber) is { } wrong)
        {
            return wrong;
        }

        var state = EndpointHelpers.TrimOrNull(request.State);
        if (state is not null && IndianStates.Find(state) is null)
        {
            return EndpointHelpers.Invalid(nameof(request.State), "Pick a state from the list.");
        }

        var canManage = await permissions.HasPermissionAsync("bills:manage", cancellationToken);
        return await ChangeBillAsync(id, user, http, dataSource, tenant, realtime, async (connection, transaction, order) =>
        {
            if (order.Live is not null)
            {
                return Results.Ok();
            }

            if (!order.MakesBills || !order.IsPackedOrLater || order.IsEmpty)
            {
                return CantBill("no_bill", order.IsPackedOrLater ? "This order doesn't get a bill here." : "An order gets its bill when it's packed.");
            }

            // The customer has it, so a bill now is a correction.
            if (order.Status == SalesOrderStatus.Delivered && !canManage)
            {
                return PermissionAuthorizationExtensions.PermissionDenied("bills:manage");
            }

            if (state is not null && order.To.StateCode is null)
            {
                await SaveStateAsync(connection, transaction, order, IndianStates.Find(state)!, cancellationToken);
            }

            return await SaveBusinessAsync(connection, transaction, order, request.BusinessName, request.BusinessGstNumber, cancellationToken)
                ?? await MakeNowAsync(connection, transaction, order, today: false, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>
    /// Cancels a bill that's wrong and makes a new one in the same step, with today's GST rates. Both stay, because GST
    /// wants to see every number that was used.
    /// </summary>
    private static async Task<IResult> ReplaceBillAsync(
        Guid id,
        ReplaceBillRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (EndpointHelpers.TrimOrNull(request.Reason) is not { Length: <= MaxBillReason } reason)
        {
            return EndpointHelpers.Invalid(nameof(request.Reason), $"Say why, in {MaxBillReason} letters or fewer.");
        }

        if (BuyerBusiness.Check(request.BusinessName, request.BusinessGstNumber) is { } wrong)
        {
            return wrong;
        }

        return await ChangeBillAsync(id, user, http, dataSource, tenant, realtime, async (connection, transaction, order) =>
        {
            // Two people replacing it at once would use up two numbers.
            if (order.Live is not { } live || !string.Equals(live.Number, request.Number?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return CantBill("bill_changed", "This order's bill changed meanwhile. Look at it again first.");
            }

            if (WhyKeepBill(order) is { } locked)
            {
                return CantBill(locked, BillLocks.Why(locked));
            }

            return await SaveBusinessAsync(connection, transaction, order, request.BusinessName, request.BusinessGstNumber, cancellationToken)
                ?? (await OrderBills.CancelAsync(connection, transaction, order, reason, cancellationToken)
                    ? await MakeNowAsync(connection, transaction, order, today: true, cancellationToken)
                    : CantBill(BillLocks.Older, BillLocks.Why(BillLocks.Older)));
        }, cancellationToken);
    }

    private static async Task<IResult> ChangeBillAsync(
        Guid id,
        ClaimsPrincipal user,
        HttpContext http,
        NpgsqlDataSource dataSource,
        ITenantContext tenant,
        IRealtimeEventService realtime,
        Func<NpgsqlConnection, NpgsqlTransaction, OrderForBill, Task<IResult>> change,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        OrderForBill? found = null;
        var saved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
        {
            found = await OrderBills.LoadAsync(connection, transaction, orgId, id, cancellationToken);
            return found is null || !scope.Allows(found.FacilityId) ? Results.NotFound() : await change(connection, transaction, found);
        }, cancellationToken);
        if (EndpointHelpers.IsSuccess(saved))
        {
            PublishOrder(realtime, orgId, OrderUpdated, id, found!.FacilityId);
        }

        return saved;
    }

    /// <summary>Reads the order again first, because its state or its buyer may have just been saved.</summary>
    private static async Task<IResult> MakeNowAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, bool today, CancellationToken cancellationToken)
    {
        var now = await OrderBills.LoadAsync(connection, transaction, order.OrganizationId, order.Id, cancellationToken);
        var (bill, problems) = await OrderBills.MakeAsync(connection, transaction, now!, today, cancellationToken);
        return bill is not null
            ? Results.Ok(bill)
            : Results.Problem(
                title: "The bill is waiting",
                detail: "Something is still missing, so there's no bill yet.",
                statusCode: StatusCodes.Status409Conflict,
                extensions: new Dictionary<string, object?> { ["code"] = "bill_waiting", ["problems"] = problems });
    }

    private static async Task SaveStateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, string state, CancellationToken cancellationToken)
    {
        await using var save = EndpointHelpers.Sql(connection, transaction, """
            update public.sales_orders set delivery_state_province = @state, updated_at = now() where id = @id and organization_id = @org_id
            """);
        save.Parameters
            .AddTyped("state", NpgsqlDbType.Varchar, state)
            .AddTyped("id", NpgsqlDbType.Uuid, order.Id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, order.OrganizationId);
        await save.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Who the bill is for. Null leaves it as it is, and empty makes it an ordinary customer's again.</summary>
    private static async Task<IResult?> SaveBusinessAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, string? name, string? gstNumber, CancellationToken cancellationToken)
    {
        if (name is null && gstNumber is null)
        {
            return null;
        }

        await using var save = EndpointHelpers.Sql(connection, transaction, """
            update public.sales_orders set billing_name = @name, billing_tax_identifier = @gst_number, updated_at = now()
            where id = @id and organization_id = @org_id
            """);
        save.Parameters
            .AddTyped("name", NpgsqlDbType.Varchar, EndpointHelpers.TrimOrNull(name))
            .AddTyped("gst_number", NpgsqlDbType.Varchar, BuyerBusiness.Tidy(gstNumber))
            .AddTyped("id", NpgsqlDbType.Uuid, order.Id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, order.OrganizationId);
        await save.ExecuteNonQueryAsync(cancellationToken);
        return null;
    }

    /// <summary>The bills of up to 200 orders, to print. They say who the customer is, because they go in the parcel.</summary>
    private static async Task<IResult> BillsToPrintAsync(
        string? ids,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var wanted = new List<Guid>();
        foreach (var text in (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Guid.TryParse(text, out var id))
            {
                return EndpointHelpers.Invalid(nameof(ids), "Send the ids of the orders, with a comma between them.");
            }

            wanted.Add(id);
        }

        if (wanted.Count is 0 or > MaxBillsToPrint)
        {
            return EndpointHelpers.Invalid(nameof(ids), $"Choose from 1 to {MaxBillsToPrint} orders.");
        }

        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var allowed = new Dictionary<Guid, string>();
        await using (var find = new NpgsqlCommand(
            "select id, order_number, facility_id from public.sales_orders where organization_id = @org_id and id = any(@ids)", connection))
        {
            find.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, wanted.ToArray());
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (scope.Allows(reader.GetGuid(2)))
                {
                    allowed[reader.GetGuid(0)] = reader.GetString(1);
                }
            }
        }

        var bills = (await BillEndpoints.LoadAsync(
            connection,
            "i.organization_id = @org_id and i.sales_order_id = any(@ids) and i.status <> 'void'",
            p => p.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value).AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, allowed.Keys.ToArray()),
            isForStaff: true,
            cancellationToken)).ToDictionary(b => b.OrderId!.Value);
        return Results.Ok(wanted.Distinct().Where(allowed.ContainsKey)
            .Select(id => bills.TryGetValue(id, out var bill)
                ? new OrderBillToPrint(id, allowed[id], bill.Code, bill.Bill)
                : new OrderBillToPrint(id, allowed[id], null, null))
            .ToList());
    }

    /// <summary>What the order's page says about its bill. Null for a farm and for a sale at a counter.</summary>
    private static async Task<OrderBillResponse?> LoadBillAsync(
        NpgsqlDataSource dataSource, Guid orgId, Guid orderId, bool canFulfill, bool canManage, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await OrderBills.LoadAsync(connection, null, orgId, orderId, cancellationToken) is { IsFarm: false, IsCounterSale: false } order
            ? BillOf(order, canFulfill, canManage)
            : null;
    }

    private static OrderBillResponse BillOf(OrderForBill order, bool canFulfill, bool canManage)
    {
        var live = order.Live;
        var canStillGet = live is null && order.MakesBills && !order.IsEmpty && order.Status is not (SalesOrderStatus.Draft or SalesOrderStatus.Cancelled);
        var problems = canStillGet ? OrderBills.ProblemsOf(order) : [];
        var when = live is not null ? BillWhen.Made
            : order.IsSubscription ? BillWhen.Subscription
            : !order.MakesBills ? BillWhen.Shop
            : !canStillGet ? BillWhen.None
            : !order.IsPackedOrLater ? BillWhen.AtPacking
            : problems.Count > 0 ? BillWhen.Waiting
            : BillWhen.Ready;
        var locked = live is null ? null : WhyKeepBill(order);
        return new OrderBillResponse(
            when,
            live is null ? null : new OrderBill(
                live.Number, live.BillType, live.Date, live.Total, live.Code,
                live.Total - (order.Status == SalesOrderStatus.Cancelled ? 0m : order.Worth),
                live.To != order.To),
            [.. order.Bills.Where(b => b.IsCancelled).Select(b =>
                new CancelledOrderBill(b.Number, b.Date, b.Total, b.Code, b.CancelledAt!.Value, b.CancelReason!, b.CancelledBy))],
            problems,
            order.To.GstNumber is { } number ? new OrderBusiness(order.To.Name, number) : null,
            order.KnownBusiness is { } known ? new OrderBusiness(known.Name, known.GstNumber) : null,
            order.To.StateCode is null ? null : order.To.State,
            CanMake: canStillGet && order.IsPackedOrLater && (canManage || (canFulfill && order.Status != SalesOrderStatus.Delivered)),
            CanReplace: canManage && live is not null && locked is null,
            locked);
    }

    /// <summary>Why a bill has to stay as it is, or null when it can be cancelled for a new one.</summary>
    private static string? WhyKeepBill(OrderForBill order) =>
        order.Live is not { } live ? null
        : order.Status == SalesOrderStatus.Cancelled ? BillLocks.Cancelled
        : !order.IsFromThisMonth(live) ? BillLocks.Older
        // A new bill would hide what went back, and GST wants that on a credit note.
        : !order.IsUnsent && live.Total != order.Worth ? BillLocks.Refunded
        : null;

    private static IResult CantBill(string code, string detail) => Results.Problem(
        title: "Nothing changed on the bill",
        detail: detail,
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}

/// <summary>A business that wants its GST number on the bill, so it can claim the GST back.</summary>
internal static class BuyerBusiness
{
    private const int MaxName = 150;

    public static string? Tidy(string? gstNumber) =>
        EndpointHelpers.TrimOrNull(string.Concat((gstNumber ?? string.Empty).Where(c => !char.IsWhiteSpace(c))))?.ToUpperInvariant();

    /// <summary>What's wrong with it, or null. Both are needed, or neither. Nobody can check here that a number is still active.</summary>
    public static IResult? Check(string? name, string? gstNumber)
    {
        const string NameField = nameof(MakeBillRequest.BusinessName);
        const string NumberField = nameof(MakeBillRequest.BusinessGstNumber);
        var number = Tidy(gstNumber);
        if (EndpointHelpers.TrimOrNull(name) is not { } business)
        {
            return number is null ? null : EndpointHelpers.Invalid(NameField, "Type the name of the business.");
        }

        return business.Length > MaxName ? EndpointHelpers.Invalid(NameField, $"Keep the name to {MaxName} letters.")
            : number is null ? EndpointHelpers.Invalid(NumberField, "Type its GST number.")
            : !Gstin.IsValid(number) || IndianStates.OfCode(Gstin.StateCode(number)) is null
                ? EndpointHelpers.Invalid(NumberField, "A GST number has 15 letters and numbers, like 27AAPFU0939F1ZV.")
            : !Gstin.HasRightLastLetter(number)
                ? EndpointHelpers.Invalid(NumberField, "One letter or number is wrong. Check it with the customer.")
            : null;
    }
}

/// <summary>Where an order is with its bill.</summary>
internal static class BillWhen
{
    public const string Made = "made";
    public const string AtPacking = "at_packing";

    /// <summary>It's packed, and something is missing.</summary>
    public const string Waiting = "waiting";

    /// <summary>It's packed and nothing is missing, such as an order from before bills were made here.</summary>
    public const string Ready = "ready";

    /// <summary>Its online shop makes the bill.</summary>
    public const string Shop = "shop";
    public const string Subscription = "subscription";
    public const string None = "none";
}

/// <summary>Why a bill can't be cancelled for a new one.</summary>
internal static class BillLocks
{
    public const string Older = "older";
    public const string Refunded = "refunded";
    public const string Cancelled = "cancelled";

    public static string Why(string reason) => reason switch
    {
        Older => "This bill is from an earlier month, so it may already be reported. It can't be cancelled.",
        Refunded => "Part of this order was refunded after its bill, so the bill has to stay.",
        _ => "This order is cancelled, so it can't get a new bill.",
    };
}

/// <param name="State">The state it goes to, when nobody can tell from the address.</param>
/// <param name="BusinessName">With its GST number, when a business buys. Null leaves it as it is, and empty takes both off.</param>
public sealed record MakeBillRequest(string? State = null, string? BusinessName = null, string? BusinessGstNumber = null);

/// <param name="Number">The bill the person saw, so two people don't replace it twice.</param>
public sealed record ReplaceBillRequest(string? Reason, string? Number, string? BusinessName = null, string? BusinessGstNumber = null);

/// <param name="When">made, at_packing, waiting, ready, shop, subscription or none.</param>
/// <param name="Cancelled">The ones it had before, newest first.</param>
/// <param name="Problems">What's missing. Shown before it's packed too, so nobody finds out at the end.</param>
/// <param name="Business">Who the bill is for, when a business buys.</param>
/// <param name="KnownBusiness">What this customer used before.</param>
/// <param name="GoingTo">The state the parcel goes to. Null when it can't be told.</param>
/// <param name="Locked">Why the bill can't be cancelled for a new one: older, refunded or cancelled.</param>
public sealed record OrderBillResponse(
    string When,
    OrderBill? Bill,
    IReadOnlyList<CancelledOrderBill> Cancelled,
    IReadOnlyList<OrderBillProblem> Problems,
    OrderBusiness? Business,
    OrderBusiness? KnownBusiness,
    string? GoingTo,
    bool CanMake,
    bool CanReplace,
    string? Locked);

/// <param name="BillType">tax_invoice, bill_of_supply, invoice_cum_bill_of_supply or receipt.</param>
/// <param name="Code">The part of its web address that can't be guessed.</param>
/// <param name="LessSince">How much less the order is worth now than the bill says.</param>
/// <param name="IsOutdated">The name, the address or the buyer changed after it was made.</param>
public sealed record OrderBill(string Number, string BillType, DateOnly Date, decimal Total, string Code, decimal LessSince, bool IsOutdated);

public sealed record CancelledOrderBill(string Number, DateOnly Date, decimal Total, string Code, DateTimeOffset CancelledAt, string Reason, string? By);

public sealed record OrderBusiness(string Name, string GstNumber);

/// <param name="Bill">Null when the order has no bill.</param>
public sealed record OrderBillToPrint(Guid OrderId, string OrderNumber, string? Code, BillResponse? Bill);
