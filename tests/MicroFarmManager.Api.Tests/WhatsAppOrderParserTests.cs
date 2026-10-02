using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class WhatsAppOrderParserTests
{
    // Friday 2 October 2026.
    private static readonly DateOnly Today = new(2026, 10, 2);

    private static readonly CatalogProduct Sunflower = new(Guid.NewGuid(), "Sunflower Microgreens 100g", "SUN-100");
    private static readonly CatalogProduct BasilSmall = new(Guid.NewGuid(), "Basil Microgreens 50g", "BAS-50");
    private static readonly CatalogProduct BasilLarge = new(Guid.NewGuid(), "Basil Microgreens 100 g", "BAS-100");
    private static readonly CatalogProduct PeaShoots = new(Guid.NewGuid(), "Pea Shoots 100g", null);
    private static readonly CatalogProduct[] Catalog = [Sunflower, BasilSmall, BasilLarge, PeaShoots];

    private static ParsedOrder Parse(string text, IReadOnlyDictionary<string, Guid>? mappings = null) =>
        WhatsAppOrderParser.Parse(text, Catalog, mappings ?? new Dictionary<string, Guid>(), Today);

    [Fact]
    public void ReadsQuantitiesProductsAndSizes()
    {
        var order = Parse("Hi, please send 2 sunflower and 3 basil 100g. Thanks!");

        Assert.Collection(
            order.Lines,
            line => { Assert.Equal(Sunflower.Id, line.ProductId); Assert.Equal(2m, line.Quantity); },
            line => { Assert.Equal(BasilLarge.Id, line.ProductId); Assert.Equal(3m, line.Quantity); });
        Assert.Null(order.RequestedDate);
    }

    [Fact]
    public void AmbiguousWordingStaysUnmatchedForTheFarmToPick()
    {
        var order = Parse("4 basil");

        var line = Assert.Single(order.Lines);
        Assert.Null(line.ProductId);
        Assert.Equal("basil", line.Phrase);
        Assert.Equal(4m, line.Quantity);
    }

    [Fact]
    public void SavedPhraseMappingsWin()
    {
        var order = Parse("2 small basil", new Dictionary<string, Guid> { ["small basil"] = BasilSmall.Id });

        var line = Assert.Single(order.Lines);
        Assert.Equal(BasilSmall.Id, line.ProductId);
        Assert.Equal(2m, line.Quantity);
    }

    [Theory]
    [InlineData("pea shoots x3", 3)]
    [InlineData("3x pea shoots", 3)]
    [InlineData("three pea shoots", 3)]
    [InlineData("do packet pea shoots", 2)]
    [InlineData("pea shoots", 1)]
    [InlineData("2 packs of pea shoots", 2)]
    public void UnderstandsCommonQuantityForms(string text, int quantity)
    {
        var line = Assert.Single(Parse(text).Lines);
        Assert.Equal(PeaShoots.Id, line.ProductId);
        Assert.Equal(quantity, line.Quantity);
    }

    [Fact]
    public void QuestionsAboutAProductAreNotTwoOfIt()
    {
        var line = Assert.Single(Parse("do you have pea shoots").Lines);
        Assert.Equal(1m, line.Quantity);
    }

    [Fact]
    public void ListsOnSeparateLinesAndRepeatedProductsMerge()
    {
        var order = Parse("- 2 sunflower\n- 1 pea shoots\n- 1 sunflower 100g");

        Assert.Equal(2, order.Lines.Count);
        Assert.Equal(3m, order.Lines.Single(l => l.ProductId == Sunflower.Id).Quantity);
    }

    [Theory]
    [InlineData("2 sunflower for tomorrow", "2026-10-03")]
    [InlineData("2 sunflower kal", "2026-10-03")]
    [InlineData("2 sunflower today", "2026-10-02")]
    [InlineData("2 sunflower on saturday", "2026-10-03")]
    [InlineData("2 sunflower friday", "2026-10-09")]
    [InlineData("2 sunflower on 5/10", "2026-10-05")]
    [InlineData("2 sunflower 1/1", "2027-01-01")]
    public void ReadsDeliveryDates(string text, string expected)
    {
        var order = Parse(text);

        Assert.Equal(DateOnly.Parse(expected), order.RequestedDate);
        Assert.Equal(Sunflower.Id, Assert.Single(order.Lines).ProductId);
    }

    [Fact]
    public void GreetingsAloneAreNotOrderLines()
    {
        Assert.Empty(Parse("Hello! Good morning, thank you").Lines);
    }

    [Fact]
    public void SkuMatchesExactly()
    {
        Assert.Equal(BasilSmall.Id, Assert.Single(Parse("5 bas-50").Lines).ProductId);
    }

    [Fact]
    public void NormalizedPhrasesAreLowerCaseWithSingleSpaces()
    {
        Assert.Equal("small basil", WhatsAppOrderParser.NormalizePhrase("  Small   Basil "));
        Assert.Null(WhatsAppOrderParser.NormalizePhrase("   "));
    }
}

