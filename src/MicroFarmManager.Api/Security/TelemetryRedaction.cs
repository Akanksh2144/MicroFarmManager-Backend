using System.Text.RegularExpressions;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// Strips credentials that may travel in URLs (the realtime stream's ticket, an
/// access_token an outdated client still appends, the WhatsApp webhook's
/// hub.verify_token, or the calendar feed token in /calendar/{token}.ics) before
/// they reach telemetry.
/// </summary>
public static partial class TelemetryRedaction
{
    public const string Redacted = "[Filtered]";

    [GeneratedRegex(@"(?<=(?:^|[?&])(?:access_token|ticket|hub(?:\.|%2E)verify_token)=)[^&#]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretQueryValue();

    [GeneratedRegex(@"(?<=" + CalendarFeeds.Prefix + @")[^/?#.]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CalendarToken();

    /// <summary>Redacts secrets in a full URL, a path, or a bare query string.</summary>
    public static string? Redact(string? url) =>
        string.IsNullOrEmpty(url) ? url : CalendarToken().Replace(SecretQueryValue().Replace(url, Redacted), Redacted);
}
