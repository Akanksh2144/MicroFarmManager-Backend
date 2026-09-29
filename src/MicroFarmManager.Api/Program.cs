using System.IO.Compression;
using MicroFarmManager.Api.Contracts;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Errors;
using MicroFarmManager.Api.Hosting;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure;
using MicroFarmManager.Infrastructure.Operations;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

// Sentry reads its settings from the "Sentry" section (Sentry__Dsn etc.) and stays
// disabled when no DSN is configured, so local runs and tests send nothing.
var sentryDsn = builder.Configuration["Sentry:Dsn"];
var sentryEnvironment = builder.Configuration["Sentry:Environment"]
    ?? builder.Environment.EnvironmentName.ToLowerInvariant();

builder.WebHost.UseSentry(options =>
{
    options.Environment = sentryEnvironment;
    options.Release ??= Environment.GetEnvironmentVariable("RAILWAY_GIT_COMMIT_SHA");
    options.UseOtlp();
});

if (!string.IsNullOrWhiteSpace(sentryDsn))
{
    var traceSampleRate = builder.Configuration.GetValue<double?>("Sentry:TracesSampleRate") ?? 0;

    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource => resource
            .AddService("microfarmmanager-backend")
            .AddAttributes([new KeyValuePair<string, object>("deployment.environment.name", sentryEnvironment)]))
        .WithTracing(tracing => tracing
            .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(traceSampleRate)))
            .AddAspNetCoreInstrumentation(options =>
                options.Filter = context => !context.Request.Path.StartsWithSegments("/health"))
            .AddHttpClientInstrumentation(options =>
                options.FilterHttpRequestMessage = request =>
                    request.RequestUri?.Host.EndsWith(".sentry.io", StringComparison.OrdinalIgnoreCase) != true)
            .AddSource("Npgsql")
            .AddSentryOtlpExporter(sentryDsn));
}

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 1024 * 1024;
    options.AddServerHeader = false;
});
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(25));

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddSupabaseAuthentication(builder.Configuration);

// Railway terminates TLS and appends the client address; only the hop it adds is trusted.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.Services.AddApiRateLimiting(builder.Configuration);
builder.Services.AddRequestTimeouts(options =>
    options.DefaultPolicy = new RequestTimeoutPolicy
    {
        Timeout = TimeSpan.FromSeconds(30),
        TimeoutStatusCode = StatusCodes.Status504GatewayTimeout,
    });
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? Environment.GetEnvironmentVariable("DATABASE_URL")
    ?? Environment.GetEnvironmentVariable("POSTGRES_URL");

if (string.IsNullOrWhiteSpace(connectionString))
{
    if (!builder.Environment.IsDevelopment())
    {
        throw new InvalidOperationException(
            "No database configured. Set ConnectionStrings__Postgres or DATABASE_URL.");
    }

    connectionString = "Host=localhost;Port=5432;Database=microfarm;Username=microfarm;Password=microfarm";
}

if (connectionString.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
    connectionString.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
{
    var uri = new Uri(connectionString);
    var userInfo = uri.UserInfo.Split(':', 2);
    var csb = new Npgsql.NpgsqlConnectionStringBuilder
    {
        Host = uri.Host,
        Port = uri.Port > 0 ? uri.Port : 5432,
        Database = uri.AbsolutePath.TrimStart('/'),
        Username = userInfo.Length > 0 ? Uri.UnescapeDataString(userInfo[0]) : "postgres",
        Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "",
        SslMode = Npgsql.SslMode.Require,
    };
    connectionString = csb.ConnectionString;
}

builder.Services.AddMicroFarmInfrastructure(connectionString);
builder.Services.AddHostedService<OperationalAlertsWorker>();

// The browser client is served from a different origin, so CORS is part of the
// deployment contract. Outside Development the API refuses to start without an
// explicit origin list rather than silently accepting every origin.
var allowedOrigins = CorsOrigins.Normalize(
    builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>());

if (allowedOrigins.Length == 0 && !builder.Environment.IsDevelopment())
{
    throw new InvalidOperationException(
        "Cors:AllowedOrigins is empty. Set Cors__AllowedOrigins__0 (and __1, ...) to the web app origins, " +
        "e.g. https://app.microfarmmanager.com.");
}

builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
{
    if (allowedOrigins.Length == 0)
    {
        policy.AllowAnyOrigin();
    }
    else
    {
        policy.WithOrigins(allowedOrigins).AllowCredentials();
    }

    policy.AllowAnyHeader().AllowAnyMethod();
}));

var app = builder.Build();

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseSecurityHeaders(app.Environment);
app.UseResponseCompression();

app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseTenantResolution();
app.UseAuthorization();
app.UseRequestTimeouts();

app.MapOpenApi().AllowAnonymous();

app.MapGet("/health", async (
    [Microsoft.AspNetCore.Mvc.FromServices] Npgsql.NpgsqlDataSource dataSource,
    [Microsoft.AspNetCore.Mvc.FromServices] ILoggerFactory loggerFactory,
    CancellationToken cancellationToken) =>
{
    using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    probeTimeout.CancelAfter(TimeSpan.FromSeconds(5));

    try
    {
        await using var connection = await dataSource.OpenConnectionAsync(probeTimeout.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        await command.ExecuteScalarAsync(probeTimeout.Token);

        return Results.Ok(new
        {
            status = "healthy",
            database = "connected",
            timestampUtc = DateTimeOffset.UtcNow,
        });
    }
    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
    {
        // The endpoint is anonymous; connection errors name hosts and users, so
        // they go to the logs only.
        loggerFactory.CreateLogger("Health").LogError(ex, "Health check could not reach the database.");

        return Results.Json(new
        {
            status = "unhealthy",
            database = "disconnected",
            timestampUtc = DateTimeOffset.UtcNow,
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
})
.WithName("Health")
.AllowAnonymous();

app.MapOnboardingEndpoints();
app.MapMeEndpoints();
app.MapOrganizationEndpoints();
app.MapCatalogEndpoints();
app.MapProductEndpoints();
app.MapStarterCatalogEndpoints();
app.MapCustomerEndpoints();
app.MapOrderEndpoints();
app.MapBatchEndpoints();
app.MapPlanningEndpoints();
app.MapTaskEndpoints();
app.MapInventoryEndpoints();
app.MapHarvestAllocationEndpoints();
app.MapPackagedStockEndpoints();
app.MapReportEndpoints();
app.MapNotificationEndpoints();
app.MapRealtimeEndpoints();

app.Run();

public partial class Program;
