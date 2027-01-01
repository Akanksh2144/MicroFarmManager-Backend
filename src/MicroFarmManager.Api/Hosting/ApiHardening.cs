using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.RateLimiting;

namespace MicroFarmManager.Api.Hosting;

internal static class ApiHardening
{
    private static readonly PathString HealthPath = new("/health");
    private static readonly PathString SwaggerUiPath = new("/swagger");
    private static readonly PathString OpenApiPath = new("/openapi");
    private static readonly PathString StreamPath = new("/api/v1/realtime/stream");
    private static readonly PathString DirectoryPath = new("/api/v1/app/farms");
    private const string LockedDownContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
    private const string SwaggerUiContentSecurityPolicy =
        "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; connect-src 'self'; frame-ancestors 'none'";
    private static readonly PathString IntegrationsPath = new("/api/v1/integrations");
    private static readonly PathString PosPairingsPath = new("/api/v1/pos/pairings");
    private static readonly PathString BillsPath = new("/api/v1/bills");
    private static readonly PathString ShopifyCompliancePath = new("/api/v1/integrations/shopify/compliance");

    /// <summary>
    /// Per-caller token buckets: signed-in users by subject, anonymous traffic by
    /// client address. Reads and writes get separate budgets so a burst of saves
    /// never blocks the dashboard from loading. Realtime streams are capped by how
    /// many a caller holds open rather than by rate.
    /// </summary>
    public static IServiceCollection AddApiRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("RateLimiting");
        var enabled = section.GetValue("Enabled", true);
        var readsPerMinute = Math.Max(1, section.GetValue("ReadsPerMinute", 600));
        var writesPerMinute = Math.Max(1, section.GetValue("WritesPerMinute", 120));
        var anonymousPerMinute = Math.Max(1, section.GetValue("AnonymousPerMinute", 60));
        var streamsPerUser = Math.Max(1, section.GetValue("StreamsPerUser", 10));
        var webhooksPerMinute = Math.Max(1, section.GetValue("WebhooksPerMinute", 600));
        var mcpCallsPerMinute = Math.Max(1, section.GetValue("McpCallsPerMinute", 60));
        var calendarFetchesPerMinute = Math.Max(1, section.GetValue("CalendarFetchesPerMinute", 12));
        var pairingsPerMinute = Math.Max(1, section.GetValue("PosPairingsPerMinute", 12));
        var billsPerMinute = Math.Max(1, section.GetValue("BillsPerMinute", 600));
        var directorySearchesPerMinute = Math.Max(1, section.GetValue("DirectorySearchesPerMinute", 30));

