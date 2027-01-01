using System.Text.Json;
using System.Text.Json.Serialization;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <summary>What a person decided about a change that waits for them.</summary>
internal enum ShopOrderChoice
{
    /// <summary>Make the packed order the same as in Shopify. It goes back to be packed again.</summary>
    Update,

    /// <summary>It stays as it is here.</summary>
    Leave,
}

/// <summary>Why a choice couldn't be saved.</summary>
internal enum ShopOrderProblem
{
    NotFound,

    /// <summary>Nothing waits for an answer.</summary>
    Nothing,

    /// <summary>It changed again in Shopify since they looked.</summary>
    ChangedAgain,

    /// <summary>It's too late to change what's on it.</summary>
    AlreadySent,

    /// <summary>Something new on it isn't linked to a product here.</summary>
    NotLinked,
}

/// <param name="From">How many are on the order here.</param>
/// <param name="To">How many are on it in Shopify.</param>
/// <param name="Unlinked">It isn't linked to a product here yet.</param>
public sealed record ShopLookItem(string Name, int From, int To, Guid? ProductId = null, bool? Unlinked = null);

public sealed record ShopLookAmount(decimal From, decimal To);

/// <param name="Units">How many more of it Shopify's count already lost for this order than ours did.</param>
internal sealed record ShopLookHeld(Guid ProductId, int Units);

/// <summary>What changed in Shopify and waits for a person, as <c>integration_order_imports.look</c> keeps it.</summary>
/// <param name="Kind">One of <see cref="Changed"/>, <see cref="Added"/> and <see cref="Cancelled"/>.</param>
/// <param name="Address">It goes somewhere else. What the address is isn't kept here.</param>
internal sealed record ShopLook(
    string Kind,
    IReadOnlyList<ShopLookItem> Items,
    IReadOnlyList<ShopLookHeld> Held,
    ShopLookAmount? Delivery = null,
    ShopLookAmount? Total = null,
    bool? Address = null)
{
    /// <summary>After it was packed, or something on it isn't linked.</summary>
    public const string Changed = "changed";

    /// <summary>Something was added after it was sent, or after it was cancelled here.</summary>
    public const string Added = "added";

    /// <summary>After it was sent.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>
    /// What's kept on the import <paramref name="m"/> still fits the order <paramref name="o"/>. When someone moves the
    /// order it's read again within seconds, and until then it may not be true any more.
    /// </summary>
    public static string FitsSql(string m, string o) => $"""
        (case {m}.look ->> 'kind'
              when 'changed' then {o}.status = 'packed' or ({o}.status in ('draft', 'confirmed', 'in_preparation') and cardinality({m}.unmatched_keys) > 0)
              when 'added' then {o}.status in ('out_for_delivery', 'delivered', 'cancelled')
              else {o}.status in ('out_for_delivery', 'delivered') end)
        """;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static ShopLook? Read(string? json) => json is null ? null : JsonSerializer.Deserialize<ShopLook>(json, Json);
}

internal sealed partial class ShopifyOrders
{
    private const int MostAttempts = 3;

    /// <summary>What was carried over that the order itself doesn't say, as <c>integration_order_imports.followed</c> keeps it.</summary>
    private sealed record Followed
    {
        /// <summary>By Shopify's line: how many it had when someone left the order as it was, or after it was cancelled.</summary>
        public Dictionary<string, int> Left { get; init; } = [];

        /// <summary>Shopify's delivery charge when someone left ours as it was.</summary>
        public decimal? Delivery { get; set; }

        /// <summary>Someone saw that it was cancelled after it was sent.</summary>
        public bool CancelSeen { get; set; }

        /// <summary>Parcels made in Shopify that are noted here.</summary>
        public List<string> Parcels { get; init; } = [];

        /// <summary>Who takes the last of them.</summary>
        public ShopifyTracking? Tracking { get; set; }

        /// <summary>Money given back without an item for it, so the order is worth that much less.</summary>
        public decimal Goodwill { get; set; }

        /// <summary>What Shopify has of the customer's money, once something came off. Null when it has all of it, or none.</summary>
        public decimal? Kept { get; set; }
    }

    /// <summary>What only Shopify can say about the money, once something came off the order.</summary>
    private sealed record OrderMoneyNow(decimal Goodwill, decimal? Kept);

    private sealed record Here(
        Guid ImportId,
        Guid OrderId,
        Guid FacilityId,
        SalesOrderStatus Status,
        ShopifyTracking Tracking,
        decimal Total,
        DateTimeOffset? UpdatedAt,
        DateTimeOffset ImportedAt,
        Followed Followed,
        ShopLook? Look,
        string Payload,
        DateTimeOffset? SentAt,
        string[] ToldParcels,
        ShopifyTracking? Told,
        DateTimeOffset? ToldAt,
        DateTimeOffset? TellingSince)
    {
        /// <summary>We made this parcel, or maybe did: Shopify was asked to, and its answer got lost.</summary>
        public bool IsOurs(ShopifyParcel parcel) => ToldParcels.Contains(parcel.Id) || parcel.CreatedAt >= TellingSince - TellingSlack;
    }

    /// <summary>Shopify's clock and ours aren't quite the same.</summary>
    private static readonly TimeSpan TellingSlack = TimeSpan.FromMinutes(1);

    private sealed record Line(
        Guid Id, Guid? ProductId, string Kind, string Name, string Sku, string? ShopLineId, int Ordered, int Refunded, OrderLineAmounts Amounts)
    {
        public bool IsProduct => Kind != SalesOrderLineKinds.DeliveryFee;
    }

