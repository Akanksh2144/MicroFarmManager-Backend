using System.Text.RegularExpressions;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// Strips credentials that may travel in query strings (the realtime stream's
/// ticket, or an access_token an outdated client still appends) before URLs reach telemetry.
/// </summary>
public static partial class TelemetryRedaction
{
    public const string Redacted = "[Filtered]";

    [GeneratedRegex(@"(?<=(?:^|[?&])(?:access_token|ticket)=)[^&#]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretQueryValue();

    /// <summary>Redacts secret query values in a full URL or a bare query string.</summary>
    public static string? Redact(string? urlOrQuery) =>
        string.IsNullOrEmpty(urlOrQuery) ? urlOrQuery : SecretQueryValue().Replace(urlOrQuery, Redacted);
}
