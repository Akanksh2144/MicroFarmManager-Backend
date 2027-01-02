using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MicroFarmManager.Api.Messaging;

/// <summary>What a message on a brand's list says, read from Meta's copy of it.</summary>
/// <param name="Text">With <see cref="WhatsAppOffers.FirstNameMark"/> where the first name goes.</param>
/// <param name="CanSend">False when it has parts our page can't fill, such as a picture or a code.</param>
public sealed record OfferMessageParts(string Text, string? Footer, string? ButtonText, string? ButtonUrl, bool CanSend);

/// <summary>
/// Offers on WhatsApp: the rules for a message, what Meta charges, how many people a day it lets a brand reach, and what its
/// answers mean.
/// </summary>
public static partial class WhatsAppOffers
{
    /// <summary>How our page writes the customer's first name, and how Meta does.</summary>
    public const string FirstNameMark = "{first name}";

    public const string FirstNameSlot = "{{1}}";

    public const int MaxText = 1024;
    public const int MaxButtonText = 25;

    /// <summary>A longer one is more often a mistake than a name, so it says "there". It also leaves room for it in the text.</summary>
    public const int MaxFirstName = 30;
    public const int MaxButtonUrl = 2000;

    /// <summary>Always under the message, so everybody knows how to stop.</summary>
    public const string Footer = "Reply STOP to get no more offers";

    /// <summary>More than this at once is more than we'd want to send by mistake.</summary>
    public const int MaxPeople = 50_000;

    /// <summary>Tests go to one typed number, so they're few. Otherwise they'd be a way around asking people.</summary>
    public const int MaxTestsADay = 20;

    /// <summary>
    /// Meta's price for a marketing message delivered to an Indian number, before GST. From its rupee price list of
    /// 1 January 2027. It can change every three months, so the setting WhatsApp:OfferPriceRupees overrides it.
    /// </summary>
    public const decimal IndiaPrice = 0.8631m;

    public static decimal PriceEach(IConfiguration configuration) =>
        decimal.TryParse(configuration["WhatsApp:OfferPriceRupees"], NumberStyles.Number, CultureInfo.InvariantCulture, out var set) && set >= 0
            ? set
            : IndiaPrice;

    /// <summary>Tidies what was typed, as Meta stores it: no spaces at the ends and never more than one empty line.</summary>
    public static string Tidy(string? text) =>
        ExtraLines().Replace(EndSpaces().Replace((text ?? string.Empty).Replace("\r", string.Empty, StringComparison.Ordinal), "\n"), "\n\n").Trim();