    /// <summary>One line on both sides.</summary>
    /// <param name="Ours">Null when it was added in Shopify.</param>
    /// <param name="Theirs">Null when nothing of it is left there.</param>
    /// <param name="Here">How many are on the order here, without what was given back.</param>
    /// <param name="Seen">How many Shopify had when this was last carried over, or when someone left it.</param>
    /// <param name="There">How many Shopify has now.</param>
    /// <param name="Lost">Came off in Shopify, which didn't put them back in its stock.</param>
    /// <param name="CameBack">Came off after they were sent, and Shopify put them back in its stock.</param>
    private sealed record Difference(
        string Key, string Name, Guid? ProductId, Line? Ours, StorefrontLine? Theirs, int Here, int Seen, int There, int Lost, int CameBack, bool HasMoneyBack)
    {
        public bool IsNew => There != Seen;
    }

    /// <summary>
    /// Makes an order here the same as in Shopify. What it is there now is compared with what it is here, so it doesn't
    /// matter which alert came first, or whether one came at all. Older news than we had is left out.
    /// </summary>
    private async Task FollowAsync(ShopifyConnection connection, string? token, JsonElement payload, CancellationToken cancellationToken)
    {
        var now = ShopifyOrderNow.Read(payload);
        var money = now.Refunds.Count == 0 ? new OrderMoneyNow(0m, null)
            : await shopify.ReadOrderMoneyAsync(
                connection.ShopDomain, token ?? await TokenAsync(connection, cancellationToken), now.Order.Id, cancellationToken) is { } said && now.Worth is { } worth
            ? new(now.HasMoneyBack ? Math.Max(0m, worth - (said.Kept + said.Due)) : 0m, said.Kept)
            : null;
        await CarryOverAsync(connection, now.Order.Id, now, payload, money, choice: null, seen: null, userId: null, cancellationToken);
    }

    /// <summary>Does what a person decided, with what Shopify said last.</summary>
    /// <param name="seen">When the order had changed last in what they looked at.</param>
    public Task<ShopOrderProblem?> ChooseAsync(
        ShopifyConnection connection, string shopOrderId, ShopOrderChoice choice, DateTimeOffset? seen, Guid userId, CancellationToken cancellationToken) =>
        CarryOverAsync(connection, shopOrderId, now: null, payload: null, money: null, choice, seen, userId, cancellationToken);

