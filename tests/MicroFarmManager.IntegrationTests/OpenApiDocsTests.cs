using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// Swagger UI is a development page over the generated OpenAPI document.
/// It has to answer without a database, and its page policy has to allow the UI's own scripts.
/// </summary>
public sealed class OpenApiDocsTests : IClassFixture<OpenApiDocsTests.DevelopmentApiFactory>
{
    private readonly DevelopmentApiFactory _factory;

    public OpenApiDocsTests(DevelopmentApiFactory factory) => _factory = factory;

    [Fact]
    public async Task DevelopmentServesSwaggerUiAndTheDocument()
    {
        using var client = _factory.CreateClient();

        using var ui = await client.GetAsync("/swagger/index.html");
        var html = await ui.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, ui.StatusCode);
        Assert.Contains("swagger-ui", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MicroFarmManager API", html, StringComparison.Ordinal);
        Assert.Equal(
            "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; connect-src 'self'; frame-ancestors 'none'",
            Header(ui.Headers, "Content-Security-Policy"));

        using var script = await client.GetAsync("/swagger/index.js");
        var scriptBody = await script.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Contains("openapi/v1.json", scriptBody.Replace("\\/", "/", StringComparison.Ordinal), StringComparison.Ordinal);

        using var document = await client.GetAsync("/openapi/v1.json");
        var json = await document.Content.ReadAsStringAsync();

        Assert.True(document.IsSuccessStatusCode, string.Join(Environment.NewLine, _factory.Errors));
        Assert.Contains("\"/api/v1/orders\"", json, StringComparison.Ordinal);
        Assert.Contains("\"Bearer\"", json, StringComparison.Ordinal);
        Assert.Contains("bearer", json, StringComparison.OrdinalIgnoreCase);

        using var health = await client.GetAsync("/health");
        Assert.Equal(
            "default-src 'none'; frame-ancestors 'none'",
            Header(health.Headers, "Content-Security-Policy"));
    }

    private static string Header(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values) ? values.Single() : "";

    public sealed class DevelopmentApiFactory : WebApplicationFactory<Program>
    {
        public List<string> Errors { get; } = [];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Postgres", "Host=127.0.0.1;Port=1;Database=offline;Username=offline;Password=offline;Timeout=1");
            builder.UseSetting("Supabase:Url", "http://supabase.startup.test");
            builder.UseSetting("Supabase:JwtSecret", "startup-tests-signing-secret-0123456789abcdef");
            builder.UseSetting("Cors:AllowedOrigins:0", "http://localhost:3000");
            builder.ConfigureLogging(logging => logging.AddProvider(new ErrorLog(Errors)));
        }
    }

    private sealed class ErrorLog(List<string> sink) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
            {
                sink.Add(exception.ToString());
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}