    /// <summary>What's wrong with a message, in words for whoever wrote it, or null. <paramref name="text"/> is tidy.</summary>
    public static (string Field, string Message)? Check(string text, string? buttonText, string? buttonUrl)
    {
        if (text.Length == 0)
        {
            return ("text", "Write your message first.");
        }

        // Meta counts the name that's filled in. One message over the limit is refused, so there has to be room for any name.
        var parts = text.Split(FirstNameMark);
        var length = parts.Sum(part => part.Length) + ((parts.Length - 1) * MaxFirstName);
        if (length > MaxText)
        {
            return ("text", parts.Length == 1
                ? $"Keep the message to {MaxText:N0} characters. It has {length:N0}."
                : $"Keep the message to {MaxText:N0} characters. It has {length:N0}, with room for a long first name.");
        }

        if (parts.Length > 2)
        {
            return ("text", "Use the first name only once.");
        }

        if (parts.Length == 2 && !(parts[0].Any(char.IsLetterOrDigit) && parts[1].Any(char.IsLetterOrDigit)))
        {
            return ("text", "WhatsApp wants words before and after the first name. Try \"Hi {first name}, …\".");
        }

        if (parts.Any(part => part.Contains("{{", StringComparison.Ordinal) || part.Contains("}}", StringComparison.Ordinal)))
        {
            return ("text", "WhatsApp doesn't allow {{ or }} in a message.");
        }

        if (buttonText is null && buttonUrl is null)
        {
            return null;
        }

        if (buttonText is null)
        {
            return ("buttonText", "Write what the button says.");
        }

        if (buttonText.Length > MaxButtonText || buttonText.Contains('\n', StringComparison.Ordinal))
        {
            return ("buttonText", $"Keep the button to {MaxButtonText} characters.");
        }

        if (buttonUrl is null)
        {
            return ("buttonUrl", "Add the link the button opens.");
        }

        if (buttonUrl.Length > MaxButtonUrl || !Uri.TryCreate(buttonUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
            || !url.Host.Contains('.', StringComparison.Ordinal) || buttonUrl.Any(char.IsWhiteSpace) || buttonUrl.Contains("{{", StringComparison.Ordinal))
        {
            return ("buttonUrl", "Use a full link that starts with https://.");
        }

        return url.Host is "wa.me" || url.Host.EndsWith("whatsapp.com", StringComparison.OrdinalIgnoreCase)
            ? ("buttonUrl", "WhatsApp doesn't allow links to WhatsApp on a button. Link to your shop instead.")
            : null;
    }

    public static string ToMeta(string text) => text.Replace(FirstNameMark, FirstNameSlot, StringComparison.Ordinal);

    public static string FromMeta(string text) => text.Replace(FirstNameSlot, FirstNameMark, StringComparison.Ordinal);

    /// <summary>The parts Meta approves: the text, how to stop, and the button when there is one.</summary>
    public static IReadOnlyList<object> Components(string text, string? buttonText, string? buttonUrl)
    {
        var meta = ToMeta(text);
        var components = new List<object>
        {
            meta.Contains(FirstNameSlot, StringComparison.Ordinal)
                ? new { type = "BODY", text = meta, example = new { body_text = new[] { new[] { "Asha" } } } }
                : new { type = "BODY", text = meta },
            new { type = "FOOTER", text = Footer },
        };
        if (buttonText is not null)
        {
            components.Add(new { type = "BUTTONS", buttons = new[] { new { type = "URL", text = buttonText, url = buttonUrl } } });
        }

        return components;
    }

    /// <summary>A name only Meta and we see. It also tells us later that a message was written here.</summary>
    public static string NewName(DateTimeOffset now) => $"offer_{now:yyyyMMdd}_{Guid.NewGuid().ToString("N")[..8]}";

    public static bool IsOurName(string name) => OurName().IsMatch(name);

    /// <summary>Meta asks for the language. It's the one most of the letters belong to.</summary>
    public static string LanguageOf(string text)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var letter in text.Replace(FirstNameMark, string.Empty, StringComparison.Ordinal))
        {
            var language = letter switch
            {
                >= '\u0900' and <= '\u097F' => "hi",
                >= '\u0980' and <= '\u09FF' => "bn",
                >= '\u0A00' and <= '\u0A7F' => "pa",
                >= '\u0A80' and <= '\u0AFF' => "gu",
                >= '\u0B80' and <= '\u0BFF' => "ta",
                >= '\u0C00' and <= '\u0C7F' => "te",
                >= '\u0C80' and <= '\u0CFF' => "kn",
                >= '\u0D00' and <= '\u0D7F' => "ml",
                >= '\u0600' and <= '\u06FF' => "ur",
                _ when char.IsAsciiLetter(letter) => "en",
                _ => null,
            };
            if (language is not null)
            {
                counts[language] = counts.GetValueOrDefault(language) + 1;
            }
        }

