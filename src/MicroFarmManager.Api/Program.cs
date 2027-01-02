using System.IO.Compression;
using System.Text.Json.Serialization.Metadata;
using MicroFarmManager.Api.Calendar;
using MicroFarmManager.Api.Contracts;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Errors;
using MicroFarmManager.Api.Hosting;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Json;
using MicroFarmManager.Api.Mcp;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure;
using MicroFarmManager.Infrastructure.Operations;
using MicroFarmManager.Infrastructure.Push;
using OpenTelemetry.Resources;
using Swashbuckle.AspNetCore;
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
    options.Release ??= Environment.GetEnvironmentVariable("GIT_COMMIT_SHA")
        ?? Environment.GetEnvironmentVariable("IMAGE_TAG");
    options.UseOtlp();
    options.SetBeforeSend(sentryEvent =>
    {
        sentryEvent.Request.Url = TelemetryRedaction.Redact(sentryEvent.Request.Url);
        sentryEvent.Request.QueryString = TelemetryRedaction.Redact(sentryEvent.Request.QueryString);
        return sentryEvent;
    });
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
            {
                options.Filter = context => !context.Request.Path.StartsWithSegments("/health");
                options.EnrichWithHttpRequest = (activity, request) =>
                {
                    if (request.QueryString.HasValue)
                    {
                        activity.SetTag("url.query", TelemetryRedaction.Redact(request.QueryString.Value));
                    }
                };
            })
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
builder.Services.Configure<HostOptions>(options =>
{
    options.ShutdownTimeout = TimeSpan.FromSeconds(25);
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
});

builder.Services.AddApiDocs();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new UtcDateTimeOffsetConverter());
    options.SerializerOptions.TypeInfoResolver = (options.SerializerOptions.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver())
        .WithAddedModifier(OrderNumberJson.Apply);
});
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddSupabaseAuthentication(builder.Configuration, builder.Environment);
builder.Services.AddMcpTokenAuthentication();
builder.Services.AddCalendarFeedAuthentication();
builder.Services.AddPosDeviceAuthentication();

// Cloudflare Tunnel terminates TLS and appends the client address; only the hop it adds is trusted.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.KnownIPNetworks.Clear();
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

builder.Services.AddMicroFarmInfrastructure(PostgresConnectionString.Resolve(
    builder.Configuration.GetConnectionString("Postgres"),
    builder.Environment.IsDevelopment()));
