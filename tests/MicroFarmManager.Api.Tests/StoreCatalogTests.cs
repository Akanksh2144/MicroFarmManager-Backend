using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class StoreCatalogTests
{
    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    [Fact]
    public void ShopifyKeepsVariantsWithASkuAndDropsTheRest()
    {
        var read = StoreCatalog.FromShopify(Json("""
            {
              "title": "Sunflower shoots",
              "body_html": "<p>Cut &amp; packed</p>",
              "status": "active",
              "variants": [
                {"sku": "SUN-100", "price": "80.50", "grams": 100},
                {"sku": "", "price": "1", "grams": 0},
                {"sku": "x", "price": "1", "grams": 10}
              ],
              "images": [{"src": "https://cdn.example/a.jpg"}, {"src": "http://cdn.example/b.jpg"}]
            }
            """), "inr");

        Assert.Equal(2, read.Skipped);
        var item = Assert.Single(read.Items);
        Assert.Equal("sun-100", item.Sku);
        Assert.Equal("sun-100", item.ExternalKey);
        Assert.Equal(80.50m, item.Price);
        Assert.Equal("INR", item.Currency);
        Assert.Equal(100m, item.Grams);
        Assert.Equal("Cut & packed", item.Description);
        Assert.Equal("https://cdn.example/a.jpg", Assert.Single(item.ImageUrls));
    }

    [Fact]
    public void ShopifyDraftsAreNotImported()
    {
        var read = StoreCatalog.FromShopify(Json("""
            { "title": "Hidden", "status": "draft", "variants": [{"sku": "hid-1", "price": "5", "grams": 40}] }
            """), "INR");
        Assert.Empty(read.Items);
        Assert.Equal(0, read.Skipped);
    }

    [Fact]
    public void WooVariableProductsUseEachVariation()
    {
        var read = StoreCatalog.FromWooCommerce(
            Json("""{ "name": "Broccoli", "type": "variable", "status": "publish", "sku": "", "images": [] }"""),
            [
                Json("""{ "sku": "BROC-50", "regular_price": "60", "weight": "0.05" }"""),
                Json("""{ "sku": "", "regular_price": "10", "weight": "1" }"""),
            ],
            "INR",
            "kg");

        Assert.Equal(1, read.Skipped);
        var item = Assert.Single(read.Items);
        Assert.Equal("broc-50", item.Sku);
        Assert.Equal(50m, item.Grams);
        Assert.Equal(60m, item.Price);
    }

    [Theory]
    [InlineData("0.05", "kg", "50")]
    [InlineData("100", "g", "100")]
    [InlineData("1", "lb", "453.59")]
    [InlineData("", "kg", "")]
    public void WooWeightBecomesGrams(string weight, string unit, string expected)
    {
        var grams = StoreCatalog.WooGrams(weight, unit);
        Assert.Equal(expected.Length == 0 ? null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), grams);
    }
}
