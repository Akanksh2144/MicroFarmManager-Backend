namespace MicroFarmManager.Api.Hosting;

/// <summary>
/// Outside Development the API must know its public address: webhook and OAuth callback URLs are
/// built from it, and falling back to the request's Host header would let a forged Host send a
/// store's callbacks elsewhere. The same address limits which Host headers are answered.
/// </summary>
public static class PublicAddress
{
    public const string BaseUrlKey = "Integrations:PublicBaseUrl";

    /// <summary>Railway probes the health check with this Host header.</summary>
    public const string RailwayHealthcheckHost = "healthcheck.railway.app";

    /// <summary>Fails when the public address is missing, and fills in AllowedHosts when it is left at "*".</summary>
    public static void Apply(IConfiguration configuration, IHostEnvironment environment)
    {
        if (environment.IsDevelopment())
        {
            return;
        }

        if (!Uri.TryCreate(configuration[BaseUrlKey], UriKind.Absolute, out var baseUrl)
            || baseUrl.Scheme is not ("https" or "http"))
        {
            throw new InvalidOperationException(
                "Integrations:PublicBaseUrl is missing or not an absolute URL. Set Integrations__PublicBaseUrl " +
                "to the API's public address, e.g. https://microfarmmanager-backend-production.up.railway.app.");
        }

        var configured = configuration["AllowedHosts"];
        if (string.IsNullOrWhiteSpace(configured) || configured.Trim() == "*")
        {
            configuration["AllowedHosts"] = string.Join(';', AllowedHosts(baseUrl, configuration));
        }
    }

    public static IReadOnlyList<string> AllowedHosts(Uri baseUrl, IConfiguration configuration) =>
        new[]
        {
            baseUrl.Host,
            configuration["RAILWAY_PUBLIC_DOMAIN"],
            configuration["RAILWAY_PRIVATE_DOMAIN"],
            RailwayHealthcheckHost,
            "localhost",
        }
        .Where(host => !string.IsNullOrWhiteSpace(host))
        .Select(host => host!.Trim().ToLowerInvariant())
        .Distinct()
        .ToList();
}