builder.Services.AddHostedService<OperationalAlertsWorker>();
builder.Services.AddMicroFarmPush(builder.Configuration);
builder.Services.AddSingleton<SecretBox>();
builder.Services.AddSingleton<PosPins>();
builder.Services.AddHttpClient<IShopifyClient, ShopifyClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient<IInviteEmailSender, SupabaseInviteEmailSender>(client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddHttpClient<IAuthUserAdmin, SupabaseAuthUserAdmin>(client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddScoped<StorefrontOrderImporter>();
builder.Services.AddSingleton<ShopifyStockBell>();
builder.Services.AddScoped<ShopifyAlerts>();
builder.Services.AddScoped<ShopifyOrders>();
builder.Services.AddScoped<ShopifyStock>();
builder.Services.AddHostedService<ShopifyStockWorker>();
builder.Services.AddHostedService<ShopifyOrderWorker>();
builder.Services.AddSingleton<ShopifyAccessTokens>();
builder.Services.AddSingleton<ShopifyOAuth>();
builder.Services.AddHttpClient<IWooCommerceClient, WooCommerceClient>(client => client.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(() => PublicNetworkGuard.CreateHandler());
builder.Services.AddSingleton<WooCommerceAuth>();
builder.Services.AddHttpClient<IPhotoLinks, PhotoLinks>(client => client.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(() => PublicNetworkGuard.CreateHandler());
builder.Services.AddHttpClient<IRazorpayClient, RazorpayClient>(client => client.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddScoped<GatewayRefunds>();
builder.Services.AddHostedService<RefundCheckWorker>();
builder.Services.AddHostedService<PlatformFeeWorker>();
builder.Services.AddScoped<PosUpiQrs>();
builder.Services.AddHostedService<PosUpiQrWorker>();
builder.Services.AddSingleton<CustomerImportBell>();
builder.Services.AddHostedService<CustomerImportWorker>();
builder.Services.AddHttpClient<IPlatformRazorpayClient, PlatformRazorpayClient>(client => client.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddHttpClient<IDodoPaymentsClient, DodoPaymentsClient>(client => client.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddHttpClient<IGoogleRoutes, GoogleRoutesClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient<IStripeClient, StripeClient>(client => client.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddHttpClient<IWhatsAppClient, WhatsAppClient>(client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddScoped<WhatsAppInbox>();
builder.Services.AddMicroFarmMcp();
builder.Services.AddScoped<FarmCalendarFeed>();
builder.Services.AddSingleton<QuickBooksOAuth>();
builder.Services.AddHttpClient<IQuickBooksClient, QuickBooksClient>(client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<QuickBooksSync>();
builder.Services.AddHostedService<QuickBooksSyncWorker>();
builder.Services.AddSingleton<ZohoBooksOAuth>();
builder.Services.AddHttpClient<IZohoBooksClient, ZohoBooksClient>(client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<ZohoBooksSync>();
builder.Services.AddHostedService<ZohoBooksSyncWorker>();
builder.Services.AddHttpClient<IEmailSender, ResendEmailSender>(client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddScoped<OwnerNews>();
builder.Services.AddHttpClient<IInteraktWhatsApp, InteraktWhatsApp>(client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient<IInteraktOtpClient, InteraktOtpClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton(new OtpSendLimiter(TimeProvider.System));
if (!builder.Services.Any(d => d.ServiceType == typeof(MicroFarmManager.Infrastructure.Push.IPushSender)))
{
    builder.Services.AddSingleton<MicroFarmManager.Infrastructure.Push.IPushSender, MicroFarmManager.Api.Messaging.NullPushSender>();
}

builder.Services.AddHostedService<MicroFarmManager.Api.Messaging.CampaignSendWorker>();
builder.Services.AddHostedService<WorkerHeartbeatReporter>();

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
    if (allowedOrigins.Length > 0)
    {
        policy.WithOrigins(allowedOrigins).AllowCredentials();
    }
    else if (builder.Environment.IsDevelopment())
    {
        policy.AllowAnyOrigin();
    }

    policy.AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("X-Truncated");
}));

var app = builder.Build();

// A malformed key must stop the deploy, not turn every integration request into a 500 later.
app.Services.GetRequiredService<SecretBox>();

var databaseLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MicroFarmManager.Api.Database");
EndpointHelpers.Logger = databaseLogger;
// The logger dies with this host; a static reference outliving it would make
// every later database rejection throw while logging (several test hosts share the process).
app.Lifetime.ApplicationStopping.Register(() =>
{
    if (ReferenceEquals(EndpointHelpers.Logger, databaseLogger))
    {
        EndpointHelpers.Logger = null;
    }
});

var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MicroFarmManager.Api.Startup");
if (app.Services.GetService<FcmSender>() is not null)
{
    startupLogger.LogInformation("Staff push notifications are enabled.");
}
else if (app.Environment.IsDevelopment())
{
    startupLogger.LogInformation("Push notifications are disabled; no Firebase service account is configured.");
}
else
{
    startupLogger.LogWarning("Push notifications are disabled; no Firebase service account is configured.");
}

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseSecurityHeaders(app.Environment);
app.UseResponseCompression();

app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseTenantResolution();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    await next();
    if (HttpMethods.IsPost(context.Request.Method)
        && context.Request.Path.Equals("/api/v1/deliveries/path", StringComparison.OrdinalIgnoreCase))
    {
        context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("MicroFarmManager.Api.Deliveries.Path")
            .LogInformation("POST /api/v1/deliveries/path {StatusCode}", context.Response.StatusCode);
    }
});
app.UseRequestTimeouts();
app.UseIdempotencyBuffering();

if (app.Environment.IsDevelopment())
{
    // The document and Swagger UI describe every route. They stay on the local
    // API; production keeps the strict page policy and does not serve them.
    app.MapOpenApi().AllowAnonymous().DisableRequestTimeout();
    app.UseSwaggerUI(options =>
    {
        options.DocumentTitle = "MicroFarmManager API";
        options.SwaggerEndpoint("/openapi/v1.json", "MicroFarmManager API");
        options.ConfigObject.ValidatorUrl = null;
    });
}

app.MapGet("/health", async (
    [Microsoft.AspNetCore.Mvc.FromServices] Npgsql.NpgsqlDataSource dataSource,
    [Microsoft.AspNetCore.Mvc.FromServices] ILoggerFactory loggerFactory,
    [Microsoft.AspNetCore.Mvc.FromServices] WorkerHeartbeats heartbeats,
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
            // Worker trouble is reported here and to Sentry, but does not fail the probe:
            // restarting the API would not fix a provider outage.
            workers = heartbeats.Failing().Count == 0 ? "ok" : "failing",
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

app.MapSupabaseSendSmsHookEndpoints();
app.MapOnboardingEndpoints();
app.MapMeEndpoints();
app.MapOrganizationEndpoints();
app.MapTeamEndpoints();
app.MapTeamJoinEndpoints();
app.MapRoleEndpoints();
app.MapModuleEndpoints();
app.MapSetupListEndpoints();
app.MapCatalogEndpoints();
app.MapProductEndpoints();
app.MapProductGroupEndpoints();
app.MapProductImportEndpoints();
app.MapStorefrontPanelEndpoints();
app.MapBrandedBannerEndpoints();
app.MapBrandedAppSettingsEndpoints();
app.MapHouseholdDeliveryEndpoints();
app.MapBrandedSubscriptionEndpoints();
app.MapCustomerSubscriptionSettingsEndpoints();
app.MapCustomerSubscriptionCatalogEndpoints();
app.MapStarterCatalogEndpoints();
app.MapCustomerEndpoints();
app.MapCustomerImportEndpoints();
app.MapOrderEndpoints();
app.MapBatchEndpoints();
app.MapSurplusEndpoints();
app.MapStandingOrderEndpoints();
app.MapPlanningEndpoints();
app.MapTaskEndpoints();
app.MapInventoryEndpoints();
app.MapHarvestAllocationEndpoints();
app.MapPackagedStockEndpoints();
app.MapStockEndpoints();
app.MapLabelEndpoints();
app.MapReportEndpoints();
app.MapAnalyticsEndpoints();
app.MapNotificationEndpoints();
app.MapRealtimeEndpoints();
app.MapDeviceEndpoints();
app.MapDeliveryEndpoints();
app.MapDeliveryDayEndpoints();
app.MapRiderEndpoints();
app.MapShopifyEndpoints();
app.MapWooCommerceEndpoints();
app.MapRazorpayEndpoints();
app.MapBillingEndpoints();
app.MapStripeEndpoints();
app.MapPaymentLinkEndpoints();
app.MapOrderPaymentEndpoints();
app.MapWhatsAppEndpoints();
app.MapMessagingCustomerEndpoints();
app.MapMessagingCampaignEndpoints();
app.MapMessagingDeviceEndpoints();
app.MapMessagingWhatsAppTemplateEndpoints();
app.MapMessagingApnsEndpoints();
app.MapReferralEndpoints();
app.MapAppCheckoutEndpoints();
app.MapMcpTokenEndpoints();
app.MapCalendarFeedEndpoints();
app.MapQuickBooksEndpoints();
app.MapZohoBooksEndpoints();
app.MapMicroFarmMcp();
app.MapDeliveryZoneEndpoints();
app.MapDeliveryAreaEndpoints();
app.MapCustomerLocationEndpoints();
app.MapPosSetupEndpoints();
app.MapGstSettingsEndpoints();
app.MapPosEndpoints();
app.MapPosDayEndpoints();
app.MapPosReturnEndpoints();
app.MapPosUpiQrEndpoints();
app.MapBillEndpoints();
app.MapBrandPlanEndpoints();
app.MapPlatformBrandEndpoints();
app.MapBrandBillEndpoints();
app.MapPlatformBillEndpoints();
app.MapPlatformPauseEndpoints();
app.MapPlatformDetailsEndpoints();

app.Run();

public partial class Program;
