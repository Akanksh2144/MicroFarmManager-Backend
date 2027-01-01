using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <summary>Why Shopify hasn't heard that an order was sent, for <c>integration_order_sends.error</c>, beside <see cref="ShopifyErrors"/>.</summary>
internal static class ShopifySendErrors
{
    /// <summary>Someone in Shopify put it on hold, or it's for a later day.</summary>
    public const string OnHold = "on_hold";

    /// <summary>The store doesn't have the order any more.</summary>
    public const string Gone = "gone";

    /// <summary>Trouble on the way often passes by itself, so a person only hears about it after a few tries.</summary>
    public const int ShownAfterTries = 3;

    /// <summary>A person should know about the send aliased <c>s</c>.</summary>
    public static readonly string NeedsLookSql = $"(s.error in ('{ShopifyErrors.Refused}', '{OnHold}') or (s.error <> '{Gone}' and s.tries >= {ShownAfterTries}))";
}

internal sealed partial class ShopifyOrders
{
    /// <summary>After about two days of trying, a person has to ask for it again.</summary>
    private const int MostTellTries = 20;

    /// <param name="Trying">What was told at the last try. When its answer got lost, that's what its parcel says.</param>
    /// <param name="Units">By Shopify's line: how many went. Null when the order has lines without Shopify's number.</param>
    private sealed record ToTell(
        Guid OrderId, Guid FacilityId, string ShopOrderId, DateTimeOffset TellAt, bool Notify, List<string> Parcels, ShopifyTracking? Told, DateTimeOffset? FirstTryAt,
        ShopifyTracking? Trying, int Tries, string? Error, SalesOrderStatus Status, ShopifyTracking Tracking, IReadOnlyDictionary<string, int>? Units, string[] TheirParcels)
    {
        public bool IsSent => Status is SalesOrderStatus.OutForDelivery or SalesOrderStatus.Delivered;
    }

    /// <summary>
    /// Tells Shopify about orders that were sent here, that got another courier or number, or that came back a step.
    /// What's left to send is asked first each time, because Shopify would send the same things twice.
    /// </summary>
    private async Task TellAllAsync(ShopifyConnection connection, string token, CancellationToken cancellationToken)
    {
        foreach (var orderId in await DueAsync("""
            select sales_order_id::text from public.integration_order_sends
            where connection_id = @id and tell_at <= now() and coalesce(telling_until, now()) <= now() order by tell_at limit 50
            """, connection.Id, cancellationToken))
        {
            if (await ClaimAsync(connection, Guid.Parse(orderId), isAsked: false, cancellationToken) is not { } order)
            {
                continue;
            }

            try
            {
                await ToldAsync(connection, order, await TellAsync(connection, token, order, cancellationToken));
                _troubles = 0;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Shopify wasn't told about order {OrderId}.", order.OrderId);
                await ToldAsync(connection, order, ShopifyErrors.Of(exception));

                // What Shopify says about one order doesn't say anything about the next.
                if (exception is not ShopifyRefusedException && IsForAll(exception))
                {
                    throw;
                }
            }
        }
    }

