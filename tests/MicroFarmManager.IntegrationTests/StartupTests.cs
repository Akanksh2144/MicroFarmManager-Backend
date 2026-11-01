using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// Builds the real host without a database. Duplicate routes and endpoint names
/// only fail when the endpoint table is first built, so this catches them in CI
/// even where the integration database is unavailable.
/// </summary>
public sealed class StartupTests : IClassFixture<StartupTests.OfflineApiFactory>
{
    private readonly OfflineApiFactory _factory;

    public StartupTests(OfflineApiFactory factory) => _factory = factory;

    [Fact]
    public async Task HostStartsAndAnswersHealth()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/health");

        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable });
    }

    [Fact]
    public async Task SwaggerStaysOffOutsideDevelopment()
    {
        using var client = _factory.CreateClient();

        using var ui = await client.GetAsync("/swagger/index.html");
        using var document = await client.GetAsync("/openapi/v1.json");

        Assert.Equal(HttpStatusCode.NotFound, ui.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, document.StatusCode);
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", ui.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public void EveryRouteAndEndpointNameIsRegisteredOnce()
    {
        using var client = _factory.CreateClient();
        var endpoints = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        Assert.NotEmpty(endpoints);

        var duplicateRoutes = endpoints
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"])
                .Select(method => $"{method} {Normalize(endpoint.RoutePattern.RawText)}"))
            .GroupBy(route => route, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
        Assert.Empty(duplicateRoutes);

        var duplicateNames = endpoints
            .Select(endpoint => endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName)
            .OfType<string>()
            .GroupBy(name => name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
        Assert.Empty(duplicateNames);
    }

    private static string Normalize(string? pattern) => (pattern ?? string.Empty).TrimEnd('/').ToLowerInvariant();

    public sealed class OfflineApiFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Postgres", "Host=127.0.0.1;Port=1;Database=offline;Username=offline;Password=offline;Timeout=1");
            builder.UseSetting("Supabase:Url", "http://supabase.startup.test");
            builder.UseSetting("Supabase:JwtSecret", "startup-tests-signing-secret-0123456789abcdef");
            builder.UseSetting("Cors:AllowedOrigins:0", "http://localhost:3000");
        }
    }
}
