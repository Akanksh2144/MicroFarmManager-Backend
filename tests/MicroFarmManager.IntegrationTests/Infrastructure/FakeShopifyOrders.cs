using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>
/// The orders of one pretend Shopify store. It keeps to Shopify's rules: what was ordered stays on a line with how many are
/// left of it, taking items off makes a refund without money, times are whole seconds, and its stock moves only when
/// someone buys or when items are put back. Everything is written the way Shopify writes it.
/// </summary>
public sealed class FakeShopifyOrders(FakeShopifyStock stock)
{
    public sealed class Line
    {
        public required long Id { get; init; }
        public required string VariantId { get; init; }
        public required string Title { get; init; }
        public required decimal Price { get; init; }
        public decimal Discount { get; init; }
        public string Location { get; init; } = "501";
        public int Ordered { get; set; }

        /// <summary>How many came off or were given back.</summary>
        public int Gone { get; set; }

        /// <summary>How many are in a parcel now.</summary>
        public int Sent { get; set; }

        /// <summary>How many of those that came off had been sent.</summary>
        public int GoneAfterSent { get; set; }

        public int Left => Ordered - Gone;
        public int ToSend => Math.Max(0, Ordered - (Gone - GoneAfterSent) - Sent);
        public decimal Each => Price - (Ordered == 0 ? 0 : Discount / Ordered);
    }

    public sealed record Refund(long Id, DateTimeOffset At, string? Note, List<(Line Line, int Units, bool Back)> Items, decimal Money, string Status);

    public sealed class Parcel
    {
        public required long Id { get; init; }
        public required DateTimeOffset At { get; init; }
        public required List<(Line Line, int Units)> Items { get; init; }
        public string? Courier { get; set; }
        public string? Number { get; set; }
        public string? Url { get; set; }
        public bool IsUndone { get; set; }

        /// <summary>Whether the customer was written to, each time something was said about it.</summary>
        public List<bool> Written { get; } = [];
    }

    public sealed class Order
    {
        public required long Id { get; init; }
        public required string Name { get; init; }
        public required DateTimeOffset At { get; init; }
        public DateTimeOffset UpdatedAt { get; set; }
        public List<Line> Lines { get; } = [];
        public List<Refund> Refunds { get; } = [];
        public List<Parcel> Parcels { get; } = [];
        public decimal Delivery { get; set; }
        public decimal Paid { get; set; }
        public bool IsCash { get; init; }
        public string? Note { get; set; }
        public string Address { get; set; } = "12 MG Road";
        public DateTimeOffset? CancelledAt { get; set; }
        public string? CancelReason { get; set; }
        public bool IsOnHold { get; set; }

        /// <summary>Only what's at this location is on hold.</summary>
        public string? HeldAt { get; set; }

        /// <summary>Someone else sends it, so our app doesn't see what's left.</summary>
        public bool IsElsewhere { get; set; }

        /// <summary>Money that went back without an item for it.</summary>
        public decimal Goodwill { get; set; }

        public decimal GivenBack => Refunds.Where(r => r.Status != "failure").Sum(r => r.Money);
        public decimal Was => Lines.Sum(l => l.Price * l.Ordered - l.Discount) + Delivery;
        public decimal Now => Lines.Sum(l => Math.Round(l.Each * l.Left, 2)) + Delivery;
        public Line this[string variantId] => Lines.Single(l => l.VariantId == variantId);
        public List<Parcel> Sent => [.. Parcels.Where(p => !p.IsUndone)];
        public string Key => Id.ToString(CultureInfo.InvariantCulture);
    }

    private static long s_number = Random.Shared.NextInt64(1_000_000, 900_000_000);
    private readonly Lock _gate = new();
    private readonly List<Order> _orders = [];

    /// <summary>It marks an order as sent, and the answer never arrives.</summary>
    public bool LosesAnswers { get; set; }

    /// <summary>It says no to everything about sending, with these words.</summary>
    public string? Refuses { get; set; }

    /// <summary>It doesn't answer anything about these orders.</summary>
    public HashSet<Order> Broken { get; } = [];

    /// <summary>How often a single order was read.</summary>
    public int ReadOnes { get; private set; }

