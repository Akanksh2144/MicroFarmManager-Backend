using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class ShopifyStockApiTests
{
    private static readonly ShopifyStockChange[] TwoItems = [new("11", "81", -2), new("12", "82", 5)];

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    [Fact]
    public void AsksForTheSameChangeUnderTheSameCode()
    {
        var code = Guid.NewGuid();
        var asked = JsonSerializer.SerializeToElement(ShopifyStockApi.ChangeVariables(code, "501", "correction", TwoItems));
        Assert.Equal(code.ToString(), asked.GetProperty("code").GetString());
        Assert.Equal("gid://shopify/Location/501", asked.GetProperty("location").GetString());
        var input = asked.GetProperty("input");
        Assert.Equal(("available", "correction"), (input.GetProperty("name").GetString(), input.GetProperty("reason").GetString()));
        var first = input.GetProperty("changes")[0];
        Assert.Equal(("gid://shopify/InventoryItem/81", -2), (first.GetProperty("inventoryItemId").GetString(), first.GetProperty("delta").GetInt32()));
        Assert.Equal(JsonValueKind.Null, first.GetProperty("changeFromQuantity").ValueKind);
        Assert.Equal(asked.GetRawText(), JsonSerializer.Serialize(ShopifyStockApi.ChangeVariables(code, "501", "correction", TwoItems)));
    }

    [Fact]
    public void ReadsWhatIsLeftAfterEachChange()
    {
        var result = ShopifyStockApi.Changed(Json("""
            {"inventoryAdjustQuantities": {"userErrors": [], "inventoryAdjustmentGroup": {"changes": [
              {"delta": 5, "quantityAfterChange": 9, "item": {"id": "gid://shopify/InventoryItem/82", "inventoryLevel": null}},
              {"delta": -2, "quantityAfterChange": null, "item": {"id": "gid://shopify/InventoryItem/81", "inventoryLevel": {"quantities": [{"quantity": -1}]}}}
            ]}}}
            """), TwoItems);
        Assert.Null(result.Error);
        Assert.Equal([new("11", true, -1, null), new("12", true, 9, null)], result.Answers);
    }

    [Fact]
    public void TakesItsWordWhenNothingIsWrongButNoChangesAreListed()
    {
        var result = ShopifyStockApi.Changed(Json("""{"inventoryAdjustQuantities": {"userErrors": [], "inventoryAdjustmentGroup": null}}"""), TwoItems);
        Assert.All(result.Answers, answer => Assert.Equal((true, (int?)null, (string?)null), (answer.IsTaken, answer.CountAfter, answer.Problem)));
    }

    [Fact]
    public void OneBadItemIsNamedAndNothingElseIsGuessed()
    {
        var result = ShopifyStockApi.Changed(Json("""
            {"inventoryAdjustQuantities": {"inventoryAdjustmentGroup": null, "userErrors": [
              {"field": ["input", "changes", "1", "locationId"], "message": "The item is not stocked at the location.", "code": "ITEM_NOT_STOCKED_AT_LOCATION"}
            ]}}
            """), TwoItems);
        Assert.Equal("The item is not stocked at the location.", result.Error);
        Assert.Equal([new("11", false, null, null), new("12", false, null, ShopifyStockProblems.NotHere)], result.Answers);
    }

    [Theory]
    [InlineData("""{"inventoryAdjustQuantities": null}""")]
    [InlineData("""{}""")]
    [InlineData("""{"inventoryAdjustQuantities": {"userErrors": [{"field": null, "message": "Busy", "code": "IDEMPOTENCY_CONCURRENT_REQUEST"}]}}""")]
    [InlineData("""{"inventoryAdjustQuantities": {"userErrors": [{"field": null, "message": "Busy", "code": "SERVICE_UNAVAILABLE"}]}}""")]
    public void AnAnswerThatMayStillComeIsNotARefusal(string answer) =>
        Assert.Throws<ShopifyApiException>(() => ShopifyStockApi.Changed(Json(answer), TwoItems));

    [Fact]
    public void SaysWhoseFaultItIs()
    {
        Assert.Equal(ShopifyStockErrors.NotAnswering, ShopifyStockErrors.Of(new OperationCanceledException()));
        Assert.Equal(ShopifyStockErrors.NotAnswering, ShopifyStockErrors.Of(new ShopifyApiException("Shopify did not answer in time. Try again.")));
        Assert.Equal(ShopifyStockErrors.Refused, ShopifyStockErrors.Of(new ShopifyRefusedStockException("No")));
        Assert.Equal(ShopifyStockErrors.Trouble, ShopifyStockErrors.Of(new InvalidOperationException()));
    }

    [Fact]
    public void ReadsCountsAndWhyAnItemHasNone()
    {
        var counts = ShopifyStockApi.Counts(Json("""
            {"nodes": [
              {"id": "gid://shopify/ProductVariant/1", "inventoryPolicy": "DENY", "inventoryItem": {"id": "a", "tracked": true, "inventoryLevel": {"quantities": [{"quantity": 7}]}}},
              {"id": "gid://shopify/ProductVariant/2", "inventoryPolicy": "CONTINUE", "inventoryItem": {"id": "b", "tracked": true, "inventoryLevel": {"quantities": [{"quantity": -3}]}}},
              {"id": "gid://shopify/ProductVariant/3", "inventoryPolicy": "DENY", "inventoryItem": {"id": "c", "tracked": false, "inventoryLevel": null}},
              {"id": "gid://shopify/ProductVariant/4", "inventoryPolicy": "DENY", "inventoryItem": {"id": "d", "tracked": true, "inventoryLevel": null}},
              null, {}
            ]}
            """), ["1", "2", "3", "4", "5"]);
        Assert.Equal(
            [
                new("1", 7, null, false, false),
                new("2", -3, null, true, false),
                new("3", null, ShopifyStockProblems.NotCounted, false, false),
                new("4", null, ShopifyStockProblems.NotHere, false, false),
                new("5", null, null, false, true),
            ],
            counts);
    }
}
