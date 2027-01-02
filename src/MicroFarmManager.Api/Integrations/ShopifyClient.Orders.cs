using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using static MicroFarmManager.Api.Integrations.StorefrontJson;

namespace MicroFarmManager.Api.Integrations;

/// <param name="Kept">What the customer paid, less what went back.</param>
/// <param name="Due">What they still have to pay. Below zero when they should get some back.</param>
public sealed record ShopifyOrderMoney(decimal Kept, decimal Due);

/// <param name="LineId">The order's own line. Null when Shopify didn't say.</param>
public sealed record ShopifyToSendLine(string Id, string? LineId, int Units);

/// <summary>What's left to send from one place.</summary>
/// <param name="IsHeld">Shopify doesn't let anyone send it yet.</param>
public sealed record ShopifyToSend(string Id, string LocationId, bool IsHeld, IReadOnlyList<ShopifyToSendLine> Lines);

/// <summary>A parcel that was sent and not undone.</summary>
/// <param name="Units">By the order's line: how many are in it.</param>
public sealed record ShopifySent(
    string Id, DateTimeOffset CreatedAt, string? Courier, string? Number, string? Url, IReadOnlyDictionary<string, int> Units);

public sealed record ShopifySending(bool IsCancelled, IReadOnlyList<ShopifyToSend> ToSend, IReadOnlyList<ShopifySent> Sent);

/// <summary>What's asked of Shopify about its orders, and how to read its answers.</summary>
public static class ShopifyOrderApi
{
    public const string MoneyQuery = """
        query OrderMoney($id: ID!) {
          order(id: $id) {
            netPaymentSet { shopMoney { amount } }
            totalOutstandingSet { shopMoney { amount } }
          }
        }
        """;

    /// <summary>An order is split by where its items are. Only what our app may send comes back.</summary>
    public const string SendingQuery = """
        query Sending($id: ID!) {
          order(id: $id) {
            cancelledAt
            fulfillmentOrders(first: 20) {
              nodes {
                id status
                assignedLocation { location { id } }
                lineItems(first: 100) { nodes { id remainingQuantity lineItem { id } } }
              }
            }
            fulfillments(first: 50) {
              id status createdAt
              trackingInfo(first: 10) { company number url }
              fulfillmentLineItems(first: 100) { nodes { quantity lineItem { id } } }
            }
          }
        }
        """;

    public const string SendQuery = """
        mutation Send($fulfillment: FulfillmentInput!) {
          fulfillmentCreate(fulfillment: $fulfillment) { fulfillment { id } userErrors { field message } }
        }
        """;

    public const string TrackingQuery = """
        mutation Tracking($id: ID!, $tracking: FulfillmentTrackingInput!, $notify: Boolean) {
          fulfillmentTrackingInfoUpdate(fulfillmentId: $id, trackingInfoInput: $tracking, notifyCustomer: $notify) {
            fulfillment { id } userErrors { field message }
          }
        }
        """;

    public const string UndoQuery = """
        mutation Undo($id: ID!) {
          fulfillmentCancel(id: $id) { fulfillment { id } userErrors { field message } }
        }
        """;

    public static object SendVariables(IReadOnlyList<ShopifyToSend> parts, string? courier, string? number, string? url, bool notify) => new
    {
        fulfillment = new
        {
            lineItemsByFulfillmentOrder = parts.Select(part => new
            {
                fulfillmentOrderId = Gid("FulfillmentOrder", part.Id),
                fulfillmentOrderLineItems = part.Lines.Select(line => new { id = Gid("FulfillmentOrderLineItem", line.Id), quantity = line.Units }),
            }),
            trackingInfo = Tracking(courier, number, url),
            notifyCustomer = notify,
        },
    };

    public static object TrackingVariables(string parcelId, string? courier, string? number, string? url, bool notify) =>
        new { id = Gid("Fulfillment", parcelId), tracking = Tracking(courier, number, url), notify };