    private (TaskCompletionSource Reached, Task Until)? _hold;

    /// <summary>The next thing it's told waits until <paramref name="until"/>. Returns when it got there.</summary>
    public Task HoldNext(Task until)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hold = (reached, until);
        return reached.Task;
    }

    internal async Task HoldAsync()
    {
        if (_hold is var (reached, until))
        {
            _hold = null;
            reached.SetResult();
            await until;
        }
    }

    internal void ThrowIfBroken(string orderId)
    {
        if (Broken.Any(order => order.Key == orderId))
        {
            throw new ShopifyApiException("Shopify did not answer in time. Try again.");
        }
    }

    /// <summary>How often it was asked to send, change or undo something.</summary>
    public int Asked { get; private set; }

    public IReadOnlyList<Order> All => _orders;

    // What people do in Shopify ----------------------------------------------------------------

    /// <summary>A customer orders. Null when something has run out.</summary>
    public Order? Place(bool paid, params (string VariantId, int Units)[] items) => Place(paid, 0m, items);

    public Order? Place(bool paid, decimal delivery, params (string VariantId, int Units)[] items)
    {
        lock (_gate)
        {
            if (items.Any(item => stock[item.VariantId] < item.Units))
            {
                return null;
            }

            var number = Interlocked.Increment(ref s_number);
            var order = new Order { Id = 9_200_000_000L + number, Name = $"#{number}", At = Now(), IsCash = !paid, Delivery = delivery };
            foreach (var (variantId, units) in items)
            {
                Add(order, variantId, units);
            }

            order.Paid = paid ? order.Now : 0m;
            order.UpdatedAt = order.At;
            _orders.Add(order);
            return order;
        }
    }

    public void Change(Order order, Action<Order> change)
    {
        lock (_gate)
        {
            change(order);
            order.UpdatedAt = Now();
        }
    }

    public void Pay(Order order) => Change(order, _ => order.Paid = order.Now - order.Goodwill + order.GivenBack);

    /// <summary>Someone edits the order: more of something, or something new.</summary>
    public void AddItem(Order order, string variantId, int units) => Change(order, _ =>
    {
        if (order.Lines.FirstOrDefault(l => l.VariantId == variantId) is { Discount: 0 } line)
        {
            line.Ordered += units;
            stock[variantId] -= units;
        }
        else
        {
            Add(order, variantId, units);
        }
    });

    /// <summary>Someone edits the order: fewer of something. Only what isn't sent can come off.</summary>
    public void TakeOff(Order order, string variantId, int units, bool back = true) => Change(order, _ =>
        order.Refunds.Add(new(NewId(), Now(), null, [ComesOff(order[variantId], units, back)], 0m, "success")));

    /// <summary>Money goes back, with items or without.</summary>
    /// <param name="money">Null for what the items cost.</param>
    public Refund GiveBack(Order order, decimal? money, string status = "success", bool back = true, string? note = null, params (string VariantId, int Units)[] items)
    {
        Refund? made = null;
        Change(order, _ =>
        {
            var worth = items.Sum(item => Math.Round(order[item.VariantId].Each * item.Units, 2));
            made = new(NewId(), Now(), note, [.. items.Select(item => ComesOff(order[item.VariantId], item.Units, back))], money ?? worth, status);
            order.Goodwill += status == "failure" ? 0m : Math.Max(0m, made.Money - worth);
            order.Refunds.Add(made);
        });
        return made!;
    }

    public void Cancel(Order order, string reason = "customer", bool back = true, bool refund = true) => Change(order, _ =>
    {
        var left = order.Lines.Where(l => l.Left > 0).ToList();
        var money = refund ? Math.Max(0m, order.Paid - order.GivenBack) : 0m;
        order.Refunds.Add(new(NewId(), Now(), null, [.. left.Select(l => ComesOff(l, l.Left, back))], money, "success"));
        (order.CancelledAt, order.CancelReason) = (Now(), reason);
    });

    public Parcel Send(Order order, string? courier = null, string? number = null, params (string VariantId, int Units)[] items)
    {
        Parcel? parcel = null;
        Change(order, _ => parcel = Ship(
            order, [.. (items.Length == 0 ? order.Lines.Select(l => (l.VariantId, l.ToSend)) : items).Where(i => i.Item2 > 0).Select(i => (order[i.Item1], i.Item2))], courier, number, null));
        return parcel!;
    }

    private (Line, int, bool) ComesOff(Line line, int units, bool back)
    {
        var unsent = Math.Min(units, line.ToSend);
        line.Gone += units;
        line.GoneAfterSent += units - unsent;
        if (back)
        {
            stock[line.VariantId] += units;
        }

        return (line, units, back);
    }

    private void Add(Order order, string variantId, int units)
    {
        stock[variantId] -= units;
        order.Lines.Add(new() { Id = NewId(), VariantId = variantId, Title = Title(variantId), Price = 100m, Ordered = units });
    }

    private static Parcel Ship(Order order, List<(Line Line, int Units)> items, string? courier, string? number, string? url)
    {
        foreach (var (line, units) in items)
        {
            line.Sent += units;
        }

        var parcel = new Parcel { Id = NewId(), At = Now(), Items = items, Courier = courier, Number = number, Url = url };
        order.Parcels.Add(parcel);
        return parcel;
    }

    public static string Title(string variantId) => variantId switch { "11" => "Forest honey", "12" => "Cold pressed oil", _ => $"Item {variantId}" };

    private static long NewId() => 7_000_000_000L + Interlocked.Increment(ref s_number);

    private static DateTimeOffset Now() => DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    // What it answers ----------------------------------------------------------------------------

    internal IReadOnlyList<JsonElement> ListSince(DateTimeOffset updatedAtMin)
    {
        lock (_gate)
        {
            return [.. _orders.Where(o => o.UpdatedAt >= updatedAtMin).OrderBy(o => o.UpdatedAt).ThenBy(o => o.Id).Select(Write)];
        }
    }

    internal JsonElement? Read(string orderId)
    {
        lock (_gate)
        {
            ReadOnes++;
            return _orders.FirstOrDefault(o => o.Key == orderId) is { } order ? Write(order) : null;
        }
    }

    public JsonElement Write(Order order)
    {
        static string At(DateTimeOffset at) => at.ToOffset(TimeSpan.FromHours(5.5)).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
        object LineJson(Line line) => new
        {
            id = line.Id,
            variant_id = long.Parse(line.VariantId, CultureInfo.InvariantCulture),
            title = line.Title,
            sku = "",
            quantity = line.Ordered,
            current_quantity = line.Left,
            fulfillable_quantity = line.ToSend,
            fulfillment_status = line.Sent == 0 ? null : line.ToSend == 0 ? "fulfilled" : "partial",
            price = Money(line.Price),
            total_discount = "0.00",
            discount_allocations = line.Discount > 0 ? new[] { new { amount = Money(line.Discount), discount_application_index = 0 } } : [],
            tax_lines = Array.Empty<object>(),
        };
        var refunded = order.GivenBack;
        var toSend = order.Lines.Sum(l => l.ToSend);
        return JsonSerializer.SerializeToElement(new
        {
            id = order.Id,
            name = order.Name,
            order_number = order.Id - 9_200_000_000L,
            created_at = At(order.At),
            updated_at = At(order.UpdatedAt),
            cancelled_at = order.CancelledAt is { } cancelled ? At(cancelled) : null,
            cancel_reason = order.CancelReason,
            currency = "INR",
            financial_status = refunded > 0 ? refunded >= order.Paid ? "refunded" : "partially_refunded"
                : order.Paid == 0 ? order.CancelledAt is null ? "pending" : "voided" : order.Paid >= order.Now ? "paid" : "partially_paid",
            fulfillment_status = order.Sent.Count == 0 ? null : toSend == 0 ? "fulfilled" : "partial",
            payment_gateway_names = new[] { order.IsCash ? "Cash on Delivery (COD)" : "razorpay" },
            email = $"buyer-{order.Id}@integration.test",
            note = order.Note,
            taxes_included = true,
            total_price = Money(order.Was),
            current_total_price = Money(order.Now),
            shipping_address = new { name = "Asha Rao", address1 = order.Address, city = "Bengaluru", zip = "560001", country_code = "IN" },
            shipping_lines = order.Delivery > 0 ? new[] { new { title = "Standard", price = Money(order.Delivery), discounted_price = Money(order.Delivery) } } : [],
            line_items = order.Lines.Select(LineJson),
            fulfillments = order.Parcels.Select(parcel => new
            {
                id = parcel.Id,
                status = parcel.IsUndone ? "cancelled" : "success",
                created_at = At(parcel.At),
                tracking_company = parcel.Courier,
                tracking_number = parcel.Number,
                tracking_numbers = parcel.Number is null ? [] : new[] { parcel.Number },
                tracking_url = parcel.Url,
                tracking_urls = parcel.Url is null ? [] : new[] { parcel.Url },
            }),
            refunds = order.Refunds.Select(refund => new
            {
                id = refund.Id,
                created_at = At(refund.At),
                note = refund.Note,
                refund_line_items = refund.Items.Select(item => new
                {
                    id = refund.Id * 10 + item.Line.Id % 10,
                    line_item_id = item.Line.Id,
                    quantity = item.Units,
                    restock_type = !item.Back ? "no_restock" : item.Line.GoneAfterSent > 0 ? "return" : "cancel",
                    subtotal = Math.Round(item.Line.Each * item.Units, 2),
                    total_tax = 0m,
                    line_item = LineJson(item.Line),
                }),
                transactions = refund.Money > 0
                    ? new[] { new { id = refund.Id + 1, kind = "refund", status = refund.Status, amount = Money(refund.Money) } }
                    : [],
            }),
        });
    }

    internal ShopifyOrderMoney? ReadMoney(string orderId)
    {
        lock (_gate)
        {
            return ShopifyOrderApi.Money(JsonSerializer.SerializeToElement(new
            {
                order = _orders.FirstOrDefault(o => o.Key == orderId) is { } order
                    ? new { netPaymentSet = Set(order.Paid - order.GivenBack), totalOutstandingSet = Set(order.Now - order.Goodwill - (order.Paid - order.GivenBack)) }
                    : null,
            }));
        }

        static object Set(decimal amount) => new { shopMoney = new { amount = amount.ToString("0.0#", CultureInfo.InvariantCulture) } };
    }

    /// <summary>An order is split by where its items are.</summary>
    internal ShopifySending? ReadSending(string orderId)
    {
        lock (_gate)
        {
            return ShopifyOrderApi.Sending(JsonSerializer.SerializeToElement(new
            {
                order = _orders.FirstOrDefault(o => o.Key == orderId) is { } order
                    ? new
                    {
                        cancelledAt = order.CancelledAt,
                        fulfillmentOrders = new
                        {
                            nodes = order.Lines.Where(_ => !order.IsElsewhere).GroupBy(l => l.Location).Select(place => new
                            {
                                id = $"gid://shopify/FulfillmentOrder/{order.Id}{place.Key}",
                                status = place.Sum(l => l.ToSend) == 0 ? "CLOSED" : order.IsOnHold || order.HeldAt == place.Key ? "ON_HOLD" : place.Any(l => l.Sent > 0) ? "IN_PROGRESS" : "OPEN",
                                assignedLocation = new { location = new { id = $"gid://shopify/Location/{place.Key}" } },
                                lineItems = new
                                {
                                    nodes = place.Select(l => new
                                    {
                                        id = $"gid://shopify/FulfillmentOrderLineItem/{l.Id}1",
                                        remainingQuantity = l.ToSend,
                                        lineItem = new { id = $"gid://shopify/LineItem/{l.Id}" },
                                    }),
                                },
                            }),
                        },
                        fulfillments = order.Parcels.Select(p => new
                        {
                            id = $"gid://shopify/Fulfillment/{p.Id}",
                            status = p.IsUndone ? "CANCELLED" : "SUCCESS",
                            createdAt = p.At,
                            trackingInfo = p.Courier is null && p.Number is null ? [] : new[] { new { company = p.Courier, number = p.Number, url = p.Url } },
                            fulfillmentLineItems = new { nodes = p.Items.Select(i => new { quantity = i.Units, lineItem = new { id = $"gid://shopify/LineItem/{i.Line.Id}" } }) },
                        }),
                    }
                    : null,
            }));
        }
    }

    /// <summary>Reads what would be sent to Shopify, and answers as it does.</summary>
    internal string Tell(string field, object variables)
    {
        lock (_gate)
        {
            Asked++;
            var asked = JsonSerializer.SerializeToElement(variables);
            var error = Refuses;
            long? parcelId = null;
            if (error is null)
            {
                (parcelId, error) = field switch
                {
                    "fulfillmentCreate" => Create(asked.GetProperty("fulfillment")),
                    "fulfillmentTrackingInfoUpdate" => Track(asked),
                    _ => Undo(asked),
                };
            }

            return LosesAnswers
                ? throw new ShopifyApiException("Shopify did not answer in time. Try again.")
                : ShopifyOrderApi.Done(JsonSerializer.SerializeToElement(new Dictionary<string, object>
                {
                    [field] = new
                    {
                        fulfillment = error is null ? new { id = $"gid://shopify/Fulfillment/{parcelId}" } : null,
                        userErrors = error is null ? [] : new[] { new { field = new[] { "fulfillment" }, message = error } },
                    },
                }), field);
        }
    }

    private static string Number(JsonElement owner, string property) => owner.GetProperty(property).GetString()!.Split('/')[^1];

    private static string? Text(JsonElement owner, string property) => owner.GetProperty(property).ValueKind == JsonValueKind.Null ? null : owner.GetProperty(property).GetString();

    private (long?, string?) Create(JsonElement asked)
    {
        var parts = asked.GetProperty("lineItemsByFulfillmentOrder").EnumerateArray().ToList();
        var order = _orders.Single(o => Number(parts[0], "fulfillmentOrderId").StartsWith(o.Key, StringComparison.Ordinal));
        if (order.IsOnHold || parts.Any(part => Number(part, "fulfillmentOrderId") == $"{order.Id}{order.HeldAt}"))
        {
            return (null, "Fulfillment order is on hold and can't be fulfilled.");
        }

        if (parts.Select(part => Number(part, "fulfillmentOrderId")).Distinct().Count() > 1)
        {
            return (null, "All fulfillment orders must be assigned to the same location.");
        }

        var items = parts.SelectMany(part => part.GetProperty("fulfillmentOrderLineItems").EnumerateArray())
            .Select(line => (order.Lines.Single(l => $"{l.Id}1" == Number(line, "id")), line.GetProperty("quantity").GetInt32())).ToList();
        if (items.Any(item => item.Item2 > item.Item1.ToSend))
        {
            return (null, "Invalid fulfillment order line item quantity requested.");
        }

        var tracking = asked.GetProperty("trackingInfo");
        var parcel = Ship(order, items, Text(tracking, "company"), Text(tracking, "number"), Text(tracking, "url"));
        parcel.Written.Add(asked.GetProperty("notifyCustomer").GetBoolean());
        order.UpdatedAt = Now();
        return (parcel.Id, null);
    }

    private (long?, string?) Track(JsonElement asked)
    {
        var (order, parcel) = Find(asked);
        var tracking = asked.GetProperty("tracking");
        (parcel.Courier, parcel.Number, parcel.Url) = (Text(tracking, "company"), Text(tracking, "number"), Text(tracking, "url"));
        parcel.Written.Add(asked.GetProperty("notify").GetBoolean());
        order.UpdatedAt = Now();
        return (parcel.Id, null);
    }

    private (long?, string?) Undo(JsonElement asked)
    {
        var (order, parcel) = Find(asked);
        if (parcel.IsUndone)
        {
            return (null, "Fulfillment is already cancelled.");
        }

        parcel.IsUndone = true;
        foreach (var (line, units) in parcel.Items)
        {
            line.Sent -= units;
        }

        order.UpdatedAt = Now();
        return (parcel.Id, null);
    }

    private (Order, Parcel) Find(JsonElement asked) =>
        _orders.SelectMany(o => o.Parcels.Select(p => (o, p))).Single(one => one.p.Id.ToString(CultureInfo.InvariantCulture) == Number(asked, "id"));
}

