using System.Security.Claims;
using System.Threading.RateLimiting;

namespace MicroFarmManager.Api.Security;

public static class RateLimiting
{
    public const string Onboarding = "onboarding";
    public const string Scan = "scan";
    public const string Realtime = "realtime";

    public static IServiceCollection AddMicroFarmRateLimiting(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                RateLimitPartition.GetFixedWindowLimiter(PartitionKey(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 600,
                    Window = TimeSpan.FromMinutes(1),
                }));

            options.AddPolicy(Onboarding, context =>
                RateLimitPartition.GetFixedWindowLimiter(PartitionKey(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(1),
                }));

            options.AddPolicy(Scan, context =>
                RateLimitPartition.GetFixedWindowLimiter(PartitionKey(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 6,
                    Window = TimeSpan.FromMinutes(1),
                }));

            options.AddPolicy(Realtime, context =>
                RateLimitPartition.GetConcurrencyLimiter(PartitionKey(context), _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = 5,
                    QueueLimit = 0,
                }));
        });

    private static string PartitionKey(HttpContext context) =>
        context.User.FindFirstValue("sub") is { Length: > 0 } sub
            ? $"user:{sub}"
            : $"ip:{context.Connection.RemoteIpAddress}";
}