    /// <summary>Shopify only takes a link together with a number.</summary>
    private static object Tracking(string? courier, string? number, string? url) =>
        new { company = courier, number, url = number is null ? null : url };

    public static ShopifyOrderMoney? Money(JsonElement data) =>
        data.TryGetProperty("order", out var order) && order.ValueKind == JsonValueKind.Object
            ? new(Amount(order, "netPaymentSet"), Amount(order, "totalOutstandingSet"))
            : null;

    public static ShopifySending? Sending(JsonElement data)
    {
        if (!data.TryGetProperty("order", out var order) || order.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var parts = new List<ShopifyToSend>();
        foreach (var part in Nodes(order, "fulfillmentOrders"))
        {
            var status = Text(part, "status");
            if (status is not ("OPEN" or "IN_PROGRESS" or "ON_HOLD" or "SCHEDULED"))
            {
                continue;
            }

            var lines = Nodes(part, "lineItems").Select(line => new ShopifyToSendLine(Number(line, "id")!, LineId(line), Units(line, "remainingQuantity")))
                .Where(line => line.Units > 0).ToList();
            if (lines.Count > 0)
            {
                var location = part.TryGetProperty("assignedLocation", out var assigned) && assigned.ValueKind == JsonValueKind.Object
                    && assigned.TryGetProperty("location", out var place) && place.ValueKind == JsonValueKind.Object ? Number(place, "id") : null;
                parts.Add(new(Number(part, "id")!, location ?? "", status is "ON_HOLD" or "SCHEDULED", lines));
            }
        }

        var sent = Each(order, "fulfillments").Where(parcel => Text(parcel, "status") == "SUCCESS").Select(parcel =>
        {
            var tracking = Each(parcel, "trackingInfo").ToList();
            return new ShopifySent(
                Number(parcel, "id")!,
                parcel.TryGetProperty("createdAt", out var at) && at.TryGetDateTimeOffset(out var createdAt) ? createdAt.ToUniversalTime() : DateTimeOffset.MinValue,
                tracking.Select(t => Text(t, "company")).FirstOrDefault(company => company is not null),
                tracking.Select(t => Text(t, "number")).FirstOrDefault(number => number is not null),
                tracking.Select(t => Text(t, "url")).FirstOrDefault(url => url is not null),
                Nodes(parcel, "fulfillmentLineItems").GroupBy(line => LineId(line) ?? "").ToDictionary(same => same.Key, same => same.Sum(line => Units(line, "quantity"))));
        });
        return new(Text(order, "cancelledAt") is not null, parts, [.. sent.OrderBy(parcel => parcel.CreatedAt)]);
    }

    private static string? LineId(JsonElement item) =>
        item.TryGetProperty("lineItem", out var line) && line.ValueKind == JsonValueKind.Object ? Number(line, "id") : null;

    private static int Units(JsonElement item, string property) => item.TryGetProperty(property, out var value) && value.TryGetInt32(out var units) ? units : 0;

    /// <param name="field">The question that was asked, such as fulfillmentCreate.</param>
    public static string Done(JsonElement data, string field)
    {
        if (!data.TryGetProperty(field, out var answer) || answer.ValueKind != JsonValueKind.Object)
        {
            throw new ShopifyApiException("Shopify sent back something we couldn't read.");
        }

        var errors = Each(answer, "userErrors").Select(error => Text(error, "message")).OfType<string>().ToList();
        return errors.Count == 0 && answer.TryGetProperty("fulfillment", out var parcel) && parcel.ValueKind == JsonValueKind.Object && Number(parcel, "id") is { } id
            ? id
            : throw new ShopifyRefusedException(errors.Count == 0 ? "Shopify didn't say why." : string.Join(" ", errors));
    }

    public static string Gid(string kind, string id) => $"gid://shopify/{kind}/{id}";

    private static decimal Amount(JsonElement order, string property) =>
        order.TryGetProperty(property, out var set) && set.ValueKind == JsonValueKind.Object
        && set.TryGetProperty("shopMoney", out var money) && money.ValueKind == JsonValueKind.Object ? Decimal(money, "amount") : 0m;

    private static IEnumerable<JsonElement> Nodes(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Object ? Each(list, "nodes") : [];

    /// <summary>The number at the end of "gid://shopify/Fulfillment/123", which is what the rest of Shopify calls it.</summary>
    private static string? Number(JsonElement owner, string property) => Text(owner, property) is { } id ? id[(id.LastIndexOf('/') + 1)..] : null;
}

public sealed partial class ShopifyClient
{
    public async Task<ShopifyOrderPage> ListChangedOrdersAsync(
        string shopDomain, string accessToken, DateTimeOffset updatedAtMin, string? pageInfo, CancellationToken cancellationToken)
    {
        var path = pageInfo is null
            ? $"orders.json?status=any&limit={PageSize}&order=updated_at%20asc&updated_at_min={Uri.EscapeDataString(updatedAtMin.ToString("o", CultureInfo.InvariantCulture))}"
            : $"orders.json?limit={PageSize}&page_info={Uri.EscapeDataString(pageInfo)}";
        return await ReadOrdersAsync(shopDomain, accessToken, path, cancellationToken);
    }

    public async Task<JsonElement?> ReadOrderAsync(string shopDomain, string accessToken, string orderId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Get, shopDomain, accessToken, $"orders/{Uri.EscapeDataString(orderId)}.json", null, cancellationToken);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            return body.GetProperty("order").Clone();
        }
        catch (ShopifyApiException exception) when (exception.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<ShopifyOrderMoney?> ReadOrderMoneyAsync(string shopDomain, string accessToken, string orderId, CancellationToken cancellationToken) =>
        ShopifyOrderApi.Money(Data(
            await AskAsync(shopDomain, accessToken, ShopifyOrderApi.MoneyQuery, new { id = ShopifyOrderApi.Gid("Order", orderId) }, cancellationToken),
            "what was paid for an order"));

    public async Task<ShopifySending?> ReadSendingAsync(string shopDomain, string accessToken, string orderId, CancellationToken cancellationToken) =>
        ShopifyOrderApi.Sending(Data(
            await AskAsync(shopDomain, accessToken, ShopifyOrderApi.SendingQuery, new { id = ShopifyOrderApi.Gid("Order", orderId) }, cancellationToken),
            "what's left to send"));

    public Task<string> SendOrderAsync(
        string shopDomain, string accessToken, IReadOnlyList<ShopifyToSend> parts, string? courier, string? number, string? url, bool notify,
        CancellationToken cancellationToken) =>
        TellAsync(shopDomain, accessToken, ShopifyOrderApi.SendQuery, ShopifyOrderApi.SendVariables(parts, courier, number, url, notify), "fulfillmentCreate", cancellationToken);

    public Task ChangeTrackingAsync(
        string shopDomain, string accessToken, string parcelId, string? courier, string? number, string? url, bool notify, CancellationToken cancellationToken) =>
        TellAsync(
            shopDomain, accessToken, ShopifyOrderApi.TrackingQuery, ShopifyOrderApi.TrackingVariables(parcelId, courier, number, url, notify),
            "fulfillmentTrackingInfoUpdate", cancellationToken);

    public Task UndoSendingAsync(string shopDomain, string accessToken, string parcelId, CancellationToken cancellationToken) =>
        TellAsync(
            shopDomain, accessToken, ShopifyOrderApi.UndoQuery, new { id = ShopifyOrderApi.Gid("Fulfillment", parcelId) }, "fulfillmentCancel", cancellationToken);

    private async Task<string> TellAsync(
        string shopDomain, string accessToken, string question, object variables, string field, CancellationToken cancellationToken) =>
        ShopifyOrderApi.Done(Data(await AskAsync(shopDomain, accessToken, question, variables, cancellationToken), "an order"), field);
}