public sealed partial class FakeShopifyClient
{
    private readonly ConcurrentDictionary<string, FakeShopifyOrders> _shopOrders = new(StringComparer.OrdinalIgnoreCase);

    public FakeShopifyOrders Orders(string shopDomain) => _shopOrders.GetOrAdd(shopDomain, domain => new(Stock(domain)));

    /// <summary>The store's own orders, and any that a test wrote itself.</summary>
    public Task<ShopifyOrderPage> ListChangedOrdersAsync(
        string shopDomain, string accessToken, DateTimeOffset updatedAtMin, string? pageInfo, CancellationToken cancellationToken)
    {
        Stock(shopDomain).ThrowIfDown();
        static DateTimeOffset At(JsonElement order) => order.TryGetProperty("updated_at", out var updated) ? updated.GetDateTimeOffset()
            : ShopifyOrder.ProviderCreatedAt(order) ?? DateTimeOffset.MinValue;
        var written = _orders.TryGetValue(shopDomain, out var stored) ? stored.ToArray().Where(o => At(o) >= updatedAtMin) : [];
        List<JsonElement> orders = [.. written.Concat(Orders(shopDomain).ListSince(updatedAtMin)).OrderBy(At)];
        if (!_paging.TryGetValue(shopDomain, out var paging))
        {
            return Task.FromResult(new ShopifyOrderPage(orders, null));
        }

        var from = pageInfo is null ? 0 : int.Parse(pageInfo, CultureInfo.InvariantCulture);
        var next = from + paging.PageSize;
        return Task.FromResult(new ShopifyOrderPage([.. orders.Skip(from).Take(paging.PageSize)], next < orders.Count ? next.ToString(CultureInfo.InvariantCulture) : null));
    }

