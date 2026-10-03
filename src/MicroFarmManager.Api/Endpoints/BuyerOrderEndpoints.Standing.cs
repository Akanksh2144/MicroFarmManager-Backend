using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MicroFarmManager.Application.Abstractions;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Places one delivery of a standing order as a normal Tatsoi order, as the standing order's owner,
/// and records the attempt in buyer_standing_order_runs whether it was placed or refused.
/// </summary>
public static partial class BuyerOrderEndpoints
{
    /// <param name="Placed">The order placed, or null when it was refused (see <paramref name="Detail"/>) or already tried.</param>
    public sealed record StandingOutcome(bool Tried, Guid? Placed, string? Detail);

    public sealed record StandingDelivery(
        Guid StandingOrderId,
        string Name,
        Guid FarmId,
        Guid BusinessId,
        Guid LocationId,
        Guid? OwnerId,
        IReadOnlyList<LineRequest> Lines,
        DateOnly DeliveryDate,
        DateTime Cutoff);

    /// <summary>
    /// Places <paramref name="delivery"/> unless another replica holds it or it was already tried. A refusal
    /// (closed date, under the minimum, over the credit limit, the owner gone) is recorded with why, and the buyer told.
    /// </summary>
    public static async Task<StandingOutcome> PlaceStandingAsync(
        NpgsqlDataSource dataSource, IRealtimeEventService realtime, StandingDelivery delivery, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var refusal = await TryPlaceStandingAsync(conn, realtime, delivery, cancellationToken);
        if (refusal is not { } detail)
        {
            return new StandingOutcome(true, await RunOrderAsync(conn, delivery, cancellationToken), null);
        }

        if (detail.Length == 0)
        {
            return new StandingOutcome(false, null, null);
        }

        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await using (var insert = EndpointHelpers.Sql(conn, tx, """
            insert into public.buyer_standing_order_runs (standing_order_id, delivery_date, organization_id, status, detail)
            values (@id, @date, @org_id, 'failed', @detail)
            on conflict do nothing
            """))
        {
            insert.Parameters.AddWithValue("id", delivery.StandingOrderId);
            insert.Parameters.AddWithValue("date", delivery.DeliveryDate);
            insert.Parameters.AddWithValue("org_id", delivery.FarmId);
            insert.Parameters.AddWithValue("detail", BuyerOutlets.Clip(detail, 500));
            if (await insert.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return new StandingOutcome(false, null, null);
            }
        }

        await QueueStandingPushAsync(
            conn,
            tx,
            delivery,
            $"Couldn’t place {delivery.Name} for {delivery.DeliveryDate.ToString("ddd d MMM", CultureInfo.InvariantCulture)}",
            detail,
            "standing",
            delivery.StandingOrderId,
            cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new StandingOutcome(true, null, detail);
    }

    /// <summary>Null once placed; empty when someone else has it or it was already tried; otherwise why it was refused.</summary>
    private static async Task<string?> TryPlaceStandingAsync(
        NpgsqlConnection conn, IRealtimeEventService realtime, StandingDelivery delivery, CancellationToken cancellationToken)
    {
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await using (var claim = EndpointHelpers.Sql(conn, tx, """
            select pg_try_advisory_xact_lock(hashtextextended(@key, 0))
                   and not exists (select 1 from public.buyer_standing_order_runs where standing_order_id = @id and delivery_date = @date)
            """))
        {
            claim.Parameters.AddWithValue("key", $"buyer_standing:{delivery.StandingOrderId}:{delivery.DeliveryDate:yyyy-MM-dd}");
            claim.Parameters.AddWithValue("id", delivery.StandingOrderId);
            claim.Parameters.AddWithValue("date", delivery.DeliveryDate);
            if (await claim.ExecuteScalarAsync(cancellationToken) is not true)
            {
                return string.Empty;
            }
        }

        var member = delivery.OwnerId is { } ownerId ? await BuyerAccess.LoadActiveAsync(conn, tx, ownerId, cancellationToken) : null;
        if (member is null || member.BusinessId != delivery.BusinessId || !CanDecide(member, delivery.LocationId))
        {
            return "Whoever set it up can no longer order for this outlet. An admin or the outlet’s manager can save it again to take it over.";
        }

        var request = new CreateRequest(delivery.FarmId, delivery.LocationId, delivery.DeliveryDate, [.. delivery.Lines], null, null, true);
        var placement = new Placement(
            member,
            delivery.OwnerId!.Value,
            await MemberNameAsync(conn, tx, member.MemberId, cancellationToken),
            request,
            StandingKey(delivery),
            Hash(request),
            Guid.NewGuid(),
            null,
            MayHold: false);
        var result = await PlaceAsync(conn, tx, placement, realtime, async order =>
        {
            await using (var link = EndpointHelpers.Sql(conn, tx, """
                update public.buyer_orders set standing_order_id = @id where sales_order_id = @order_id;
                insert into public.buyer_standing_order_runs (standing_order_id, delivery_date, organization_id, status, sales_order_id)
                values (@id, @date, @org_id, 'placed', @order_id);
                """))
            {
                link.Parameters.AddWithValue("id", delivery.StandingOrderId);
                link.Parameters.AddWithValue("order_id", order.Id);
                link.Parameters.AddWithValue("date", delivery.DeliveryDate);
                link.Parameters.AddWithValue("org_id", delivery.FarmId);
                await link.ExecuteNonQueryAsync(cancellationToken);
            }

            await QueueStandingPushAsync(
                conn,
                tx,
                delivery,
                $"{delivery.Name} for {delivery.DeliveryDate.ToString("ddd d MMM", CultureInfo.InvariantCulture)} is placed",
                $"{order.Number.ToUpperInvariant()} to {order.FarmName}: {Money(order.Total, order.Currency)}. Cancel it before they confirm if you don’t need it.",
                "order",
                order.Id,
                cancellationToken);
        }, cancellationToken);

        if (result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK } and IValueHttpResult { Value: BuyerOrderResponse replayed })
        {
            await using var record = EndpointHelpers.Sql(conn, tx, """
                update public.buyer_orders set standing_order_id = @id where sales_order_id = @order_id;
                insert into public.buyer_standing_order_runs (standing_order_id, delivery_date, organization_id, status, sales_order_id)
                values (@id, @date, @org_id, 'placed', @order_id);
                """);
            record.Parameters.AddWithValue("id", delivery.StandingOrderId);
            record.Parameters.AddWithValue("order_id", replayed.Id);
            record.Parameters.AddWithValue("date", delivery.DeliveryDate);
            record.Parameters.AddWithValue("org_id", delivery.FarmId);
            await record.ExecuteNonQueryAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return null;
        }

        return result switch
        {
            IStatusCodeHttpResult { StatusCode: StatusCodes.Status201Created } => null,
            IValueHttpResult { Value: HttpValidationProblemDetails validation } =>
                validation.Errors.Values.SelectMany(v => v).FirstOrDefault() ?? validation.Detail ?? "The order could not be placed.",
            IValueHttpResult { Value: Microsoft.AspNetCore.Mvc.ProblemDetails problem } => problem.Detail ?? problem.Title ?? "The order could not be placed.",
            _ => "The order could not be placed.",
        };
    }

