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
            .Produces<OrderBillNote>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        group.MapPost("/{id:guid}/bill/replace", ReplaceBillAsync).WithName("ReplaceOrderBill").RequirePermission("bills:manage").WithIdempotency()
            .Produces<OrderBillNote>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        group.MapPost("/{id:guid}/bill/credit-note", MakeCreditNoteAsync)
            .WithName("MakeOrderCreditNote").RequirePermission("orders:refund", "bills:manage").WithIdempotency().Produces<OrderBillNote>();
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
    /// Takes a bill that's wrong off its order and makes a new one in the same step, with today's GST rates. It's cancelled,
    /// or a credit note takes off what's left of it. Either way it stays, because GST wants to see every number that was used.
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

            if (await SaveBusinessAsync(connection, transaction, order, request.BusinessName, request.BusinessGstNumber, cancellationToken) is { } problem)
            {
                return problem;
            }

            var notes = await OrderBills.LetGoAsync(connection, transaction, order, live, reason, cancellationToken);
            return await MakeNowAsync(connection, transaction, order, today: true, cancellationToken, notes);
        }, cancellationToken);
    }

    /// <summary>
    /// Makes the credit notes that are missing. They're made by themselves with the refund or the cancelling, so this is for
    /// when that didn't work, and for refunds from before there were any.
    /// </summary>
    private static async Task<IResult> MakeCreditNoteAsync(
        Guid id,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken) =>
        await ChangeBillAsync(
            id, user, http, dataSource, tenant, realtime,
            async (connection, transaction, order) =>
            {
                var note = await OrderBills.FollowAsync(
                    connection, transaction, order, CreditNotes.PriceLowered, itemsChanged: false, cancellationToken);
                return Results.Ok(note ?? new OrderBillNote(null, null, IsWaiting: false));
            },
            cancellationToken);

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
        NpgsqlConnection connection, NpgsqlTransaction transaction, OrderForBill order, bool today, CancellationToken cancellationToken,
        IReadOnlyList<CreditNoteMade>? notes = null)
    {
        var now = await OrderBills.LoadAsync(connection, transaction, order.OrganizationId, order.Id, cancellationToken);
        var (bill, problems) = await OrderBills.MakeAsync(connection, transaction, now!, today, cancellationToken);
        return bill is not null
            ? Results.Ok(bill with { CreditNotes = notes ?? [] })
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

        void Bind(NpgsqlParameterCollection p) => p
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, allowed.Keys.ToArray());
        // The one that counts. When credit notes took all of them off, it's the last one.
        var bills = (await BillEndpoints.LoadAsync(
            connection,
            """
            i.organization_id = @org_id and i.sales_order_id = any(@ids) and i.id = (
                select b.id from public.invoices b
                where b.sales_order_id = i.sales_order_id and b.organization_id = i.organization_id and b.bill_type is not null
                  and b.status not in ('draft', 'void')
                order by b.is_credited, b.created_at desc
                limit 1)
            """,
            Bind,
            isForStaff: true,
            cancellationToken)).ToDictionary(b => b.OrderId!.Value);
        var notes = (await BillEndpoints.LoadCreditNotesAsync(
            connection, "n.organization_id = @org_id and i.sales_order_id = any(@ids) and n.status = 'issued'", Bind, isForStaff: true, cancellationToken))
            .ToLookup(n => n.OrderId!.Value, n => new CreditNoteToPrint(n.Code, n.Note));
        return Results.Ok(wanted.Distinct().Where(allowed.ContainsKey)
            .Select(id => (bills.TryGetValue(id, out var bill)
                ? new OrderBillToPrint(id, allowed[id], bill.Code, bill.Bill)
                : new OrderBillToPrint(id, allowed[id], null, null)) with { CreditNotes = [.. notes[id]] })
            .ToList());
    }

    /// <summary>What the order's page says about its bill. Null for a farm.</summary>
    private static async Task<OrderBillResponse?> LoadBillAsync(
        NpgsqlDataSource dataSource, Guid orgId, Guid orderId, bool canFulfill, bool canManage, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await OrderBills.LoadAsync(connection, null, orgId, orderId, cancellationToken) is { IsFarm: false } order
            ? BillOf(order, canFulfill, canManage)
            : null;
    }

    private static OrderBillResponse BillOf(OrderForBill order, bool canFulfill, bool canManage)
    {
        var live = order.Live;
        var canStillGet = live is null && order.MakesBills && !order.IsEmpty && order.Status is not (SalesOrderStatus.Draft or SalesOrderStatus.Cancelled);
        var problems = canStillGet ? OrderBills.ProblemsOf(order) : [];
        // When credit notes took off all of it and no other one is coming, it's still the order's bill.
        var shown = live ?? (canStillGet ? null : order.Bills.FirstOrDefault(b => b.IsCredited));
        var when = shown is not null ? BillWhen.Made
            : order.IsSubscription ? BillWhen.Subscription
            : order.IsCounterSale ? BillWhen.None
            : !order.MakesBills ? BillWhen.Shop
            : !canStillGet ? BillWhen.None
            : !order.IsPackedOrLater ? BillWhen.AtPacking
            : problems.Count > 0 ? BillWhen.Waiting
            : BillWhen.Ready;
        var locked = live is null ? null : WhyKeepBill(order);
        return new OrderBillResponse(
            when,
            shown is null ? null : new OrderBill(
                shown.Number, shown.BillType, shown.Date, shown.Total, shown.Code,
                LessSince: live is null ? 0m : live.Left - order.Price,
                IsOutdated: live is not null && !order.IsCounterSale && live.To != order.To)
            {
                Left = shown.Left,
                GstLeft = shown.Gst - order.Notes.Where(n => n.BillId == shown.Id && !n.IsCancelled).Sum(n => n.Gst),
                CanCancel = live is not null && order.CanCancel(live),
                LowersGst = CreditMath.LastDay(shown.Date) >= order.Today,
                LowersGstUntil = CreditMath.LastDay(shown.Date),
            },
            [.. order.Bills.Where(b => b.IsCancelled).Select(b =>
                new CancelledOrderBill(b.Number, b.Date, b.Total, b.Code, b.CancelledAt!.Value, b.CancelReason!, b.CancelledBy))],
            problems,
            order.To.GstNumber is { } number ? new OrderBusiness(order.To.Name, number) : null,
            order.KnownBusiness is { } known ? new OrderBusiness(known.Name, known.GstNumber) : null,
            order.To.StateCode is null ? null : order.To.State,
            CanMake: canStillGet && order.IsPackedOrLater && (canManage || (canFulfill && order.Status != SalesOrderStatus.Delivered)),
            CanReplace: canManage && live is not null && locked is null,
            locked)
        {
            Credited =
            [
                .. order.Bills.Where(b => b.IsCredited && b != shown).Select(b => new CreditedOrderBill(b.Number, b.Date, b.Total, b.Code)),
            ],
            Notes =
            [
                .. order.Notes.Select(n => new OrderCreditNote(
                    n.Number, n.Date, n.Total, n.Gst, n.LowersGst, n.Code, n.Reason, order.Bills.First(b => b.Id == n.BillId).Number,
                    n.CancelledAt, n.CancelReason)),
            ],
            NeedsNote = live is not null && live.Left > order.Price && !(order.IsUnsent && order.CanCancel(live)),
        };
    }

    /// <summary>Why a bill has to stay as it is, or null when the order can have a new one.</summary>
    private static string? WhyKeepBill(OrderForBill order) =>
        order.Live is not { } live ? null
        : order.IsCounterSale ? BillLocks.Counter
        : order.Status == SalesOrderStatus.Cancelled ? BillLocks.Cancelled
        : order.IsEmpty ? BillLocks.Refunded
        : !order.CanCancel(live) && CreditMath.LastDay(live.Date) < order.Today ? BillLocks.TooLate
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