    public Task<JsonElement?> ReadOrderAsync(string shopDomain, string accessToken, string orderId, CancellationToken cancellationToken)
    {
        Stock(shopDomain).ThrowIfDown();
        Orders(shopDomain).ThrowIfBroken(orderId);
        return Task.FromResult(
            Orders(shopDomain).Read(orderId)
            ?? (_orders.TryGetValue(shopDomain, out var stored) ? stored.ToArray().Where(o => o.GetProperty("id").GetRawText() == orderId).Select(o => (JsonElement?)o).LastOrDefault() : null));
    }

    public Task<ShopifyOrderMoney?> ReadOrderMoneyAsync(string shopDomain, string accessToken, string orderId, CancellationToken cancellationToken)
    {
        Stock(shopDomain).ThrowIfDown();
        Orders(shopDomain).ThrowIfBroken(orderId);
        return Task.FromResult(Orders(shopDomain).ReadMoney(orderId));
    }

    public Task<ShopifySending?> ReadSendingAsync(string shopDomain, string accessToken, string orderId, CancellationToken cancellationToken)
    {
        Stock(shopDomain).ThrowIfDown();
        Orders(shopDomain).ThrowIfBroken(orderId);
        return Task.FromResult(Orders(shopDomain).ReadSending(orderId));
    }

    public Task<string> SendOrderAsync(
        string shopDomain, string accessToken, IReadOnlyList<ShopifyToSend> parts, string? courier, string? number, string? url, bool notify,
        CancellationToken cancellationToken) =>
        TellAsync(shopDomain, "fulfillmentCreate", ShopifyOrderApi.SendVariables(parts, courier, number, url, notify));

    public Task ChangeTrackingAsync(
        string shopDomain, string accessToken, string parcelId, string? courier, string? number, string? url, bool notify, CancellationToken cancellationToken) =>
        TellAsync(shopDomain, "fulfillmentTrackingInfoUpdate", ShopifyOrderApi.TrackingVariables(parcelId, courier, number, url, notify));

    public Task UndoSendingAsync(string shopDomain, string accessToken, string parcelId, CancellationToken cancellationToken) =>
        TellAsync(shopDomain, "fulfillmentCancel", new { id = ShopifyOrderApi.Gid("Fulfillment", parcelId) });

    private async Task<string> TellAsync(string shopDomain, string field, object variables)
    {
        Stock(shopDomain).ThrowIfDown();
        await Orders(shopDomain).HoldAsync();
        return Orders(shopDomain).Tell(field, variables);
    }
}