        return services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, cancellationToken) =>
            {
                var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait)
                    ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds))
                    : 10;
                context.HttpContext.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);

                await Results.Problem(
                        title: "Too many requests",
                        detail: $"Slow down and try again in {retryAfter} seconds.",
                        statusCode: StatusCodes.Status429TooManyRequests)
                    .ExecuteAsync(context.HttpContext)
                    .ConfigureAwait(false);
            };

            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                if (!enabled
                    || context.Request.Path.StartsWithSegments(HealthPath)
                    || context.Request.Path.StartsWithSegments(SwaggerUiPath)
                    || context.Request.Path.StartsWithSegments(OpenApiPath)
                    || HttpMethods.IsOptions(context.Request.Method))
                {
                    return RateLimitPartition.GetNoLimiter(string.Empty);
                }

                // A POS device has no person behind it, but it's known, so a shop's devices don't share one address's budget.
                var subject = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? (context.User.FindFirstValue(PosDevices.DeviceIdClaim) is { } device ? $"pos:{device}" : null);
                var caller = subject is not null
                    ? $"user:{subject}"
                    : $"ip:{context.Connection.RemoteIpAddress}";

                if (context.Request.Path.StartsWithSegments(McpTokens.Path))
                {
                    var token = context.User.FindFirstValue(McpTokens.TokenIdClaim);
                    return RateLimitPartition.GetTokenBucketLimiter(token is null ? $"mcp:{caller}" : $"mcp:{token}", _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = mcpCallsPerMinute,
                        TokensPerPeriod = Math.Max(1, mcpCallsPerMinute / 6),
                        ReplenishmentPeriod = TimeSpan.FromSeconds(10),
                        AutoReplenishment = true,
                        QueueLimit = 0,
                    });
                }

                if (context.Request.Path.StartsWithSegments(CalendarFeeds.Path))
                {
                    var feed = context.User.FindFirstValue(CalendarFeeds.FeedIdClaim);
                    return RateLimitPartition.GetTokenBucketLimiter(feed is null ? $"calendar:{caller}" : $"calendar:{feed}", _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = calendarFetchesPerMinute,
                        TokensPerPeriod = Math.Max(1, calendarFetchesPerMinute / 6),
                        ReplenishmentPeriod = TimeSpan.FromSeconds(10),
                        AutoReplenishment = true,
                        QueueLimit = 0,
                    });
                }

                if (context.Request.Path.StartsWithSegments(DirectoryPath))
                {
                    return RateLimitPartition.GetTokenBucketLimiter($"directory:{caller}", _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = directorySearchesPerMinute,
                        TokensPerPeriod = Math.Max(1, directorySearchesPerMinute / 6),
                        ReplenishmentPeriod = TimeSpan.FromSeconds(10),
                        AutoReplenishment = true,
                        QueueLimit = 0,
                    });
                }

                // Anyone can ask for a code, and each one is a row.
                if (HttpMethods.IsPost(context.Request.Method) && context.Request.Path.StartsWithSegments(PosPairingsPath))
                {
                    return RateLimitPartition.GetTokenBucketLimiter($"pos-pairing:{caller}", _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = pairingsPerMinute,
                        TokensPerPeriod = Math.Max(1, pairingsPerMinute / 6),
                        ReplenishmentPeriod = TimeSpan.FromSeconds(10),
                        AutoReplenishment = true,
                        QueueLimit = 0,
                    });
                }

                // Customers open their bills through our site, so they all come from its few addresses.
                if (subject is null && context.Request.Path.StartsWithSegments(BillsPath))
                {
                    return RateLimitPartition.GetTokenBucketLimiter($"bill:{caller}", _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = billsPerMinute,
                        TokensPerPeriod = Math.Max(1, billsPerMinute / 6),
                        ReplenishmentPeriod = TimeSpan.FromSeconds(10),
                        AutoReplenishment = true,
                        QueueLimit = 0,
                    });
                }

                if (context.Request.Path.StartsWithSegments(StreamPath))
                {
                    return RateLimitPartition.GetConcurrencyLimiter($"stream:{caller}", _ => new ConcurrencyLimiterOptions
                    {
                        PermitLimit = streamsPerUser,
                        QueueLimit = 0,
                    });
                }

                if (IsProviderWebhook(context.Request.Path))
                {
                    return RateLimitPartition.GetTokenBucketLimiter($"webhook:ip:{context.Connection.RemoteIpAddress}", _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = webhooksPerMinute,
                        TokensPerPeriod = Math.Max(1, webhooksPerMinute / 6),
                        ReplenishmentPeriod = TimeSpan.FromSeconds(10),
                        AutoReplenishment = true,
                        QueueLimit = 0,
                    });
                }

                var isRead = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
                var perMinute = subject is null ? anonymousPerMinute : isRead ? readsPerMinute : writesPerMinute;

                return RateLimitPartition.GetTokenBucketLimiter($"{caller}:{(isRead ? "r" : "w")}", _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = perMinute,
                    TokensPerPeriod = Math.Max(1, perMinute / 6),
                    ReplenishmentPeriod = TimeSpan.FromSeconds(10),
                    AutoReplenishment = true,
                    QueueLimit = 0,
                });
            });
        });
    }

    /// <summary>
    /// Signed callbacks from Shopify, WooCommerce, Stripe, Razorpay and WhatsApp, which arrive
    /// in bursts from a few provider addresses and are disabled by the provider after repeated failures.
    /// </summary>
    internal static bool IsProviderWebhook(PathString path)
    {
        if (path.StartsWithSegments(ShopifyCompliancePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!path.StartsWithSegments(IntegrationsPath, StringComparison.OrdinalIgnoreCase, out var rest))
        {
            return false;
        }

        var segments = (rest.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 3 && string.Equals(segments[1], "webhooks", StringComparison.OrdinalIgnoreCase);
    }

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app, IWebHostEnvironment environment)
    {
        var sendHsts = !environment.IsDevelopment();
        var serveDocsUi = environment.IsDevelopment();

        return app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers.XContentTypeOptions = "nosniff";
                headers.XFrameOptions = "DENY";
                headers["Referrer-Policy"] = "no-referrer";
                // Swagger UI is same-origin script and style. Every other response stays locked down.
                headers.ContentSecurityPolicy = serveDocsUi && context.Request.Path.StartsWithSegments(SwaggerUiPath)
                    ? SwaggerUiContentSecurityPolicy
                    : LockedDownContentSecurityPolicy;

                if (sendHsts && context.Request.IsHttps)
                {
                    headers.StrictTransportSecurity = "max-age=31536000; includeSubDomains";
                }

                return Task.CompletedTask;
            });

            return next(context);
        });
    }
}
