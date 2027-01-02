using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Moving a brand's order back a step, who carries it, and telling open pages that an order changed.</summary>
public static partial class OrderEndpoints
{
    internal const string OrderCreated = "order.created";
    internal const string OrderUpdated = "order.updated";
    private const int MaxCourier = 80;
    private const int MaxTrackingUrl = 500;
    private const int MaxCancelReason = 500;

    internal static void PublishOrder(IRealtimeEventService realtime, Guid orgId, string type, Guid orderId, Guid facilityId) =>
        realtime.Publish(orgId, type, new { orderId, facilityId });

    /// <summary>
    /// Where an order goes when its last step is undone. Handed over at the shop, it was never sent, so
    /// a delivered order goes back to whichever step it came from. Null when it can't go back.
    /// </summary>
    internal static SalesOrderStatus? StepBefore(SalesOrderStatus status, string? deliveredFrom) => status switch
    {
        SalesOrderStatus.Delivered => deliveredFrom == PgEnum.Label(SalesOrderStatus.OutForDelivery)
            ? SalesOrderStatus.OutForDelivery
            : SalesOrderStatus.Packed,
        SalesOrderStatus.OutForDelivery => SalesOrderStatus.Packed,
        SalesOrderStatus.Packed or SalesOrderStatus.InPreparation => SalesOrderStatus.Confirmed,
        _ => null,
    };

    /// <summary>
    /// Undoes the last step. The database puts stock back on the shelf when an order that was sent comes
    /// back, and keeps the history of both moves. Money already recorded stays as it is.
    /// </summary>
    private static async Task<IResult> BackAsync(
        Guid id,
        OrderBackRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] MicroFarmDbContext db,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        if (!PgEnum.TryParse<SalesOrderStatus>(request.Status, out var seen))
        {
            return EndpointHelpers.Invalid(nameof(request.Status), "Say which status the order has now.");
        }

        // A farm's packs are reserved one by one, and undoing that is its own work on the packing page.
        if (await permissions.IsModuleEnabledAsync(Modules.Farm, cancellationToken))
        {
            return CantGoBack("Orders at a farm can't be moved back a step.");
        }

        var orgId = tenant.FarmId.Value;
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        Guid facilityId = default;
        var moved = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (connection, transaction) =>
        {
            SalesOrderStatus status;
            string? deliveredFrom;
            bool hasRefundedItems;
            await using (var find = EndpointHelpers.Sql(connection, transaction, $"""
                select so.facility_id, so.status::text, so.subscription_delivery_purchase_id is not null, {IsPlanSaleSql},
                       (select e.from_status::text from public.sales_order_events e
                        where e.sales_order_id = so.id and e.organization_id = so.organization_id
                          and e.kind = 'moved' and e.to_status = 'delivered'
                        order by e.id desc limit 1),
                       exists (select 1 from public.sales_order_lines l
                               where l.sales_order_id = so.id and l.organization_id = so.organization_id and l.refunded_quantity > 0),
                       so.channel = '{OrderSources.Pos}'
                from public.sales_orders so
                where so.id = @id and so.organization_id = @org_id
                for update of so
                """))
            {
                find.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await using var reader = await find.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken) || !scope.Allows(reader.GetGuid(0)))
                {
                    return Results.NotFound();
                }

                facilityId = reader.GetGuid(0);
                PgEnum.TryParse(reader.GetString(1), out status);
                if (reader.GetBoolean(2) || reader.GetBoolean(3))
                {
                    return CantGoBack("A subscription order can't be moved back a step.");
                }

                if (reader.GetBoolean(6))
                {
                    return CantGoBack("A sale at the counter can't be moved back a step. The customer has the items and the bill.");
                }

                deliveredFrom = Text(reader, 4);
                hasRefundedItems = reader.GetBoolean(5);
            }

            if (status != seen)
            {
                return OrderChanged();
            }

            if (StepBefore(status, deliveredFrom) is not { } earlier)
            {
                return CantGoBack(status == SalesOrderStatus.Cancelled
                    ? "A cancelled order can't come back. Make a new one."
                    : "This order is at its first step.");
            }

            // It would be packed again with items the customer has their money back for.
            if (hasRefundedItems && earlier != SalesOrderStatus.OutForDelivery)
            {
                return CantGoBack("Items on this order were refunded after it was sent, so it can't be packed again.");
            }

            await using var update = EndpointHelpers.Sql(connection, transaction, """
                update public.sales_orders
                set status = @status::public.sales_order_status, updated_by_user_id = @user_id, updated_at = now()
                where id = @id and organization_id = @org_id
                """);
            update.Parameters
                .AddTyped("status", NpgsqlDbType.Text, PgEnum.Label(earlier))
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId)
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return Results.Ok();
        }, cancellationToken);

        if (!EndpointHelpers.IsSuccess(moved))
        {
            return moved;
        }

        PublishOrder(realtime, orgId, OrderUpdated, id, facilityId);
        return await OrderSummaryAsync(db, id, cancellationToken);
    }

    private static IResult CantGoBack(string detail) => Results.Problem(
        title: "Can't move this order back",
        detail: detail,
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "cant_go_back" });

    private static IResult OrderChanged() => Results.Problem(
        title: "Order changed",
        detail: "The order status changed while this request was in flight. Reload and try again.",
        statusCode: StatusCodes.Status409Conflict);

    private static IResult? InvalidCourier(string? name, string? trackingNumber, string? trackingUrl)
    {
        foreach (var (field, value) in new[] { ("courierName", name), ("trackingNumber", trackingNumber) })
        {
            if (value?.Trim().Length > MaxCourier)
            {
                return EndpointHelpers.Invalid(field, $"Must be at most {MaxCourier} characters.");
            }
        }

        // People open this link, so it can only be a web page.
        return EndpointHelpers.TrimOrNull(trackingUrl) is { } url
            && (url.Length > MaxTrackingUrl
                || url.Any(char.IsWhiteSpace)
                || !Uri.TryCreate(url, UriKind.Absolute, out var link)
                || (link.Scheme != Uri.UriSchemeHttps && link.Scheme != Uri.UriSchemeHttp))
                ? EndpointHelpers.Invalid("trackingUrl", "Paste the full link to the courier's page, starting with https://.")
                : null;
    }

    /// <summary>Only a brand that delivers itself can say which of its riders has an order.</summary>
    private static async Task<IResult?> InvalidCarrierAsync(
        NpgsqlDataSource dataSource, Guid orgId, string? carriedBy, Guid? riderId, CancellationToken cancellationToken)
    {
        if (carriedBy is not (null or DeliveryCarriers.Own or DeliveryCarriers.Courier))
        {
            return EndpointHelpers.Invalid("carriedBy", "Say own or courier.");
        }

        if (riderId is not { } rider || rider == Guid.Empty)
        {
            return null;
        }

        if (carriedBy != DeliveryCarriers.Own)
        {
            return EndpointHelpers.Invalid("riderId", "A rider can only take what the brand delivers itself.");
        }

        return await DeliveryRiders.CanDeliverAsync(dataSource, orgId, [rider], cancellationToken)
            ? null
            : EndpointHelpers.Invalid("riderId", "They can't deliver for you any more. Pick someone else.");
    }

    private static IResult? InvalidCancelReason(string? reason) =>
        reason?.Trim().Length > MaxCancelReason
            ? EndpointHelpers.Invalid("reason", $"Keep the reason to {MaxCancelReason} characters.")
            : null;
}

/// <param name="Status">The status the person sees now, so two people undoing at once don't go back two steps.</param>
public sealed record OrderBackRequest(string Status);