        return counts.Count == 0 ? "en" : counts.MaxBy(c => c.Value).Key;
    }

    /// <summary>What a message says, from Meta's copy. Null when it has no text at all.</summary>
    /// <param name="writtenHere">Then its one gap is the first name. In another one we can't know what belongs in it.</param>
    public static OfferMessageParts? Read(string componentsJson, bool writtenHere)
    {
        using var document = JsonDocument.Parse(componentsJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("components", out var components) || components.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? text = null, footer = null, buttonText = null, buttonUrl = null;
        var canSend = true;
        foreach (var component in components.EnumerateArray())
        {
            switch (Value(component, "type")?.ToUpperInvariant())
            {
                case "BODY":
                    text = Value(component, "text");
                    break;
                case "FOOTER":
                    footer = Value(component, "text");
                    break;
                case "HEADER":
                    canSend &= Value(component, "format")?.ToUpperInvariant() == "TEXT" && !Gap().IsMatch(Value(component, "text") ?? string.Empty);
                    break;
                case "BUTTONS" when component.TryGetProperty("buttons", out var buttons) && buttons.ValueKind == JsonValueKind.Array:
                    foreach (var button in buttons.EnumerateArray())
                    {
                        var url = Value(button, "url");
                        canSend &= Value(button, "type")?.ToUpperInvariant() is "URL" or "PHONE_NUMBER" or "QUICK_REPLY" && !Gap().IsMatch(url ?? string.Empty);
                        buttonUrl ??= url;
                        buttonText ??= Value(button, "text");
                    }

                    break;
                default:
                    canSend = false;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        canSend &= Gap().Matches(text).All(gap => writtenHere && gap.Value == FirstNameSlot);
        return new OfferMessageParts(writtenHere ? FromMeta(text) : text, footer, buttonText, buttonUrl, canSend);
    }

    /// <summary>Meta has more words for where a message stands than we show.</summary>
    public static string StatusOf(string metaStatus) => metaStatus.ToLowerInvariant() switch
    {
        "approved" or "flagged" or "reinstated" => "approved",
        "rejected" or "in_appeal" => "rejected",
        "paused" or "locked" => "paused",
        "disabled" or "archived" or "deleted" or "pending_deletion" or "limit_exceeded" => "disabled",
        _ => "pending",
    };

    /// <summary>A first name that Meta takes: one line, not too long, and never empty.</summary>
    public static string FirstName(string? name)
    {
        var first = (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(part => part.TrimEnd('.').Length > 1 && part.Any(char.IsLetter));
        return first is null or { Length: > MaxFirstName } ? "there" : first;
    }

    /// <summary>
    /// How many days it takes, with today, to reach <paramref name="people"/> after the <paramref name="before"/> who were
    /// reached in the last 24 hours or are waiting. One more day for every <paramref name="aDay"/> people.
    /// </summary>
    public static int Days(int people, int aDay, int before) => aDay == int.MaxValue ? 1 : (int)(((long)before + Math.Max(people, 1) - 1) / aDay) + 1;

    /// <summary>
    /// Why somebody didn't get it, in a word our page knows. <paramref name="code"/> is Meta's, or one of ours from the worker.
    /// </summary>
    public static string ReasonOf(string? code) => code switch
    {
        "131026" => "not_on_whatsapp",
        "131050" or "opted_out" or "no_consent" => "said_no",
        "131049" or "130472" => "held_back",
        "131042" => "payment",
        "190" or "10" or "200" or "no_whatsapp_connection" => "connection",
        "368" or "131031" or "131048" or "131045" or "133010" or "134102" or "131063" => "account",
        "131055" or "134100" or "no_template" => "message",
        "131030" => "test_number",
        "unknown_outcome" or "no_answer" => "unsure",
        "already_sent" => "other_number",
        "inactive" => "archived",
        "number_changed" => "number_changed",
        "stopped" => "stopped",
        // Too long with the name filled in, which is about that one person.
        "132005" => "other",
        _ when code is { Length: 6 } && code.StartsWith("132", StringComparison.Ordinal) => "message",
        _ => "other",
    };

    /// <summary>It's about the brand and not about one person, so nobody else would get it either.</summary>
    public static bool StopsEveryone(string? code) => ReasonOf(code) is "payment" or "connection" or "account" or "message";

    /// <summary>Sending again can help. Not when they might have it already, don't want it, or Meta held it back.</summary>
    public static bool CanTryAgain(string reason) => reason is "payment" or "connection" or "account" or "message" or "other";

    /// <summary>How long to wait when Meta says "not now", or null when it means something else.</summary>
    public static TimeSpan? WaitFor(int? code, int attempts) => code switch
    {
        // Too fast, for us or for the account.
        4 or 80007 or 130429 => TimeSpan.FromSeconds(30 * Math.Min(attempts, 20)),
        // Too many to one person.
        131056 => TimeSpan.FromMinutes(5),
        // A message that was approved a moment ago isn't everywhere at Meta yet.
        134101 => TimeSpan.FromMinutes(10),
        // The most people for these 24 hours.
        131064 => TimeSpan.FromHours(1),
        // Trouble at Meta.
        1 or 2 or 131000 or 131016 when attempts < 4 => TimeSpan.FromMinutes(attempts),
        _ => null,
    };

    private static string? Value(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"[ \t]+\n")]
    private static partial Regex EndSpaces();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExtraLines();

    [GeneratedRegex(@"\{\{[^}]*\}\}")]
    private static partial Regex Gap();

    [GeneratedRegex("^offer_[0-9]{8}_[0-9a-f]{8}$")]
    private static partial Regex OurName();
}
