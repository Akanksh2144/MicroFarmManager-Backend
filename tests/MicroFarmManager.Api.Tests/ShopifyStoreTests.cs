using System.Net;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class ShopifyStoreTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void BeingAllowedToChangeSomethingCoversSeeingIt()
    {
        Assert.Empty(ShopifyPermissions.Missing(
            ["read_products", "read_orders", "write_inventory", "read_locations", "write_merchant_managed_fulfillment_orders"]));
        Assert.Equal(
            ["read_orders", "write_inventory"],
            ShopifyPermissions.Missing(["read_products", "read_inventory", "read_locations", "write_merchant_managed_fulfillment_orders"]));
    }

    [Fact]
    public void AClosedLocationIsLeftOut()
    {
        var locations = ShopifyStore.Locations(Json("""
            { "locations": { "nodes": [
                { "id": "gid://shopify/Location/11", "name": "Main shop", "isActive": true, "fulfillsOnlineOrders": true,
                  "address": { "address1": "12 MG Road", "city": "Hyderabad", "zip": null } },
                { "id": "gid://shopify/Location/12", "name": "Old shop", "isActive": false, "fulfillsOnlineOrders": false, "address": null },
                { "id": "gid://shopify/Location/13", "name": "Warehouse", "isActive": true, "fulfillsOnlineOrders": false, "address": {} }
            ] } }
            """));

        Assert.Equal([new("11", "Main shop", "12 MG Road, Hyderabad", true), new("13", "Warehouse", null, false)], locations);
    }

    [Theory]
    [InlineData("""{ "data": { "orders": { "nodes": [] } } }""", "not_sure")]
    [InlineData("""{ "data": { "orders": { "nodes": [{ "id": "1", "email": "a@example.com" }] } } }""", "yes")]
    [InlineData("""{ "data": { "orders": { "nodes": [{ "id": "1", "email": null }] } }, "errors": [{ "message": "This app is not approved to use the email field. See https://example.com." }] }""", "no")]
    [InlineData("""{ "data": null, "errors": [{ "message": "This app is not approved to access the Order object." }] }""", "no")]
    [InlineData("""{ "errors": [{ "message": "Internal error" }] }""", "not_sure")]
    public void CustomerDetailsAreKnownFromWhatShopifyHoldsBack(string body, string expected) =>
        Assert.Equal(expected, ShopifyStore.CustomerDetails(Json(body)));

    [Fact]
    public void ReadsWhatTheStoreSells()
    {
        var page = ShopifyStore.Items(Json("""
            { "productVariants": { "pageInfo": { "hasNextPage": true, "endCursor": "next" }, "nodes": [
                { "id": "gid://shopify/ProductVariant/71", "sku": "FH 500", "barcode": "890", "inventoryPolicy": "CONTINUE",
                  "selectedOptions": [{ "name": "Pack", "value": "500 g" }, { "name": "Lid", "value": "Gold" }],
                  "media": { "nodes": [{ "image": { "url": "https://cdn.example.com/own.jpg" } }] },
                  "product": { "id": "gid://shopify/Product/7", "title": "Forest honey", "status": "DRAFT" },
                  "inventoryItem": { "id": "gid://shopify/InventoryItem/701", "tracked": false } },
                { "id": "gid://shopify/ProductVariant/81", "sku": "", "barcode": null, "inventoryPolicy": "DENY",
                  "selectedOptions": [{ "name": "Title", "value": "Default Title" }],
                  "media": { "nodes": [] },
                  "product": { "id": "gid://shopify/Product/8", "title": "Gift box", "status": "ACTIVE",
                               "featuredMedia": { "preview": { "image": { "url": "https://cdn.example.com/box.jpg" } } } },
                  "inventoryItem": { "id": "gid://shopify/InventoryItem/801", "tracked": true } },
                { "id": "gid://shopify/ProductVariant/91", "product": null }
            ] } }
            """));

        Assert.Equal("next", page.NextCursor);
        Assert.Equal(
            [
                new("71", "7", "701", "fh-500", "Forest honey", "500 g, Gold", "FH 500", "890", "https://cdn.example.com/own.jpg", true, false, true),
                new("81", "8", "801", "variant-81", "Gift box", null, null, null, "https://cdn.example.com/box.jpg", false, true, false),
            ],
            page.Items);
    }

    [Theory]
    [InlineData("Oauth error app_not_installed: The application is not installed on this shop.", ShopifyRefusals.NotInstalled)]
    [InlineData("Oauth error shop_not_permitted: Client credentials cannot be performed on this shop.", ShopifyRefusals.OtherAccount)]
    [InlineData("Oauth error application_cannot_be_found: Could not find Shopify API application with api_key abc", ShopifyRefusals.ClientId)]
    [InlineData("""{"error":"invalid_client"}""", ShopifyRefusals.Secret)]
    [InlineData("<html>Something else</html>", null)]
    public async Task SaysWhichStepToGoBackTo(string answer, string? reason)
    {
        var client = Client((HttpStatusCode.BadRequest, answer));

        var refused = await Assert.ThrowsAsync<ShopifyApiException>(
            () => client.RequestAccessTokenAsync("shop.myshopify.com", "id", "secret", CancellationToken.None));

        Assert.Equal(reason, refused.Reason);
        Assert.DoesNotContain("oauth", refused.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task APageThatCostsTooMuchIsAskedForInSmallerParts()
    {
        const string tooMuch = """{ "errors": [{ "message": "too much", "extensions": { "code": "MAX_COST_EXCEEDED" } }] }""";
        const string empty = """{ "data": { "productVariants": { "pageInfo": { "hasNextPage": false }, "nodes": [] } } }""";
        var handler = new Answers((HttpStatusCode.OK, tooMuch), (HttpStatusCode.OK, empty));
        var client = new ShopifyClient(new HttpClient(handler), new ConfigurationBuilder().Build());

        Assert.Empty((await client.ListShopItemsAsync("shop.myshopify.com", "token", null, CancellationToken.None)).Items);

        Assert.Contains("\"first\":50", handler.Asked[0], StringComparison.Ordinal);
        Assert.Contains("\"first\":25", handler.Asked[1], StringComparison.Ordinal);
    }

    private static ShopifyClient Client(params (HttpStatusCode, string)[] answers) =>
        new(new HttpClient(new Answers(answers)), new ConfigurationBuilder().Build());

    private sealed class Answers(params (HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
    {
        private int _next;

        public List<string> Asked { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var (status, body) = answers[_next++];
            return new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
