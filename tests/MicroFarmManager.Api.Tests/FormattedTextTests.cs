using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class FormattedTextTests
{
    private const string Full = """
        {"type":"doc","content":[
          {"type":"paragraph","content":[{"type":"text","text":"Raw "},{"type":"text","marks":[{"type":"bold"}],"text":"honey"},{"type":"hardBreak"},{"type":"text","text":"తేనె"}]},
          {"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Why you'll like it"}]},
          {"type":"bulletList","content":[
            {"type":"listItem","content":[
              {"type":"paragraph","content":[{"type":"text","text":"Not heated"}]},
              {"type":"orderedList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"Or filtered"}]}]}]}]},
            {"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","marks":[{"type":"link","attrs":{"href":"https://example.com/lab"}},{"type":"underline"}],"text":"Lab tested"}]}]}]}]}
        """;

    private static string? Problem(string json) => FormattedText.Read(Json(json), out _, out _);

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static string Doc(string blocks) => $$"""{"type":"doc","content":[{{blocks}}]}""";

    private static string Text(string marks) =>
        Doc($$"""{"type":"paragraph","content":[{"type":"text","text":"Lab","marks":[{{marks}}]}]}""");

    [Fact]
    public void Everything_the_editor_makes_comes_back_the_same_with_its_words()
    {
        Assert.Null(FormattedText.Read(Json(Full), out var document, out var words));

        Assert.True(JsonElement.DeepEquals(Json(Full), Json(document!)));
        Assert.Equal("Raw honey\nతేనె\n\nWhy you'll like it\n\n- Not heated\n  1. Or filtered\n- Lab tested", words);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("java\\nscript:alert(1)")]
    [InlineData("data:text/html,hi")]
    [InlineData("example.com")]
    [InlineData("//example.com")]
    [InlineData("/products")]
    [InlineData("")]
    public void A_link_that_could_run_code_or_goes_nowhere_is_refused(string href)
    {
        Assert.Contains("https://", Problem(Text($$$"""{"type":"link","attrs":{"href":"{{{href}}}"}}""")));
    }

    [Theory]
    [InlineData("https://example.com/a?b=c#d")]
    [InlineData("http://example.com")]
    [InlineData("mailto:hello@example.com")]
    [InlineData("tel:+919876543210")]
    public void Web_email_and_phone_links_are_kept(string href)
    {
        Assert.Null(Problem(Text($$$"""{"type":"link","attrs":{"href":"{{{href}}}"}}""")));
    }

    [Theory]
    [InlineData("""{"type":"image","attrs":{"src":"https://example.com/x.png"}}""")]
    [InlineData("""{"type":"table","content":[]}""")]
    [InlineData("""{"type":"heading","attrs":{"level":1},"content":[{"type":"text","text":"Big"}]}""")]
    [InlineData("""{"type":"heading","attrs":{"level":"2"},"content":[{"type":"text","text":"Big"}]}""")]
    [InlineData("""{"type":"bulletList","content":[{"type":"paragraph"}]}""")]
    [InlineData("""{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"textStyle","attrs":{"color":"#f00"}}]}]}""")]
    [InlineData("""{"type":"paragraph","content":[{"type":"text","text":"\ud800"}]}""")]
    [InlineData("\"words\"")]
    [InlineData("7")]
    public void Anything_the_editor_cant_make_is_refused(string block)
    {
        Assert.NotNull(Problem(Doc(block)));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"words\"")]
    [InlineData("""{"type":"paragraph"}""")]
    public void Only_a_whole_document_is_read(string json)
    {
        Assert.NotNull(Problem(json));
    }

    [Fact]
    public void Extra_details_on_a_known_part_are_dropped()
    {
        var link = Text("""{"type":"link","attrs":{"href":"https://example.com","target":"_blank","onclick":"x()","class":"red"}}""");

        Assert.Null(FormattedText.Read(Json(link), out var document, out _));
        Assert.DoesNotContain("onclick", document);
        Assert.DoesNotContain("class", document);
    }

    [Theory]
    [InlineData("""{"type":"paragraph"}""")]
    [InlineData("""{"type":"paragraph","content":[{"type":"text","text":"   "}]}""")]
    [InlineData("""{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph"}]}]}""")]
    [InlineData("")]
    public void Nothing_typed_is_nothing_saved(string block)
    {
        Assert.Null(FormattedText.Read(Json(Doc(block)), out var document, out var words));
        Assert.Null(document);
        Assert.Null(words);
    }

    [Fact]
    public void Shoppers_dont_see_a_heading_with_nothing_under_it()
    {
        static string Heading(int level, string text) =>
            $$"""{"type":"heading","attrs":{"level":{{level}}},"content":[{"type":"text","text":"{{text}}"}]}""";
        const string Words = """{"type":"paragraph","content":[{"type":"text","text":"Stir into warm milk."}]}""";
        const string Blank = """{"type":"paragraph"}""";
        var body = Json(Doc(string.Join(',', Heading(2, "About it"), Blank, Heading(2, "How to use"), Heading(3, "Every day"), Words, Heading(3, "Care"), Blank)));

        var (document, words) = FormattedText.ForShoppers(body);

        Assert.Equal("How to use\n\nEvery day\n\nStir into warm milk.", words);
        Assert.Equal(3, Json(document!).GetProperty("content").GetArrayLength());
        Assert.Equal((null, null), FormattedText.ForShoppers(Json(Doc(Heading(2, "About it")))));
    }
}
