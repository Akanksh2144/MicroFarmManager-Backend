using System.Net;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class ShopifyCatalogTests
{
    private const string Shirt = """
        {
          "shop": { "currencyCode": "inr", "taxesIncluded": true },
          "productsCount": { "count": 41 },
          "products": {
            "pageInfo": { "hasNextPage": true, "endCursor": "abc" },
            "nodes": [{
              "id": "gid://shopify/Product/1", "title": " Block print tee ", "descriptionHtml": "<p>Soft</p>", "status": "DRAFT", "productType": "",
              "options": [{ "name": "Colour", "position": 2 }, { "name": "Size", "position": 1 }],
              "media": { "nodes": [
                { "id": "gid://shopify/Video/9" },
                { "id": "gid://shopify/MediaImage/5", "image": { "url": "https://cdn.shopify.com/a.jpg", "altText": null } },
                { "id": "gid://shopify/MediaImage/6", "image": { "url": "https://cdn.shopify.com/b.jpg", "altText": "Blue" } },
                { "id": "gid://shopify/MediaImage/7", "image": null }
              ] },
              "variants": {
                "pageInfo": { "hasNextPage": false },
                "nodes": [
                  {
                    "id": "gid://shopify/ProductVariant/11", "sku": "TEE S/RED", "barcode": "8901234567890", "price": "499.00", "compareAtPrice": "799.00",
                    "selectedOptions": [{ "name": "Colour", "value": "Red" }, { "name": "Size", "value": "S" }],
                    "media": { "nodes": [] },
                    "inventoryItem": { "harmonizedSystemCode": null, "countryCodeOfOrigin": null, "measurement": { "weight": { "value": 0.5, "unit": "KILOGRAMS" } } }
                  },
                  {
                    "id": "gid://shopify/ProductVariant/12", "sku": "", "barcode": null, "price": "499.50", "compareAtPrice": null,
                    "selectedOptions": [{ "name": "Size", "value": "S" }, { "name": "Colour", "value": "Blue" }],
                    "media": { "nodes": [{ "id": "gid://shopify/MediaImage/6" }] },
                    "inventoryItem": { "harmonizedSystemCode": "610910", "countryCodeOfOrigin": "IN", "measurement": { "weight": { "value": 0.0, "unit": "KILOGRAMS" } } }
                  }
                ]
              }
            }]
          }
        }
        """;

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    [Fact]
    public void AProductKeepsItsSizesColoursPricesAndPhotos()
    {
        var page = ShopifyCatalog.Parse(Json(Shirt));

        Assert.Equal(("abc", 41, "INR", true), (page.NextCursor, page.Total, page.Currency, page.TaxesIncluded));
        var shirt = Assert.Single(page.Products);
        Assert.Equal(("Block print tee", "draft", null), (shirt.Title, shirt.Status, shirt.ProductType));
        Assert.Equal(["Size", "Colour"], shirt.OptionNames);
        Assert.Equal(("610910", "IN"), (shirt.HsCode, shirt.OriginCountry));
        Assert.Equal(["https://cdn.shopify.com/a.jpg", "https://cdn.shopify.com/b.jpg"], shirt.Photos.Select(p => p.Url));
        Assert.False(shirt.TooManyVariants);

        var red = shirt.Variants[0];
        Assert.Equal(["S", "Red"], red.Options);
        Assert.Equal((499m, 799m, 500m, null), (red.Price, red.CompareAtPrice, red.WeightGrams, red.PhotoIndex));
        Assert.Equal(("11", "tee-s-red", "8901234567890"), (red.Id, red.ExternalKey, red.Barcode));
        var blue = shirt.Variants[1];
        Assert.Equal((499.5m, null, null, 1), (blue.Price, blue.CompareAtPrice, blue.WeightGrams, blue.PhotoIndex));
    }

    [Fact]
    public void AnItemHasTheSameKeyInTheListAndInAnOrder()
    {
        var variants = Assert.Single(ShopifyCatalog.Parse(Json(Shirt)).Products).Variants;
        var order = ShopifyOrder.Parse(Json("""
            {
              "id": 1, "name": "#1", "currency": "INR", "line_items": [
                { "id": 1, "variant_id": 11, "sku": "TEE S/RED", "title": "Block print tee", "quantity": 1, "price": "499.00" },
                { "id": 2, "variant_id": 12, "sku": "", "title": "Block print tee", "quantity": 1, "price": "499.50" }
              ]
            }
            """));

        Assert.Equal(order.Lines.Select(l => l.Key), variants.Select(v => v.ExternalKey));
        Assert.Equal("variant-12", variants[1].ExternalKey);
    }

    [Fact]
    public void AProductWithoutSizesHasOneWithNoOptions()
    {
        var page = ShopifyCatalog.Parse(Json("""
            {
              "shop": { "currencyCode": "INR", "taxesIncluded": false },
              "products": { "pageInfo": { "hasNextPage": false, "endCursor": "z" }, "nodes": [{
                "id": "gid://shopify/Product/2", "title": "Honey", "status": "ACTIVE", "options": [{ "name": "Title", "position": 1 }],
                "variants": { "pageInfo": { "hasNextPage": true }, "nodes": [{
                  "id": "gid://shopify/ProductVariant/21", "price": "299.00", "selectedOptions": [{ "name": "Title", "value": "Default Title" }] }] }
              }] }
            }
            """));

        Assert.Equal((null, null, false), (page.NextCursor, page.Total, page.TaxesIncluded));
        var honey = Assert.Single(page.Products);
        Assert.Empty(honey.OptionNames);
        Assert.Empty(Assert.Single(honey.Variants).Options);
        Assert.Empty(honey.Photos);
        Assert.True(honey.TooManyVariants);
    }

    [Theory]
    [InlineData("""{ "data": {} }""", null)]
    [InlineData("""{ "errors": [{ "message": "Throttled", "extensions": { "code": "THROTTLED" } }] }""", "THROTTLED")]
    [InlineData("""{ "errors": [{ "message": "Field doesn't exist" }] }""", "UNKNOWN")]
    [InlineData("""{ "errors": "Not found" }""", "UNKNOWN")]
    public void AnErrorIsReadFromTheBodyBecauseTheStatusIsStill200(string body, string? code) =>
        Assert.Equal(code, ShopifyCatalog.ErrorCode(Json(body)));

    [Theory]
    [InlineData(800, 300, 100, 5)]
    [InlineData(800, 790, 100, 1)]
    [InlineData(1000, 0, 10, 10)]
    public void TheWaitIsAsLongAsTheStoreNeeds(int asked, int left, int perSecond, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), ShopifyCatalog.Wait(Json($$"""
            { "extensions": { "cost": { "requestedQueryCost": {{asked}}, "throttleStatus": { "currentlyAvailable": {{left}}, "restoreRate": {{perSecond}} } } } }
            """)));

    [Fact]
    public async Task APageThatCostsTooMuchIsAskedForAgainInSmallerParts()
    {
        var asked = new List<int>();
        var client = Client(body =>
        {
            var variables = Json(body).GetProperty("variables");
            asked.Add(variables.GetProperty("first").GetInt32());
            Assert.Equal("abc", variables.GetProperty("after").GetString());
            Assert.False(variables.GetProperty("isFirst").GetBoolean());
            return asked.Count < 3
                ? """{ "errors": [{ "extensions": { "code": "MAX_COST_EXCEEDED" } }] }"""
                : $$"""{ "data": {{Shirt}} }""";
        });

        var page = await client.ListProductsAsync("s.myshopify.com", "token", "abc", CancellationToken.None);

        Assert.Equal([20, 10, 5], asked);
        Assert.Single(page.Products);
    }

    [Theory]
    [InlineData("""{ "errors": [{ "extensions": { "code": "ACCESS_DENIED" } }] }""", "read_products")]
    [InlineData("""{ "errors": [{ "message": "Something else" }] }""", "other than a list of products")]
    [InlineData("""{ "data": null }""", "other than a list of products")]
    public async Task AProblemSaysWhatToDo(string body, string expected)
    {
        var problem = await Assert.ThrowsAsync<ShopifyApiException>(() =>
            Client(_ => body).ListProductsAsync("s.myshopify.com", "token", null, CancellationToken.None));

        Assert.Contains(expected, problem.Message, StringComparison.Ordinal);
    }

    private static ShopifyClient Client(Func<string, string> reply) =>
        new(new HttpClient(new StubHandler(reply)), new ConfigurationBuilder().Build());

    private sealed class StubHandler(Func<string, string> reply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://s.myshopify.com/admin/api/2026-07/graphql.json", request.RequestUri!.ToString());
            return new(HttpStatusCode.OK) { Content = new StringContent(reply(await request.Content!.ReadAsStringAsync(cancellationToken))) };
        }
    }
}