    private static async Task<Guid?> RunOrderAsync(NpgsqlConnection conn, StandingDelivery delivery, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select sales_order_id from public.buyer_standing_order_runs where standing_order_id = @id and delivery_date = @date
            """, conn);
        cmd.Parameters.AddWithValue("id", delivery.StandingOrderId);
        cmd.Parameters.AddWithValue("date", delivery.DeliveryDate);
        return await cmd.ExecuteScalarAsync(cancellationToken) is Guid id ? id : null;
    }

    /// <summary>The same key for the same standing order and date, so a retried placement replays rather than repeats.</summary>
    private static Guid StandingKey(StandingDelivery delivery)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"standing:{delivery.StandingOrderId}:{delivery.DeliveryDate:yyyy-MM-dd}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static async Task QueueStandingPushAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        StandingDelivery delivery,
        string title,
        string body,
        string type,
        Guid targetId,
        CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            insert into public.buyer_push_outbox (buyer_business_id, buyer_location_id, kind, audience, title, body, data)
            values (@business_id, @location_id, 'order', 'orders', @title, @body,
                    jsonb_build_object('type', @type, 'targetId', @target_id, 'farmId', @farm_id))
            """);
        cmd.Parameters.AddWithValue("business_id", delivery.BusinessId);
        cmd.Parameters.AddWithValue("location_id", delivery.LocationId);
        cmd.Parameters.AddWithValue("title", BuyerOutlets.Clip(title, 200));
        cmd.Parameters.AddWithValue("body", BuyerOutlets.Clip(body, 500));
        cmd.Parameters.AddWithValue("type", type);
        cmd.Parameters.AddWithValue("target_id", targetId);
        cmd.Parameters.AddWithValue("farm_id", delivery.FarmId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
