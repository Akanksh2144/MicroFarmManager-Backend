using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// A description with headings, lists, bold, italic, underline and links, kept as a TipTap document.
/// Apps show it to shoppers, so it's written again from the parts we know and anything else is refused.
/// </summary>
public static class FormattedText
{
    public const int MaxLinkLength = 2_000;

    /// <summary>For the whole document with its formatting, so thousands of empty lines can't be stored.</summary>
    public const int MaxLength = 100_000;
    private const int MaxListDepth = 4;
    private const string Unknown = "The description has something in it we can't save. Remove what was pasted last and try again.";
    private const string BadLink = "A link needs a full web address, such as https://example.com.";

    /// <param name="document">The clean document as JSON. Null when it has no words.</param>
    /// <param name="words">The same text without formatting. Null when it has no words.</param>
    /// <returns>What's wrong with it, or null.</returns>
    public static string? Read(JsonElement body, out string? document, out string? words)
    {
        document = null;
        words = null;
        if (TypeOf(body) != "doc")
        {
            return Unknown;
        }

        try
        {
            return Write(ContentOf(body), out document, out words);
        }
        catch (InvalidOperationException)
        {
            // Half of an emoji, which isn't text.
            return Unknown;
        }
    }

    /// <summary>
    /// What shoppers see. A heading with nothing under it, such as one from the ready-made layout, is left out.
    /// </summary>
    public static (string? Document, string? Words) ForShoppers(JsonElement body)
    {
        var blocks = ContentOf(body).ToList();
        var shown = blocks.Where((block, place) => LevelOf(block) is { } level
            ? blocks.Skip(place + 1).TakeWhile(next => LevelOf(next) is not { } other || other > level)
                .Any(next => LevelOf(next) is null && HasWords(next))
            : HasWords(block));
        return Write(shown, out var document, out var words) is null ? (document, words) : (null, null);
    }

    private static string? Write(IEnumerable<JsonElement> content, out string? document, out string? words)
    {
        document = null;
        words = null;
        var buffer = new ArrayBufferWriter<byte>();
        var lines = new List<string>();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteString("type", "doc");
            json.WriteStartArray("content");
            foreach (var block in content)
            {
                var text = new StringBuilder();
                if (WriteBlock(json, block, text, 0) is { } problem)
                {
                    return problem;
                }

                if (HasWords(block))
                {
                    lines.Add(text.ToString().TrimEnd());
                }
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        if (lines.Count > 0)
        {
            words = string.Join("\n\n", lines).Trim();
            document = Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        return null;
    }

    private static bool HasWords(JsonElement node) =>
        (node.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(text.GetString()!.Replace("\0", string.Empty, StringComparison.Ordinal)))
        || ContentOf(node).Any(HasWords);

    private static int? LevelOf(JsonElement node) =>
        TypeOf(node) == "heading" && node.TryGetProperty("attrs", out var attrs) && attrs.ValueKind == JsonValueKind.Object
        && attrs.TryGetProperty("level", out var level) && level.ValueKind == JsonValueKind.Number && level.TryGetInt32(out var size) && size is (2 or 3)
            ? size
            : null;

    private static string? WriteBlock(Utf8JsonWriter json, JsonElement node, StringBuilder text, int depth)
    {
        var type = TypeOf(node);
        switch (type)
        {
            case "paragraph":
            case "heading":
                json.WriteStartObject();
                json.WriteString("type", type);
                if (type == "heading")
                {
                    if (LevelOf(node) is not { } size)
                    {
                        return Unknown;
                    }

                    json.WriteStartObject("attrs");
                    json.WriteNumber("level", size);
                    json.WriteEndObject();
                }

                if (WriteLine(json, node, text) is { } lineProblem)
                {
                    return lineProblem;
                }

                json.WriteEndObject();
                return null;

            case "bulletList":
            case "orderedList":
                return depth == MaxListDepth ? Unknown : WriteList(json, node, type, text, depth);

            default:
                return Unknown;
        }
    }

    private static string? WriteList(Utf8JsonWriter json, JsonElement node, string type, StringBuilder text, int depth)
    {
        json.WriteStartObject();
        json.WriteString("type", type);
        json.WriteStartArray("content");
        var number = 0;
        foreach (var item in ContentOf(node))
        {
            if (TypeOf(item) != "listItem")
            {
                return Unknown;
            }

            json.WriteStartObject();
            json.WriteString("type", "listItem");
            json.WriteStartArray("content");
            text.Append(' ', depth * 2).Append(type == "bulletList" ? "- " : $"{++number}. ");
            foreach (var block in ContentOf(item))
            {
                if (WriteBlock(json, block, text, depth + 1) is { } problem)
                {
                    return problem;
                }

                if (text.Length > 0 && text[^1] != '\n')
                {
                    text.Append('\n');
                }
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
        return null;
    }

    private static string? WriteLine(Utf8JsonWriter json, JsonElement node, StringBuilder text)
    {
        json.WriteStartArray("content");
        foreach (var part in ContentOf(node))
        {
            switch (TypeOf(part))
            {
                case "hardBreak":
                    json.WriteStartObject();
                    json.WriteString("type", "hardBreak");
                    json.WriteEndObject();
                    text.Append('\n');
                    break;

                case "text" when part.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String:
                    // Postgres can't keep a null character.
                    var words = value.GetString()!.Replace("\0", string.Empty, StringComparison.Ordinal);
                    if (words.Length == 0)
                    {
                        break;
                    }

                    json.WriteStartObject();
                    json.WriteString("type", "text");
                    json.WriteString("text", words);
                    if (WriteMarks(json, part) is { } problem)
                    {
                        return problem;
                    }

                    json.WriteEndObject();
                    text.Append(words);
                    break;

                default:
                    return Unknown;
            }
        }

        json.WriteEndArray();
        return null;
    }

    private static string? WriteMarks(Utf8JsonWriter json, JsonElement node)
    {
        if (!node.TryGetProperty("marks", out var marks) || marks.ValueKind != JsonValueKind.Array || marks.GetArrayLength() == 0)
        {
            return null;
        }

        json.WriteStartArray("marks");
        foreach (var mark in marks.EnumerateArray())
        {
            var type = TypeOf(mark);
            if (type is not ("bold" or "italic" or "underline" or "link"))
            {
                return Unknown;
            }

            json.WriteStartObject();
            json.WriteString("type", type);
            if (type == "link")
            {
                if (!mark.TryGetProperty("attrs", out var attrs) || attrs.ValueKind != JsonValueKind.Object
                    || !attrs.TryGetProperty("href", out var href) || href.ValueKind != JsonValueKind.String
                    || !IsLink(href.GetString()!))
                {
                    return BadLink;
                }

                json.WriteStartObject("attrs");
                json.WriteString("href", href.GetString());
                json.WriteEndObject();
            }

            json.WriteEndObject();
        }

        json.WriteEndArray();
        return null;
    }

    private static bool IsLink(string href) =>
        href.Length <= MaxLinkLength
        && !href.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
        && Uri.TryCreate(href, UriKind.Absolute, out var address)
        && address.Scheme is "http" or "https" or "mailto" or "tel";

    private static string? TypeOf(JsonElement node) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString()
            : null;

    private static IEnumerable<JsonElement> ContentOf(JsonElement node) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array ? content.EnumerateArray() : [];
}