public sealed class WhatsAppWebhookTests
{
    [Fact]
    public void SignatureIsHexHmacOfTheBodyWithTheAppSecret()
    {
        var body = Encoding.UTF8.GetBytes("{\"entry\":[]}");
        var signature = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("app-secret"), body)).ToLowerInvariant();

        Assert.True(WhatsAppEndpoints.IsValidSignature(body, signature, "app-secret"));
        Assert.False(WhatsAppEndpoints.IsValidSignature(body, signature, "other-secret"));
        Assert.False(WhatsAppEndpoints.IsValidSignature(body, signature[7..], "app-secret"));
        Assert.False(WhatsAppEndpoints.IsValidSignature(body, "sha256=zz", "app-secret"));
        Assert.False(WhatsAppEndpoints.IsValidSignature(body, null, "app-secret"));
    }

    [Fact]
    public void ReadsMessagesAndStatusesForThisNumberOnly()
    {
        const string json = """
            {
              "object": "whatsapp_business_account",
              "entry": [{
                "id": "1",
                "changes": [
                  {
                    "field": "messages",
                    "value": {
                      "messaging_product": "whatsapp",
                      "metadata": { "display_phone_number": "919800000000", "phone_number_id": "1111" },
                      "contacts": [{ "profile": { "name": "Asha" }, "wa_id": "919812345678" }],
                      "messages": [
                        { "from": "919812345678", "id": "wamid.A", "timestamp": "1", "type": "text", "text": { "body": "2 basil" } },
                        { "from": "919812345678", "id": "wamid.B", "timestamp": "2", "type": "audio", "audio": { "id": "x" } },
                        { "from": "919812345678", "id": "wamid.C", "timestamp": "3", "type": "reaction", "reaction": { "emoji": "👍" } }
                      ],
                      "statuses": [{ "id": "wamid.OUT", "status": "failed", "errors": [{ "code": 131047, "title": "Re-engagement message" }] }]
                    }
                  },
                  {
                    "field": "messages",
                    "value": {
                      "metadata": { "phone_number_id": "2222" },
                      "messages": [{ "from": "919800000001", "id": "wamid.OTHER", "type": "text", "text": { "body": "hi" } }]
                    }
                  }
                ]
              }]
            }
            """;
        using var document = JsonDocument.Parse(json);

        var batch = WhatsAppEndpoints.ReadWebhook(document.RootElement, "1111");

        Assert.Collection(
            batch.Messages,
            m => { Assert.Equal("wamid.A", m.Wamid); Assert.Equal("2 basil", m.Body); Assert.Equal("Asha", m.ProfileName); },
            m => Assert.StartsWith("[Voice message", m.Body, StringComparison.Ordinal));
        var status = Assert.Single(batch.Statuses);
        Assert.Equal("failed", status.Status);
        Assert.Equal("Re-engagement message", status.Error);
    }
}
