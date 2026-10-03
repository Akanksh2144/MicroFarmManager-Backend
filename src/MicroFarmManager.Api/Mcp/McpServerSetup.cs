using System.ComponentModel;
using System.Diagnostics;
using MicroFarmManager.Api.Security;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MicroFarmManager.Api.Mcp;

/// <summary>
/// The read-only MCP server at /mcp, for AI assistants signed in with a farm's MCP access
/// token. Stateless: each request is handled inside its own HTTP request, so the tools
/// see the tenant, permissions and facility scope the middleware resolved for it.
/// </summary>
public static class McpServerSetup
{
    private const string Instructions = """
        MicroFarm Manager runs a microgreens farm: orders and customers, growing batches,
        tasks, harvests, stock and payments. Every tool only reads; nothing you call changes
        the farm. Dates are yyyy-MM-dd in the farm's own time zone, and "today" in tool
        defaults is the farm's today. Amounts are in the order's currency (usually INR).
        Results are capped (usually 50 rows): when "truncated" is true, narrow the query.
        A tool error saying the role can't see an area means the token owner lacks access.
        """;

    public static IServiceCollection AddMicroFarmMcp(this IServiceCollection services)
    {
        services.AddScoped<McpFarm>();
        services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "microfarm-manager", Title = "MicroFarm Manager", Version = "1.0.0" };
                options.ServerInstructions = Instructions;
                options.ScopeRequests = false;
            })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<OrderTools>()
            .WithTools<ProductionTools>()
            .WithTools<StockTools>()
            .WithTools<MoneyTools>()
            .WithPrompts<FarmPrompts>()
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
            {
                var logger = context.Services!.GetRequiredService<ILoggerFactory>().CreateLogger("MicroFarmManager.Api.Mcp");
                var started = Stopwatch.GetTimestamp();
                var result = await next(context, cancellationToken);
                logger.LogInformation(
                    "MCP tool {Tool} for token {TokenId} finished in {ElapsedMs} ms (error: {IsError})",
                    context.Params?.Name,
                    context.User?.FindFirst(McpTokens.TokenIdClaim)?.Value,
                    (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    result.IsError == true);
                return result;
            }));
        return services;
    }

    public static IEndpointRouteBuilder MapMicroFarmMcp(this IEndpointRouteBuilder app)
    {
        app.MapMcp(McpTokens.Path.Value!).RequireAuthorization(McpTokens.Policy);
        return app;
    }
}

[McpServerPromptType]
public sealed class FarmPrompts
{
    [McpServerPrompt(Name = "plan_tomorrows_harvest", Title = "Plan tomorrow's harvest")]
    [Description("Work out what to harvest and pack for tomorrow's deliveries, and what's short.")]
    public static string PlanTomorrowsHarvest() => """
        Plan tomorrow's harvest and packing for my farm.
        1. Call harvest_schedule for tomorrow to see which batches are ready and how much each product's orders need.
        2. Call packaged_stock to see what's already packed and available.
        3. Call list_orders for tomorrow to see each delivery.
        Then give me: what to harvest (batch, crop, trays, expected grams), what to pack per product after using packed stock,
        any product where demand is more than ready batches plus stock (with the shortfall), and the deliveries in order.
        Keep it short and practical, like a list for the crew.
        """;

    [McpServerPrompt(Name = "weekly_sales_review", Title = "Weekly sales review")]
    [Description("Review the last 7 days of sales, unpaid orders and open payment links.")]
    public static string WeeklySalesReview() => """
        Review my farm's sales for the last 7 days.
        1. Call sales_summary for the last 7 days, and again for the 7 days before that to compare.
        2. Call unpaid_orders and open_payment_links.
        Then tell me: revenue and order count versus the week before, top products and customers, how much is unpaid and
        who to follow up with (oldest first, with phone numbers), and anything unusual. Use the order currency.
        """;
}