    private async Task<ShopOrderProblem?> CarryOverAsync(
        ShopifyConnection connection, string shopOrderId, ShopifyOrderNow? now, JsonElement? payload, OrderMoneyNow? money,
        ShopOrderChoice? choice, DateTimeOffset? seen, Guid? userId, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
                await using var tx = await conn.BeginTransactionAsync(cancellationToken);
                var work = new Carrying(conn, tx, connection, userId, cancellationToken);
                if (await work.FindAsync(shopOrderId) is not { } here)
                {
                    return ShopOrderProblem.NotFound;
                }

                if (now is not null && here.UpdatedAt is { } known && now.UpdatedAt < known)
                {
                    return null;
                }

                using var saved = JsonDocument.Parse(here.Payload);
                if (choice is not null && here.Look is null)
                {
                    return ShopOrderProblem.Nothing;
                }

                if (choice is not null && here.UpdatedAt != seen)
                {
                    return ShopOrderProblem.ChangedAgain;
                }

                if (await work.RunAsync(here, now ?? ShopifyOrderNow.Read(saved.RootElement), saved.RootElement, money, choice) is { } problem)
                {
                    return problem;
                }

                await work.SaveAsync(here, payload);
                await tx.CommitAsync(cancellationToken);
                if (work.HasChanged)
                {
                    if (!work.IsWaiting)
                    {
                        await OrderBills.FollowAsync(dataSource, logger, connection.OrganizationId, here.OrderId, userId, work.BillReason, work.ItemsChanged);
                    }

                    OrderEndpoints.PublishOrder(realtime, connection.OrganizationId, OrderEndpoints.OrderUpdated, here.OrderId, here.FacilityId);
                }

                if (work.StockMoved)
                {
                    stockBell.Ring();
                }

                return null;
            }
            catch (PostgresException exception) when (
                attempt < MostAttempts && exception.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
            {
                // Someone else was busy with the same order, and nothing was saved yet.
            }
        }
    }

    /// <summary>One order being made the same, inside one transaction.</summary>
    private sealed class Carrying(
        NpgsqlConnection conn, NpgsqlTransaction tx, ShopifyConnection connection, Guid? userId, CancellationToken cancellationToken)
    {
        private readonly List<(Guid ProductId, int Units)> _shifts = [];
        private IReadOnlyList<Line> _lines = [];

        /// <summary>The lines before anything came off.</summary>
        private IReadOnlyList<Line> _linesBefore = [];
        private Followed _followed = new();
        private ShopLook? _look;
        private string[] _unlinked = [];
        private ShopifyOrderNow _now = null!;

        /// <summary>Something people see is different.</summary>
        public bool HasChanged { get; private set; }

        public bool ItemsChanged { get; private set; }

        public bool HasRefund { get; private set; }

        private bool HasMoved { get; set; }

        /// <summary>A person still has to say what goes in the parcel, or whether it's cancelled here too. Its bill stays as it is until then.</summary>
        public bool IsWaiting => _look is { Kind: ShopLook.Changed or ShopLook.Cancelled };

        /// <summary>What a bill that no longer fits says about why.</summary>
        public string BillReason =>
            _now.Order.Cancelled ? CreditNotes.OrderCancelled
            : ItemsChanged ? OrderBills.ItemsChanged
            : HasRefund ? OrderBills.ItemsRefunded
            : HasMoved ? OrderBills.DetailsChanged : CreditNotes.PriceLowered;

        public bool StockMoved => _shifts.Count > 0;

        // Reading -----------------------------------------------------------------------------

        /// <summary>Holds the order and what we know about it in Shopify. Null when it isn't an order here.</summary>
        public async Task<Here?> FindAsync(string shopOrderId)
        {
            // The same as the importer, so an order isn't followed while it's still coming in.
            await using (var hold = Sql("select pg_advisory_xact_lock(hashtextextended(@key, 0))"))
            {
                hold.Parameters.AddWithValue("key", $"{StorefrontProviders.Shopify}-import:{connection.Id}:{shopOrderId}");
                await hold.ExecuteNonQueryAsync(cancellationToken);
            }

            Guid orderId;
            await using (var find = Sql("""
                select m.sales_order_id from public.integration_order_imports m
                where m.connection_id = @connection_id and m.external_order_id = @shop_id and m.status = 'imported' and m.sales_order_id is not null
                """))
            {
                find.Parameters.AddWithValue("connection_id", connection.Id);
                find.Parameters.AddWithValue("shop_id", shopOrderId);
                if (await find.ExecuteScalarAsync(cancellationToken) is not Guid found)
                {
                    return null;
                }

                orderId = found;
            }

            // The order first and then the rest, like everything else that changes one.
            await using (var hold = Sql("select 1 from public.sales_orders where id = @id and organization_id = @org_id for update"))
            {
                AddOrder(hold, orderId);
                if (await hold.ExecuteScalarAsync(cancellationToken) is null)
                {
                    return null;
                }
            }

            await using var load = Sql("""
                select m.id, o.facility_id, o.status::text, o.courier_name, o.tracking_number, o.tracking_url, o.total_amount,
                       m.shop_updated_at, coalesce(m.imported_at, m.received_at), m.followed::text, m.look::text, m.payload::text,
                       (select e.created_at from public.sales_order_events e
                        where e.sales_order_id = o.id and e.kind = 'moved' and e.to_status in ('out_for_delivery', 'delivered')
                          and e.from_status not in ('out_for_delivery', 'delivered')
                        order by e.id desc limit 1),
                       coalesce(s.fulfillment_ids, '{}'), s.told ->> 'courier', s.told ->> 'number', s.told ->> 'url', s.told_at, s.first_try_at
                from public.integration_order_imports m
                join public.sales_orders o on o.id = m.sales_order_id and o.organization_id = m.organization_id
                left join public.integration_order_sends s on s.sales_order_id = o.id and s.organization_id = o.organization_id
                where m.connection_id = @connection_id and m.external_order_id = @shop_id
                for update of m
                """);
            load.Parameters.AddWithValue("connection_id", connection.Id);
            load.Parameters.AddWithValue("shop_id", shopOrderId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || !PgEnum.TryParse<SalesOrderStatus>(reader.GetString(2), out var status))
            {
                return null;
            }

            string? Text(int at) => reader.IsDBNull(at) ? null : reader.GetString(at);
            DateTimeOffset? Time(int at) => reader.IsDBNull(at) ? null : reader.GetFieldValue<DateTimeOffset>(at);
            return new(
                reader.GetGuid(0), orderId, reader.GetGuid(1), status, new(Text(3), Text(4), Text(5)), reader.GetDecimal(6), Time(7), Time(8)!.Value,
                Text(9) is { } followed ? JsonSerializer.Deserialize<Followed>(followed, ShopLook.Json)! : new(),
                ShopLook.Read(Text(10)), reader.GetString(11),
                status is SalesOrderStatus.OutForDelivery or SalesOrderStatus.Delivered ? Time(12) ?? DateTimeOffset.MinValue : null,
                reader.GetFieldValue<string[]>(13), reader.IsDBNull(17) ? null : new(Text(14), Text(15), Text(16)), Time(17), Time(18));
        }

        private async Task<IReadOnlyList<Line>> ReadLinesAsync(Guid orderId)
        {
            await using var load = Sql("""
                select id, product_id, line_kind, product_name, product_sku, external_line_id, quantity_ordered, refunded_quantity,
                       unit_price, tax_rate_percent, discount_percent, price_includes_tax
                from public.sales_order_lines
                where sales_order_id = @id and organization_id = @org_id
                order by line_number
                """);
            AddOrder(load, orderId);
            var lines = new List<Line>();
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var ordered = reader.GetInt32(6);
                lines.Add(new(
                    reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), ordered, reader.GetInt32(7),
                    OrderAmounts.Line(ordered, reader.GetDecimal(8), reader.GetDecimal(9), reader.GetDecimal(10), reader.GetBoolean(11))));
            }

            return lines;
        }

        /// <summary>
        /// What's different, line by line. Null when it can't be told which line is which, for an order from before the
        /// lines were numbered: then only the rest of it is followed.
        /// </summary>
        private async Task<IReadOnlyList<Difference>?> CompareAsync(Here here, DateTimeOffset? sentAt)
        {
            var theirs = _now.Order.Cancelled ? [] : _now.Order.Lines.Where(line => line.LineId is not null).ToDictionary(line => line.LineId!);
            var unmatched = theirs.Values.Where(line => _lines.All(own => own.ShopLineId != line.LineId)).ToList();
            var products = unmatched.Count == 0
                ? []
                : await StorefrontOrderImporter.ResolveProductsAsync(conn, tx, connection.Target, unmatched, cancellationToken);
            if (_lines.Any(line => line is { IsProduct: true, ShopLineId: null }) && !await NumberLinesAsync(here.OrderId, unmatched, products))
            {
                return null;
            }

            var differences = new List<Difference>();
            foreach (var line in _lines.Where(line => line.IsProduct))
            {
                var there = theirs.GetValueOrDefault(line.ShopLineId!);
                differences.Add(Compare(line.ShopLineId!, line.Name, line.ProductId, line, there, line.Ordered - line.Refunded, sentAt));
            }

            foreach (var line in unmatched)
            {
                differences.Add(Compare(line.LineId!, line.Title, products.GetValueOrDefault(line.Match)?.Id, null, line, 0, sentAt));
            }

            return differences;
        }

        private Difference Compare(string key, string name, Guid? productId, Line? ours, StorefrontLine? theirs, int here, DateTimeOffset? sentAt)
        {
            var seen = _followed.Left.GetValueOrDefault(key, here);
            var there = theirs?.Quantity ?? 0;
            int lost = 0, cameBack = 0, paidBack = 0, left = Math.Max(0, seen - there);
            foreach (var (refund, item) in _now.Refunds.Reverse().SelectMany(refund => refund.Items.Where(i => i.LineId == key).Select(i => (refund, i))))
            {
                var units = Math.Min(left, item.Quantity);
                left -= units;
                lost += item.CameBack ? 0 : units;
                cameBack += item.CameBack && IsSince(refund, sentAt) ? units : 0;
                paidBack += refund.Payments.Count > 0 ? units : 0;
            }

            // Shopify didn't say where these went. What's still on our shelf stays there, and what was sent is gone.
            lost += sentAt is null ? 0 : left;
            return new(key, name, productId, ours, theirs, here, seen, there, lost, cameBack, there < seen && paidBack == seen - there);
        }

        /// <summary>Finds the lines of an order from before they had Shopify's numbers, by their product.</summary>
        private async Task<bool> NumberLinesAsync(
            Guid orderId, List<StorefrontLine> unmatched, Dictionary<(string Key, string? ItemId), StorefrontOrderImporter.FarmProduct> products)
        {
            var lines = _lines.ToList();
            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i] is not { IsProduct: true, ShopLineId: null } line)
                {
                    continue;
                }

                if (unmatched.FindIndex(one => products.GetValueOrDefault(one.Match)?.Id == line.ProductId) is var at && at < 0)
                {
                    return false;
                }

                await using var number = Sql("update public.sales_order_lines set external_line_id = @number where id = @id and organization_id = @org_id");
                AddOrder(number, line.Id);
                number.Parameters.AddWithValue("number", unmatched[at].LineId!);
                await number.ExecuteNonQueryAsync(cancellationToken);
                lines[i] = line with { ShopLineId = unmatched[at].LineId };
                unmatched.RemoveAt(at);
            }

            _lines = lines;
            return true;
        }

        // Deciding ----------------------------------------------------------------------------

        /// <param name="money">Null when it isn't known now, so what was known stays.</param>
        public async Task<ShopOrderProblem?> RunAsync(Here here, ShopifyOrderNow now, JsonElement before, OrderMoneyNow? money, ShopOrderChoice? choice)
        {
            await SettingAsync("request.jwt.claim.sub", userId?.ToString() ?? "");
            _now = now;
            _followed = here.Followed;
            if (money is not null)
            {
                HasChanged |= money.Kept != _followed.Kept;
                (_followed.Goodwill, _followed.Kept) = (money.Goodwill, money.Kept);
            }

            _lines = await ReadLinesAsync(here.OrderId);
            var (status, sentAt) = (here.Status, here.SentAt);
            if (choice == ShopOrderChoice.Update && status != SalesOrderStatus.Packed)
            {
                return sentAt is not null ? ShopOrderProblem.AlreadySent : ShopOrderProblem.Nothing;
            }

            var differences = await CompareAsync(here, sentAt);
            _linesBefore = _lines;
            if (choice == ShopOrderChoice.Update && differences?.Any(d => d is { There: > 0, ProductId: null }) == true)
            {
                return ShopOrderProblem.NotLinked;
            }

            var movesTo = Moved(ShopifyOrder.Parse(before, asItIsNow: true), now.Order) || here.Look?.Address is true;
            if (choice == ShopOrderChoice.Update)
            {
                await MoveAsync(here.OrderId, SalesOrderStatus.Confirmed, null);
                status = SalesOrderStatus.Confirmed;
            }

            // From here on it's Shopify's doing, and the history says so.
            await SettingAsync("app.change_source", StorefrontProviders.Shopify);
            await FollowNoteAsync(here.OrderId, ShopifyOrder.Parse(before).Note);
            var parcel = NewParcel(here);
            if (sentAt is null && status != SalesOrderStatus.Cancelled)
            {
                if (now.Order.Cancelled)
                {
                    await CancelAsync(here.OrderId, differences ?? [], Reason(now.CancelReason));
                    status = SalesOrderStatus.Cancelled;
                }
                else
                {
                    status = await FollowUnsentAsync(here, status, differences, movesTo, isSentThere: parcel is not null, isLeft: choice == ShopOrderChoice.Leave);
                }

                if (parcel is not null && status != SalesOrderStatus.Cancelled)
                {
                    await MoveAsync(here.OrderId, SalesOrderStatus.OutForDelivery, parcel.Tracking);
                    (status, sentAt) = (SalesOrderStatus.OutForDelivery, DateTimeOffset.UtcNow);
                    _lines = await ReadLinesAsync(here.OrderId);
                    differences = await CompareAsync(here, sentAt);
                }
            }
            else if (sentAt is not null && !now.Order.Cancelled)
            {
                await FollowTrackingAsync(here, parcel);
            }

            if (status == SalesOrderStatus.Cancelled)
            {
                // What we did with it when it was cancelled stays. Someone who adds to it in Shopify still expects it, though.
                FollowDone(here.Status == SalesOrderStatus.Cancelled ? differences ?? [] : [], isLeft: choice == ShopOrderChoice.Leave);
            }
            else if (sentAt is not null)
            {
                await FollowSentAsync(here, differences ?? [], isLeft: choice == ShopOrderChoice.Leave);
            }

            foreach (var one in now.Parcels.Where(one => !here.IsOurs(one) && !_followed.Parcels.Contains(one.Id)))
            {
                _followed.Parcels.Add(one.Id);
            }

            await FollowMoneyAsync(here, sentAt);
            HasChanged |= JsonSerializer.Serialize(_look, ShopLook.Json) != JsonSerializer.Serialize(here.Look, ShopLook.Json);
            return null;
        }

        /// <summary>An order that's still here: its items, where it goes, and what delivery costs. Returns its step after that.</summary>
        private async Task<SalesOrderStatus> FollowUnsentAsync(
            Here here, SalesOrderStatus status, IReadOnlyList<Difference>? differences, bool movesTo, bool isSentThere, bool isLeft)
        {
            var (theirCharge, chargePercent, _) = StorefrontOrderImporter.DeliveryCharge(_now.Order);
            var charge = OrderAmounts.Money(theirCharge);
            var charged = _lines.Where(line => !line.IsProduct).Sum(line => line.Amounts.UnitPrice);
            var changed = differences?.Where(one => one.IsNew).ToList() ?? [];
            var newCharge = differences is not null && charge != (_followed.Delivery ?? charged);
            if (isLeft)
            {
                foreach (var one in changed)
                {
                    Settle(one, one.Seen - one.There - one.Lost);
                }

                _followed.Delivery = newCharge ? charge : _followed.Delivery;
                _look = null;
                return status;
            }

            var isOpen = status != SalesOrderStatus.Packed;
            if (movesTo && (isOpen || isSentThere))
            {
                await MoveToAsync(here.OrderId);
                movesTo = false;
            }

            if (changed.Count == 0 && !newCharge && !movesTo)
            {
                _look = null;
                return status;
            }

            _unlinked = [.. changed.Where(one => one is { There: > 0, ProductId: null }).Select(one => one.Theirs!.Key).Distinct()];
            if (_unlinked.Length > 0 || (!isOpen && !isSentThere))
            {
                _look = new(
                    ShopLook.Changed, Shown(changed), Held(changed), newCharge ? new(charged, charge) : null,
                    _now.Worth is { } worth && worth != here.Total ? new(here.Total, worth) : null, movesTo ? true : null);
                return status;
            }

            _look = null;
            if (!isOpen)
            {
                await MoveAsync(here.OrderId, SalesOrderStatus.Confirmed, null);
            }

            return await ChangeItemsAsync(here.OrderId, differences!, newCharge ? charge : charged, newCharge ? chargePercent : null)
                ? SalesOrderStatus.Confirmed
                : SalesOrderStatus.Cancelled;
        }

        /// <summary>
        /// An order that's on its way or there. What was given back comes off it. Anything else can't change what's in the
        /// parcel, so a person decides.
        /// </summary>
        private async Task FollowSentAsync(Here here, IReadOnlyList<Difference> differences, bool isLeft)
        {
            var changed = differences.Where(one => one.IsNew).ToList();
            if (_now.Order.Cancelled && !_followed.CancelSeen && !isLeft)
            {
                _look = new(ShopLook.Cancelled, Shown(changed), Held(changed));
                return;
            }

            _followed.CancelSeen |= _now.Order.Cancelled;
            var back = changed.Where(one => one.There < one.Seen && one.Ours is not null).ToList();
            if (back.Count > 0 && !_now.Order.Cancelled)
            {
                await CallAsync(
                    "select private.return_shop_items(@org_id, @id, @value)", here.OrderId,
                    back.Select(one => new { one.Ours!.Id, Quantity = Math.Min(one.Seen - one.There, one.Here), Back = one.CameBack }).Where(one => one.Quantity > 0));
                _lines = await ReadLinesAsync(here.OrderId);
                HasChanged = true;
            }

            FollowDone(changed, isLeft);
        }

        /// <summary>What's different on an order that's sent or cancelled. More on it than before waits for a person.</summary>
        private void FollowDone(IReadOnlyList<Difference> differences, bool isLeft)
        {
            var changed = differences.Where(one => one.IsNew).ToList();
            foreach (var one in changed.Where(one => isLeft || one.There < one.Seen))
            {
                var nowHere = _lines.FirstOrDefault(line => line.Id == one.Ours?.Id) is { } line ? line.Ordered - line.Refunded : 0;
                Settle(one, one.Seen - one.There - one.Lost, nowHere);
            }

            var added = changed.Where(one => one.There > one.Seen && !isLeft).ToList();
            _unlinked = [];
            _look = added.Count == 0 ? null : new(ShopLook.Added, Shown(added), Held(added));
        }

        /// <summary>Shopify's count already has this, so it's neither sent there nor followed twice.</summary>
        /// <param name="units">What Shopify's count has that ours doesn't show.</param>
        /// <param name="here">How many are on the order here now.</param>
        private void Settle(Difference one, int units, int? here = null)
        {
            if (one.ProductId is { } productId && one.IsNew)
            {
                _shifts.Add((productId, units));
            }

            if ((here ?? one.Here) == one.There)
            {
                _followed.Left.Remove(one.Key);
            }
            else
            {
                _followed.Left[one.Key] = one.There;
            }
        }

        private static List<ShopLookItem> Shown(IEnumerable<Difference> changed) =>
            [.. changed.Select(one => new ShopLookItem(one.Name, one.Here, one.There, one.ProductId, one is { There: > 0, ProductId: null } ? true : null))];

        private static List<ShopLookHeld> Held(IEnumerable<Difference> changed) =>
            [.. changed.Where(one => one.ProductId is not null).GroupBy(one => one.ProductId!.Value)
                .Select(same => new ShopLookHeld(same.Key, same.Sum(one => one.There - one.Seen + one.Lost))).Where(held => held.Units != 0)];

        // Changing ----------------------------------------------------------------------------

        /// <summary>Makes the items the same. Returns false when nothing was left, so the order is cancelled.</summary>
        /// <param name="chargePercent">The tax inside a new delivery charge. Null keeps the charge as it is.</param>
        private async Task<bool> ChangeItemsAsync(Guid orderId, IReadOnlyList<Difference> differences, decimal charge, decimal? chargePercent)
        {
            if (differences.All(one => (one.IsNew ? one.There : one.Here) == 0))
            {
                await CancelAsync(orderId, differences, "Everything was taken off in Shopify");
                return false;
            }

            var ids = new List<Guid?>();
            var items = new List<OrderItem>();
            foreach (var one in differences)
            {
                var units = one.IsNew ? one.There : one.Here;
                if (units == 0)
                {
                    continue;
                }

                var was = one.Ours?.Amounts;
                ids.Add(one.Ours?.Id);
                items.Add(one.Ours is null
                    ? StorefrontOrderImporter.Item(one.Theirs!, new(one.ProductId!.Value, await SkuAsync(one.ProductId.Value)))
                    : new OrderItem(
                        one.Ours.ProductId, one.Ours.Kind, one.Ours.Name, one.Ours.Sku, units,
                        OrderAmounts.Line(
                            units, was!.UnitPrice, was.TaxRatePercent,
                            units == one.Ours.Ordered ? was.DiscountPercent : one.Theirs?.DiscountPercent ?? was.DiscountPercent, was.PriceIncludesTax),
                        null, one.Key));
            }

            var fee = chargePercent is null ? _lines.FirstOrDefault(line => !line.IsProduct) : null;
            var priced = OrderPlacement.Total(items, charge, deliveryTaxPercent: chargePercent ?? (fee?.Amounts is { PriceIncludesTax: true } own ? own.TaxRatePercent : 0m));
            var lines = priced.Lines.Select((line, at) => new
            {
                Id = at < ids.Count ? ids[at] : fee?.Id,
                line.Kind,
                line.ProductId,
                line.Name,
                line.Sku,
                line.Quantity,
                Price = line.Amounts.UnitPrice,
                Tax = line.Amounts.TaxRatePercent,
                TaxInside = line.Amounts.PriceIncludesTax,
                Discount = line.Amounts.DiscountPercent,
                ExternalId = line.ShopLineId,
            });
            await using (var change = Sql("select private.set_order_items(@org_id, @id, @lines, @subtotal, @discount, @tax, @total, null, @shop)"))
            {
                AddOrder(change, orderId);
                change.Parameters.AddTyped("lines", NpgsqlDbType.Jsonb, Write(lines));
                change.Parameters.AddWithValue("subtotal", priced.Header.Subtotal);
                change.Parameters.AddWithValue("discount", priced.Header.Discount);
                change.Parameters.AddWithValue("tax", priced.Header.Tax);
                change.Parameters.AddWithValue("total", priced.Header.Total);
                change.Parameters.AddTyped("shop", NpgsqlDbType.Jsonb, Write(new
                {
                    Lost = Lost(differences),
                    // The refund in the history already says what came off.
                    Quiet = chargePercent is null && differences.Where(one => one.IsNew).All(one => one.HasMoneyBack),
                }));
                await change.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var one in differences.Where(one => one.IsNew))
            {
                Settle(one, one.Seen - one.Here - one.Lost, one.There);
            }

            _followed.Delivery = null;
            _lines = await ReadLinesAsync(orderId);
            ItemsChanged = HasChanged = true;
            return true;
        }

        private async Task CancelAsync(Guid orderId, IReadOnlyList<Difference> differences, string reason)
        {
            await using (var cancel = Sql("select private.cancel_shop_order(@org_id, @id, @reason, @lost)"))
            {
                AddOrder(cancel, orderId);
                cancel.Parameters.AddWithValue("reason", reason);
                cancel.Parameters.AddTyped("lost", NpgsqlDbType.Jsonb, Write(Lost(differences)));
                await cancel.ExecuteNonQueryAsync(cancellationToken);
            }

            // Nothing of it is on order here any more, so later changes there start from nothing.
            foreach (var one in differences)
            {
                if (one.ProductId is { } productId)
                {
                    _shifts.Add((productId, one.Seen - one.Here - one.Lost));
                }

                _followed.Left[one.Key] = one.There;
            }

            ItemsChanged = HasChanged = true;
        }

        /// <summary>It was made after the order was sent. Shopify's times have no part of a second.</summary>
        private static bool IsSince(ShopifyRefund refund, DateTimeOffset? sentAt) => refund.CreatedAt.AddSeconds(1) > sentAt;

        private static Dictionary<Guid, int> Lost(IEnumerable<Difference> differences) =>
            differences.Where(one => one.Ours is not null && one.Lost > 0).ToDictionary(one => one.Ours!.Id, one => one.Lost);

        private async Task<string> SkuAsync(Guid productId)
        {
            await using var find = Sql("select sku from public.products where id = @id and organization_id = @org_id");
            AddOrder(find, productId);
            return await find.ExecuteScalarAsync(cancellationToken) as string ?? "";
        }

        /// <param name="tracking">Who takes it, when it's sent.</param>
        private async Task MoveAsync(Guid orderId, SalesOrderStatus status, ShopifyTracking? tracking)
        {
            await using (var move = Sql("""
                update public.sales_orders
                set status = @status::public.sales_order_status, updated_by_user_id = @user_id,
                    courier_name = case when @sends then @courier else courier_name end,
                    tracking_number = case when @sends then @number else tracking_number end,
                    tracking_url = case when @sends then @url else tracking_url end
                where id = @id and organization_id = @org_id
                """))
            {
                AddOrder(move, orderId);
                AddTracking(move, tracking);
                move.Parameters.AddTyped("user_id", NpgsqlDbType.Uuid, userId);
                move.Parameters.AddWithValue("status", PgEnum.Label(status));
                move.Parameters.AddWithValue("sends", tracking is not null);
                await move.ExecuteNonQueryAsync(cancellationToken);
            }

            if (tracking is not null)
            {
                _followed.Tracking = tracking;
                // It knows, so an earlier wish to tell it is done.
                await using var done = Sql("update public.integration_order_sends set tell_at = null, error = null where sales_order_id = @id and organization_id = @org_id");
                AddOrder(done, orderId);
                await done.ExecuteNonQueryAsync(cancellationToken);
            }

            HasChanged = true;
        }

        private static bool Moved(StorefrontOrder before, StorefrontOrder now) =>
            now.Address is not null && (before.Address, before.Phone, before.Email, before.CustomerName) != (now.Address, now.Phone, now.Email, now.CustomerName);

        private async Task MoveToAsync(Guid orderId)
        {
            var to = await StorefrontOrderImporter.WhereToAsync(conn, tx, connection.Target, _now.Order, cancellationToken);
            await using var change = Sql("""
                update public.sales_orders
                set delivery_recipient_name = @name, delivery_phone = @phone, delivery_email = @email, delivery_address_line1 = @line1,
                    delivery_address_line2 = @line2, delivery_city = @city, delivery_state_province = @province,
                    delivery_postal_code = @postal, delivery_country = @country
                where id = @id and organization_id = @org_id
                """);
            AddOrder(change, orderId);
            change.Parameters.AddWithValue("name", to.Recipient);
            change.Parameters.AddTyped("phone", NpgsqlDbType.Text, to.Phone);
            change.Parameters.AddTyped("email", NpgsqlDbType.Text, to.Email);
            change.Parameters.AddWithValue("line1", to.Line1);
            change.Parameters.AddTyped("line2", NpgsqlDbType.Text, to.Line2);
            change.Parameters.AddWithValue("city", to.City);
            change.Parameters.AddTyped("province", NpgsqlDbType.Text, to.StateProvince);
            change.Parameters.AddWithValue("postal", to.PostalCode);
            change.Parameters.AddWithValue("country", to.Country);
            await change.ExecuteNonQueryAsync(cancellationToken);
            HasMoved = HasChanged = true;
        }

        private async Task FollowNoteAsync(Guid orderId, string? before)
        {
            if (before == _now.Order.Note)
            {
                return;
            }

            await using var change = Sql("update public.sales_orders set customer_notes = @note where id = @id and organization_id = @org_id and customer_notes is distinct from @note");
            AddOrder(change, orderId);
            change.Parameters.AddTyped("note", NpgsqlDbType.Text, _now.Order.Note);
            HasChanged |= await change.ExecuteNonQueryAsync(cancellationToken) > 0;
        }

        /// <summary>The last parcel that was made in Shopify and isn't noted here, once nothing is left to send.</summary>
        private ShopifyParcel? NewParcel(Here here) => !_now.IsAllSent ? null
            : _now.Parcels.LastOrDefault(one => !here.IsOurs(one) && !_followed.Parcels.Contains(one.Id));

        /// <summary>Someone wrote down or changed a courier or a tracking number in Shopify.</summary>
        private async Task FollowTrackingAsync(Here here, ShopifyParcel? parcel)
        {
            var theirs = parcel ?? _now.Parcels.LastOrDefault();
            if (theirs is null)
            {
                return;
            }

            // What we told Shopify ourselves isn't news, and neither is what it said before we told it.
            var isOurs = here.IsOurs(theirs);
            var known = isOurs ? here.Told : _followed.Tracking;
            _followed.Tracking = isOurs ? _followed.Tracking : theirs.Tracking;
            if (theirs.Tracking.IsEmpty || IsSame(theirs.Tracking, known) || IsSame(theirs.Tracking, here.Tracking)
                || (isOurs && !(_now.UpdatedAt > here.ToldAt)))
            {
                return;
            }

            await using var change = Sql("""
                update public.sales_orders set courier_name = @courier, tracking_number = @number, tracking_url = @url
                where id = @id and organization_id = @org_id
                """);
            AddOrder(change, here.OrderId);
            AddTracking(change, theirs.Tracking);
            await change.ExecuteNonQueryAsync(cancellationToken);
            HasChanged = true;
        }

        /// <summary>Shopify adds its own link for the couriers it knows, so that one alone isn't a change.</summary>
        private static bool IsSame(ShopifyTracking one, ShopifyTracking? other) =>
            string.Equals(one.Courier, other?.Courier, StringComparison.OrdinalIgnoreCase) && one.Number == other?.Number;

        // Money -------------------------------------------------------------------------------

        private async Task FollowMoneyAsync(Here here, DateTimeOffset? sentAt)
        {
            foreach (var refund in _now.Refunds)
            {
                // Items that came off before it was sent, without any money, are only a change to the order.
                var money = refund.Payments.Where(payment => payment.Status != "failed").Sum(payment => payment.Amount);
                var value = refund.Items.Sum(item => item.Value);
                if (refund.Payments.Count == 0 && (value <= 0m || !IsSince(refund, sentAt)))
                {
                    continue;
                }

                await using var save = Sql("select private.save_shop_refund(@org_id, @id, @refund)");
                AddOrder(save, here.OrderId);
                save.Parameters.AddTyped("refund", NpgsqlDbType.Jsonb, Write(new
                {
                    refund.Id,
                    refund.Note,
                    ReducedBy = Math.Max(money, value),
                    MadeAt = refund.CreatedAt < here.ImportedAt ? refund.CreatedAt : (DateTimeOffset?)null,
                    refund.Payments,
                    Items = refund.Items.Select(item => (Item: item, Line: _linesBefore.FirstOrDefault(line => line.ShopLineId == item.LineId))).Select(one => new
                    {
                        LineId = one.Line?.Id,
                        one.Line?.ProductId,
                        Name = one.Line?.Name ?? one.Item.Title,
                        one.Item.Quantity,
                        Amount = one.Item.Value,
                        one.Item.Tax,
                        Rate = one.Item.TaxRate,
                        CameBack = IsSince(refund, sentAt) ? one.Item.CameBack : (bool?)null,
                        PutInStock = one.Item.CameBack,
                    }),
                }));
                HasRefund |= await save.ExecuteScalarAsync(cancellationToken) is true;
            }

            var there = _now.Order.Cancelled ? [] : _now.Order.Lines.Where(line => line.LineId is not null).ToDictionary(line => line.LineId!, line => line.Quantity);
            var takenOff = _lines.Where(line => line is { IsProduct: true, ShopLineId: not null, Ordered: > 0 })
                .Sum(line => OrderAmounts.Money(Math.Max(0, line.Ordered - there.GetValueOrDefault(line.ShopLineId!)) * line.Amounts.Total / line.Ordered));
            await using var follow = Sql("select private.follow_shop_money(@org_id, @id, @status, @reduced)");
            AddOrder(follow, here.OrderId);
            follow.Parameters.AddWithValue("status", PgEnum.Label(_now.Order.PaymentStatus));
            follow.Parameters.AddWithValue("reduced", _followed.Goodwill + takenOff);
            HasChanged |= await follow.ExecuteScalarAsync(cancellationToken) is true || HasRefund;
        }

        // Saving ------------------------------------------------------------------------------

        public async Task SaveAsync(Here here, JsonElement? payload)
        {
            if (_shifts.Count > 0)
            {
                await using var shift = Sql("select private.shift_shop_stock(@connection_id, @products, @units)");
                shift.Parameters.AddWithValue("connection_id", connection.Id);
                shift.Parameters.AddWithValue("products", _shifts.Select(one => one.ProductId).ToArray());
                shift.Parameters.AddWithValue("units", _shifts.Select(one => one.Units).ToArray());
                await shift.ExecuteNonQueryAsync(cancellationToken);
            }

            // Shopify's times are in whole seconds. Something else in the same second would look like old news, so a fresh
            // one is read once more.
            await using var save = Sql("""
                update public.integration_order_imports
                set payload = coalesce(@payload, payload), external_order_name = @name, shop_updated_at = coalesce(@updated_at, shop_updated_at),
                    followed = @followed, look = @look, unmatched_keys = @unlinked, follow_tries = 0,
                    follow_at = case when @payload is null then follow_at when @updated_at > now() - interval '2 seconds' then now() + interval '3 seconds' end
                where id = @id
                """);
            save.Parameters.AddWithValue("id", here.ImportId);
            save.Parameters.AddWithValue("name", _now.Order.Name.Length > 64 ? _now.Order.Name[..64] : _now.Order.Name);
            save.Parameters.AddWithValue("unlinked", _unlinked);
            save.Parameters.AddTyped("payload", NpgsqlDbType.Jsonb, payload?.GetRawText());
            save.Parameters.AddTyped("updated_at", NpgsqlDbType.TimestampTz, _now.UpdatedAt);
            save.Parameters.AddTyped("followed", NpgsqlDbType.Jsonb, Write(_followed));
            save.Parameters.AddTyped("look", NpgsqlDbType.Jsonb, _look is null ? null : Write(_look));
            await save.ExecuteNonQueryAsync(cancellationToken);
        }

        // Helpers -----------------------------------------------------------------------------

        /// <summary>Shopify's own words for why, as people here would say it.</summary>
        private static string Reason(string? reason) => reason switch
        {
            "customer" => "Customer asked",
            "inventory" => "Out of stock",
            "fraud" => "Looks fake",
            "declined" => "Not paid",
            _ => "Cancelled in Shopify",
        };

        private async Task CallAsync(string question, Guid orderId, object value)
        {
            await using var call = Sql(question);
            AddOrder(call, orderId);
            call.Parameters.AddTyped("value", NpgsqlDbType.Jsonb, Write(value));
            await call.ExecuteNonQueryAsync(cancellationToken);
        }

        private async Task SettingAsync(string name, string value)
        {
            await using var set = Sql("select set_config(@name, @value, true)");
            set.Parameters.AddWithValue("name", name);
            set.Parameters.AddWithValue("value", value);
            await set.ExecuteNonQueryAsync(cancellationToken);
        }

        private NpgsqlCommand Sql(string text) => EndpointHelpers.Sql(conn, tx, text);

        private void AddOrder(NpgsqlCommand command, Guid id)
        {
            command.Parameters.AddWithValue("org_id", connection.OrganizationId);
            command.Parameters.AddWithValue("id", id);
        }

        private static void AddTracking(NpgsqlCommand command, ShopifyTracking? tracking) => command.Parameters
            .AddTyped("courier", NpgsqlDbType.Text, tracking?.Courier)
            .AddTyped("number", NpgsqlDbType.Text, tracking?.Number)
            .AddTyped("url", NpgsqlDbType.Text, tracking?.Url);

        private static string Write<T>(T value) => JsonSerializer.Serialize(value, ShopLook.Json);
    }
}
