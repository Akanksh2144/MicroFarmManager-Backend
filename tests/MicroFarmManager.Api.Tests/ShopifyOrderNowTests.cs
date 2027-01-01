using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class ShopifyOrderNowTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    /// <summary>One of three honeys was given back and put back, both oils came off and were lost, and one parcel was undone.</summary>
    private const string Changed = """
        {"id": 9001, "name": "#1001", "currency": "INR", "taxes_included": true, "created_at": "2027-01-02T10:00:00+05:30",
         "updated_at": "2027-01-02T12:30:00+05:30", "cancel_reason": null, "fulfillment_status": "partial", "financial_status": "partially_refunded",
         "total_price": "500.00", "current_total_price": "200.00",
         "line_items": [
           {"id": 1, "variant_id": 11, "title": "Forest honey", "variant_title": "500 g", "quantity": 3, "current_quantity": 2, "price": "100.00", "tax_lines": [{"rate": 0.05}]},
           {"id": 2, "variant_id": 12, "title": "Cold pressed oil", "variant_title": "Default Title", "quantity": 2, "current_quantity": 0, "price": "100.00", "tax_lines": []}
         ],
         "fulfillments": [
           {"id": 72, "status": "success", "created_at": "2027-01-02T12:00:00+05:30", "tracking_company": "DTDC", "tracking_number": "D2", "tracking_numbers": ["D2", "D3"], "tracking_url": "https://example.com/D2", "tracking_urls": ["https://example.com/D2"]},
           {"id": 71, "status": "cancelled", "created_at": "2027-01-02T11:00:00+05:30", "tracking_company": "DTDC", "tracking_number": "D1", "tracking_numbers": ["D1"]}
         ],
         "refunds": [
           {"id": 52, "created_at": "2027-01-02T12:30:00+05:30", "note": "Broken lid",
            "refund_line_items": [{"id": 1, "line_item_id": 1, "quantity": 1, "restock_type": "return", "subtotal": "100.00", "total_tax": "4.76"}],
            "transactions": [{"id": 61, "kind": "refund", "status": "success", "amount": "100.00"}, {"id": 62, "kind": "refund", "status": "pending", "amount": "20.00"},
                             {"id": 63, "kind": "refund", "status": "failure", "amount": "10.00"}, {"id": 64, "kind": "void", "status": "success", "amount": "5.00"}]},
           {"id": 51, "created_at": "2027-01-02T10:30:00+05:30", "note": null,
            "refund_line_items": [{"id": 2, "line_item_id": 2, "quantity": 2, "restock_type": "no_restock", "subtotal": "200.00", "total_tax": "0.00"}], "transactions": []}
         ]}
        """;

    [Fact]
    public void WhatIsStillOnItIsTheOrder()
    {
        var now = ShopifyOrderNow.Read(Json(Changed));
        var line = Assert.Single(now.Order.Lines);
        Assert.Equal(("1", 2), (line.LineId, line.Quantity));
        Assert.Equal((200m, false, true), (now.Worth!.Value, now.IsAllSent, now.HasMoneyBack));
        Assert.Equal(new DateTimeOffset(2027, 1, 2, 7, 0, 0, TimeSpan.Zero), now.UpdatedAt);

        // As it was ordered, both lines are there.
        Assert.Equal([3, 2], ShopifyOrder.Parse(Json(Changed)).Lines.Select(l => l.Quantity));
    }

    [Fact]
    public void RefundsSayWhatCameBackAndWhereTheMoneyIs()
    {
        var refunds = ShopifyOrderNow.Read(Json(Changed)).Refunds;
        Assert.Equal(["51", "52"], refunds.Select(r => r.Id));

        // Taking items off an order makes a refund without money.
        Assert.Empty(refunds[0].Payments);
        Assert.Equal(new ShopifyRefundItem("2", "Cold pressed oil", 2, 200m, 0m, 0m, CameBack: false), Assert.Single(refunds[0].Items));
        Assert.Equal(new ShopifyRefundItem("1", "Forest honey - 500 g", 1, 100m, 4.76m, 5m, CameBack: true), Assert.Single(refunds[1].Items));
        Assert.Equal([new("61", 100m, "refunded"), new("62", 20m, "on_its_way"), new("63", 10m, "failed")], refunds[1].Payments);
    }

    [Fact]
    public void AnUndoneParcelIsNotSent()
    {
        var parcel = Assert.Single(ShopifyOrderNow.Read(Json(Changed)).Parcels);
        Assert.Equal(("72", new ShopifyTracking("DTDC", "D2, D3", "https://example.com/D2")), (parcel.Id, parcel.Tracking));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("not a link")]
    [InlineData("https://example.com/a b")]
    [InlineData("")]
    public void OnlyAWebAddressIsATrackingLink(string url) => Assert.Null(ShopifyTracking.Of("DTDC", ["D1"], url).Url);

    [Fact]
    public void TrackingThatIsTooLongIsCut()
    {
        var tracking = ShopifyTracking.Of(new string('c', 200), [" D1 ", null, "D1", new string('9', 200)], "https://example.com/" + new string('x', 600));
        Assert.Equal((ShopifyTracking.MostText, ShopifyTracking.MostText, (string?)null), (tracking.Courier!.Length, tracking.Number!.Length, tracking.Url));
        Assert.True(ShopifyTracking.Of(" ", [], null).IsEmpty);
    }

    [Fact]
    public void AnOrderWithAlmostNothingIsStillRead()
    {
        var now = ShopifyOrderNow.Read(Json("""{"id": 1, "line_items": [], "refunds": null}"""));
        Assert.Empty(now.Refunds);
        Assert.Empty(now.Parcels);
        Assert.Null(now.UpdatedAt);
        Assert.Null(now.Worth);
    }

    // Sending ------------------------------------------------------------------------------------

    [Fact]
    public void WhatIsLeftToSendIsSplitByPlace()
    {
        var sending = ShopifyOrderApi.Sending(Json("""
            {"order": {"cancelledAt": null,
              "fulfillmentOrders": {"nodes": [
                {"id": "gid://shopify/FulfillmentOrder/31", "status": "OPEN", "assignedLocation": {"location": {"id": "gid://shopify/Location/501"}},
                 "lineItems": {"nodes": [{"id": "gid://shopify/FulfillmentOrderLineItem/41", "remainingQuantity": 2, "lineItem": {"id": "gid://shopify/LineItem/1"}},
                                         {"id": "gid://shopify/FulfillmentOrderLineItem/42", "remainingQuantity": 0, "lineItem": {"id": "gid://shopify/LineItem/2"}}]}},
                {"id": "gid://shopify/FulfillmentOrder/32", "status": "ON_HOLD", "assignedLocation": {"location": null},
                 "lineItems": {"nodes": [{"id": "gid://shopify/FulfillmentOrderLineItem/43", "remainingQuantity": 1, "lineItem": null}]}},
                {"id": "gid://shopify/FulfillmentOrder/33", "status": "CLOSED", "assignedLocation": {"location": null},
                 "lineItems": {"nodes": [{"id": "gid://shopify/FulfillmentOrderLineItem/44", "remainingQuantity": 1, "lineItem": null}]}}]},
              "fulfillments": [
                {"id": "gid://shopify/Fulfillment/71", "status": "CANCELLED", "createdAt": "2027-01-02T05:00:00Z", "trackingInfo": []},
                {"id": "gid://shopify/Fulfillment/72", "status": "SUCCESS", "createdAt": "2027-01-02T06:00:00Z", "trackingInfo": [{"company": "DTDC", "number": "D2", "url": null}],
                 "fulfillmentLineItems": {"nodes": [{"quantity": 2, "lineItem": {"id": "gid://shopify/LineItem/1"}}, {"quantity": 1, "lineItem": {"id": "gid://shopify/LineItem/1"}}]}}]}}
            """))!;
        Assert.False(sending.IsCancelled);
        Assert.Equal([("31", "501", false), ("32", "", true)], sending.ToSend.Select(part => (part.Id, part.LocationId, part.IsHeld)));
        Assert.Equal(new ShopifyToSendLine("41", "1", 2), Assert.Single(sending.ToSend[0].Lines));
        var sent = Assert.Single(sending.Sent);
        Assert.Equal(("72", new DateTimeOffset(2027, 1, 2, 6, 0, 0, TimeSpan.Zero), "DTDC", "D2", (string?)null), (sent.Id, sent.CreatedAt, sent.Courier, sent.Number, sent.Url));
        Assert.Equal(new Dictionary<string, int> { ["1"] = 3 }, sent.Units);
        Assert.Null(ShopifyOrderApi.Sending(Json("""{"order": null}""")));
    }

    [Fact]
    public void ALinkIsOnlySentWithANumber()
    {
        var part = new ShopifyToSend("31", "501", false, [new("41", "1", 2)]);
        var asked = JsonSerializer.SerializeToElement(ShopifyOrderApi.SendVariables([part], "DTDC", null, "https://example.com", notify: false)).GetProperty("fulfillment");
        Assert.Equal(JsonValueKind.Null, asked.GetProperty("trackingInfo").GetProperty("url").ValueKind);
        Assert.False(asked.GetProperty("notifyCustomer").GetBoolean());
        var place = asked.GetProperty("lineItemsByFulfillmentOrder")[0];
        Assert.Equal("gid://shopify/FulfillmentOrder/31", place.GetProperty("fulfillmentOrderId").GetString());
        Assert.Equal(2, place.GetProperty("fulfillmentOrderLineItems")[0].GetProperty("quantity").GetInt32());
    }

    [Fact]
    public void ANoIsGivenInShopifysWords()
    {
        Assert.Equal("72", ShopifyOrderApi.Done(Json("""{"fulfillmentCreate": {"fulfillment": {"id": "gid://shopify/Fulfillment/72"}, "userErrors": []}}"""), "fulfillmentCreate"));
        var refused = Assert.Throws<ShopifyRefusedException>(() => ShopifyOrderApi.Done(
            Json("""{"fulfillmentCreate": {"fulfillment": null, "userErrors": [{"field": null, "message": "It's on hold."}, {"field": null, "message": "Try later."}]}}"""), "fulfillmentCreate"));
        Assert.Contains("It's on hold. Try later.", refused.Message, StringComparison.Ordinal);
        Assert.Throws<ShopifyApiException>(() => ShopifyOrderApi.Done(Json("{}"), "fulfillmentCreate"));
    }

    [Fact]
    public void WhatTheyStillOweCanBeBelowZero() => Assert.Equal(
        new ShopifyOrderMoney(300m, -20.5m),
        ShopifyOrderApi.Money(Json("""{"order": {"netPaymentSet": {"shopMoney": {"amount": "300.0"}}, "totalOutstandingSet": {"shopMoney": {"amount": "-20.5"}}}}""")));
}
