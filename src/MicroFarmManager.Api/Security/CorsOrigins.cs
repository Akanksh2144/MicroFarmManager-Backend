namespace MicroFarmManager.Api.Security;

public static class CorsOrigins
{
    /// <summary>
    /// Browsers send Origin as scheme://host[:port] with no path or trailing
    /// slash, and CORS compares it exactly, so configured values are trimmed
    /// to that shape. Entries may also be comma-separated. A wildcard is
    /// rejected because the policy allows credentials.
    /// </summary>
    public static string[] Normalize(IEnumerable<string>? configured)
    {
        if (configured is null)
        {
            return [];
        }

        var origins = configured
            .SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(value => value.TrimEnd('/'))
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var origin in origins)
        {
            if (origin == "*")
            {
                throw new InvalidOperationException(
                    "Cors:AllowedOrigins cannot contain '*'. List the web app origins explicitly.");
            }

            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                || uri.PathAndQuery != "/")
            {
                throw new InvalidOperationException(
                    $"Cors:AllowedOrigins entry '{origin}' must be an origin like https://app.example.com (no path).");
            }
        }

        return origins;
    }
}