    /// <summary>Someone wants Shopify told about one order now. Null while that's happening already.</summary>
    public async Task<ShopTold?> TellNowAsync(ShopifyConnection connection, Guid orderId, CancellationToken cancellationToken)
    {
        if (await ClaimAsync(connection, orderId, isAsked: true, cancellationToken) is not { } order)
        {
            await using var busy = dataSource.CreateCommand("""
                select 1 from public.integration_order_sends
                where sales_order_id = @id and connection_id = @connection_id and telling_until > now()
                """);
            busy.Parameters.AddWithValue("id", orderId);
            busy.Parameters.AddWithValue("connection_id", connection.Id);
            return await busy.ExecuteScalarAsync(cancellationToken) is null ? new(null) : null;
        }

        string? error;
        try
        {
            error = await TellAsync(connection, await TokenAsync(connection, cancellationToken), order, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Shopify wasn't told about order {OrderId}.", order.OrderId);
            error = ShopifyErrors.Of(exception);
            if (error == ShopifyErrors.SignedOut)
            {
                tokens.Forget(connection.Id);
            }
        }

        await ToldAsync(connection, order, error);

        // It gets through again, so the rest doesn't have to wait.
        if (error is null && connection.OrdersFailingSince is not null)
        {
            await LookSoonAsync(connection.Id, cancellationToken);
        }

        return new(error);
    }

    /// <summary>Returns what's in the way, or null when Shopify knows.</summary>
    private async Task<string?> TellAsync(ShopifyConnection connection, string token, ToTell order, CancellationToken cancellationToken)
    {
        // What happens to its parcel then is between them and the customer.
        if (order.Status == SalesOrderStatus.Cancelled)
        {
            return null;
        }

        var shop = connection.ShopDomain;
        if (await shopify.ReadSendingAsync(shop, token, order.ShopOrderId, cancellationToken) is not { } there)
        {
            return ShopifySendErrors.Gone;
        }

        // An answer got lost, so a parcel from since then that nobody made in Shopify is ours.
        if (order.FirstTryAt is { } firstTry)
        {
            foreach (var parcel in there.Sent.Where(one => one.CreatedAt >= firstTry - TellingSlack
                && !order.Parcels.Contains(one.Id) && !order.TheirParcels.Contains(one.Id) && IsTold(one, order.Trying ?? order.Tracking)))
            {
                order.Parcels.Add(parcel.Id);
            }
        }

        var ours = there.Sent.Where(parcel => order.Parcels.Contains(parcel.Id)).ToList();
        if (!order.IsSent)
        {
            foreach (var parcel in ours)
            {
                await shopify.UndoSendingAsync(shop, token, parcel.Id, cancellationToken);
            }

            order.Parcels.Clear();
            return null;
        }

        var (courier, number, url) = order.Tracking;
        foreach (var parcel in ours.Where(one => !IsTold(one, order.Tracking)))
        {
            await shopify.ChangeTrackingAsync(shop, token, parcel.Id, courier, number, url, order.Notify, cancellationToken);
        }

        // Cancelled there, so there's nothing to send. That waits for a person by itself.
        if (order.Told is not null || there.IsCancelled)
        {
            return null;
        }

        var left = there.ToSend.Select(part => part with { Lines = Ours(part.Lines, order.Units, ours) }).Where(part => part.Lines.Count > 0).ToList();

        // Shopify takes the items of one place at a time.
        foreach (var place in left.Where(part => !part.IsHeld).GroupBy(part => part.LocationId))
        {
            await TryingAsync(connection, order, cancellationToken);
            order.Parcels.Add(await shopify.SendOrderAsync(shop, token, [.. place], courier, number, url, order.Notify, cancellationToken));
            await using var note = dataSource.CreateCommand(
                "update public.integration_order_sends set fulfillment_ids = @parcels, first_try_at = null, trying = null where sales_order_id = @id and organization_id = @org_id");
            note.Parameters.AddWithValue("id", order.OrderId);
            note.Parameters.AddWithValue("org_id", connection.OrganizationId);
            note.Parameters.AddWithValue("parcels", order.Parcels.ToArray());
            await note.ExecuteNonQueryAsync(CancellationToken.None);
        }

        return left.Any(part => part.IsHeld) ? ShopifySendErrors.OnHold

            // It doesn't let us send any of it, and nobody else did.
            : left.Count == 0 && there.Sent.Count == 0 ? ShopifyErrors.Refused : null;
    }

    /// <summary>Written down before Shopify is asked, so a parcel is found again when the answer gets lost.</summary>
    private async Task TryingAsync(ShopifyConnection connection, ToTell order, CancellationToken cancellationToken)
    {
        await using var trying = dataSource.CreateCommand("""
            update public.integration_order_sends set first_try_at = coalesce(first_try_at, now()), trying = @trying
            where sales_order_id = @id and organization_id = @org_id
            """);
        trying.Parameters.AddWithValue("id", order.OrderId);
        trying.Parameters.AddWithValue("org_id", connection.OrganizationId);
        trying.Parameters.AddTyped("trying", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(order.Tracking, ShopLook.Json));
        await trying.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool IsTold(ShopifySent parcel, ShopifyTracking tracking) =>
        string.Equals(parcel.Courier, tracking.Courier, StringComparison.OrdinalIgnoreCase) && parcel.Number == tracking.Number;

    /// <summary>Only what went from here and isn't in a parcel yet. Something that was added in Shopify after it was sent didn't go.</summary>
    private static List<ShopifyToSendLine> Ours(IReadOnlyList<ShopifyToSendLine> lines, IReadOnlyDictionary<string, int>? units, IReadOnlyList<ShopifySent> ours) =>
        units is null
            ? [.. lines]
            : [.. lines.Where(line => line.LineId is not null)
                .Select(line => line with { Units = Math.Min(line.Units, units.GetValueOrDefault(line.LineId!) - ours.Sum(parcel => parcel.Units.GetValueOrDefault(line.LineId!))) })
                .Where(line => line.Units > 0)];

    /// <summary>
    /// Takes one order, so nobody else tells Shopify about it at the same time. Null when there's nothing to tell, or when
    /// someone else has it. If this server stops, it's free again after a few minutes.
    /// </summary>
    /// <param name="isAsked">A person wants it now, so it doesn't matter when it's due, and the tries start again.</param>
    private async Task<ToTell?> ClaimAsync(ShopifyConnection connection, Guid orderId, bool isAsked, CancellationToken cancellationToken)
    {
        await using var load = dataSource.CreateCommand("""
            with s as (
                update public.integration_order_sends
                set telling_until = now() + interval '5 minutes', tell_at = case when @asked then now() else tell_at end,
                    tries = case when @asked then least(tries, @shown) else tries end
                where sales_order_id = @id and connection_id = @connection_id and coalesce(telling_until, now()) <= now()
                  and (tell_at <= now() or (@asked and (tell_at is not null or error is not null)))
                returning *
            )
            select o.facility_id, s.external_order_id, s.tell_at, s.notify_customer, s.fulfillment_ids, s.told ->> 'courier', s.told ->> 'number', s.told ->> 'url',
                   s.told is not null, s.first_try_at, s.tries, s.error, o.status::text, o.courier_name, o.tracking_number, o.tracking_url,
                   coalesce((select array_agg(p) from jsonb_array_elements_text(m.followed -> 'parcels') p), '{}'),
                   (select case when bool_and(l.external_line_id is not null) then jsonb_object_agg(coalesce(l.external_line_id, ''), l.quantity_ordered - l.refunded_quantity) end
                    from public.sales_order_lines l
                    where l.sales_order_id = o.id and l.organization_id = o.organization_id and l.line_kind <> 'delivery_fee')::text,
                   s.trying ->> 'courier', s.trying ->> 'number', s.trying ->> 'url', s.trying is not null
            from s
            join public.sales_orders o on o.id = s.sales_order_id and o.organization_id = s.organization_id
            left join public.integration_order_imports m on m.connection_id = s.connection_id and m.external_order_id = s.external_order_id
            """);
        load.Parameters.AddWithValue("id", orderId);
        load.Parameters.AddWithValue("connection_id", connection.Id);
        load.Parameters.AddWithValue("asked", isAsked);
        load.Parameters.AddWithValue("shown", ShopifySendErrors.ShownAfterTries);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || !PgEnum.TryParse<SalesOrderStatus>(reader.GetString(12), out var status))
        {
            return null;
        }

        string? Text(int at) => reader.IsDBNull(at) ? null : reader.GetString(at);
        return new(
            orderId, reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetBoolean(3), [.. reader.GetFieldValue<string[]>(4)],
            reader.GetBoolean(8) ? new(Text(5), Text(6), Text(7)) : null, reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
            reader.GetBoolean(21) ? new(Text(18), Text(19), Text(20)) : null, reader.GetInt32(10), Text(11), status,
            new(Text(13), Text(14), Text(15)), Text(17) is { } units ? JsonSerializer.Deserialize<Dictionary<string, int>>(units) : null,
            reader.GetFieldValue<string[]>(16));
    }

    /// <summary>Writes down how it went. When the order changed again meanwhile, it stays due.</summary>
    private async Task ToldAsync(ShopifyConnection connection, ToTell order, string? error)
    {
        var isOver = error is null or ShopifySendErrors.Gone || order.Tries + 1 >= MostTellTries;
        await using var save = dataSource.CreateCommand("""
            update public.integration_order_sends
            set fulfillment_ids = @parcels, error = @error, tries = case when @error is null then 0 else tries + 1 end,
                told = case when @error is not null then told when @sent then @told end,
                told_at = case when @error is not null then told_at when @sent then now() end,
                first_try_at = case when @answered then null else first_try_at end, trying = case when @answered then null else trying end,
                telling_until = null,
                tell_at = case when tell_at <> @tell_at then tell_at when @over then null
                    else now() + interval '30 seconds' * power(2, least(tries, 9)) end
            where sales_order_id = @id and organization_id = @org_id
            """);
        save.Parameters.AddWithValue("id", order.OrderId);
        save.Parameters.AddWithValue("org_id", connection.OrganizationId);
        save.Parameters.AddWithValue("parcels", order.Parcels.ToArray());
        save.Parameters.AddWithValue("sent", order.IsSent);
        save.Parameters.AddWithValue("over", isOver);

        // Nothing got lost, so a parcel from after this isn't ours: someone may make one there because this didn't work.
        save.Parameters.AddWithValue("answered", error is null or ShopifySendErrors.Gone or ShopifySendErrors.OnHold or ShopifyErrors.Refused);
        save.Parameters.AddWithValue("tell_at", order.TellAt);
        save.Parameters.AddTyped("told", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(order.Tracking, ShopLook.Json));
        save.Parameters.AddTyped("error", NpgsqlDbType.Text, error);
        await save.ExecuteNonQueryAsync(CancellationToken.None);
        if (order.Error != error)
        {
            OrderEndpoints.PublishOrder(realtime, connection.OrganizationId, OrderEndpoints.OrderUpdated, order.OrderId, order.FacilityId);
        }
    }
}