/// <summary>Why an order can't have a new bill instead of the one it has.</summary>
internal static class BillLocks
{
    public const string TooLate = "too_late";
    public const string Refunded = "refunded";
    public const string Cancelled = "cancelled";
    public const string Counter = "counter";

    public static string Why(string reason) => reason switch
    {
        // Its GST couldn't come off any more, so it would be paid twice.
        TooLate => "The last date for taking GST off this bill is over, so it has to stay.",
        Refunded => "Everything on this order was refunded, so there's nothing for a new bill.",
        Counter => "This bill was given at a counter, so it has to stay.",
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
/// <param name="Locked">Why the order can't have a new bill: too_late, refunded, cancelled or counter.</param>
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
    string? Locked)
{
    /// <summary>Bills it had that credit notes took off completely, newest first.</summary>
    public IReadOnlyList<CreditedOrderBill> Credited { get; init; } = [];

    /// <summary>Every credit note on its bills, oldest first. Cancelled ones too, because they keep their number.</summary>
    public IReadOnlyList<OrderCreditNote> Notes { get; init; } = [];

    /// <summary>Money came off the order, and no credit note says so yet.</summary>
    public bool NeedsNote { get; init; }
}

/// <param name="BillType">tax_invoice, bill_of_supply, invoice_cum_bill_of_supply or receipt.</param>
/// <param name="Code">The part of its web address that can't be guessed.</param>
/// <param name="LessSince">How much less the order is worth now than the bill and its credit notes say.</param>
/// <param name="IsOutdated">The name, the address or the buyer changed after it was made.</param>
public sealed record OrderBill(string Number, string BillType, DateOnly Date, decimal Total, string Code, decimal LessSince, bool IsOutdated)
{
    /// <summary>What its credit notes left of it.</summary>
    public decimal Left { get; init; }

    /// <summary>How much of that is GST.</summary>
    public decimal GstLeft { get; init; }

    /// <summary>It can still be cancelled. Otherwise a credit note takes off what has to come off.</summary>
    public bool CanCancel { get; init; }

    /// <summary>A credit note made today takes GST off too.</summary>
    public bool LowersGst { get; init; }

    /// <summary>The law's last date for that.</summary>
    public DateOnly LowersGstUntil { get; init; }
}

public sealed record CreditedOrderBill(string Number, DateOnly Date, decimal Total, string Code);

/// <param name="Gst">How much GST it took off.</param>
/// <param name="LowersGst">False when the last date for that was over.</param>
/// <param name="Code">The part of its web address that can't be guessed.</param>
/// <param name="CancelledAt">Set when its refund was taken back.</param>
public sealed record OrderCreditNote(
    string Number, DateOnly Date, decimal Total, decimal Gst, bool LowersGst, string Code, string Reason, string BillNumber,
    DateTimeOffset? CancelledAt, string? CancelReason);

public sealed record CancelledOrderBill(string Number, DateOnly Date, decimal Total, string Code, DateTimeOffset CancelledAt, string Reason, string? By);

public sealed record OrderBusiness(string Name, string GstNumber);

/// <param name="Bill">Null when the order has no bill.</param>
public sealed record OrderBillToPrint(Guid OrderId, string OrderNumber, string? Code, BillResponse? Bill)
{
    /// <summary>The credit notes that count, oldest first.</summary>
    public IReadOnlyList<CreditNoteToPrint> CreditNotes { get; init; } = [];
}

public sealed record CreditNoteToPrint(string Code, CreditNoteResponse Note);
