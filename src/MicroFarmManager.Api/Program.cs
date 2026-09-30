using MicroFarmManager.Api.Contracts;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new UtcDateTimeOffsetConverter()));
builder.Services.AddSupabaseAuthentication(builder.Configuration);
builder.Services.AddMicroFarmInfrastructure(PostgresConnectionString.Resolve(
    builder.Configuration.GetConnectionString("Postgres"),
    builder.Environment.IsDevelopment()));

// The browser client is served from a different origin, so CORS is part of the
// deployment contract. Configure Cors:AllowedOrigins in production; without it
// only development accepts cross-origin requests.
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];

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

    policy.AllowAnyHeader().AllowAnyMethod();
}));

builder.Services.AddMicroFarmRateLimiting();

var app = builder.Build();

EndpointHelpers.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MicroFarmManager.Api.Database");

if (allowedOrigins.Length == 0 && !app.Environment.IsDevelopment())
{
    app.Logger.LogWarning("Cors:AllowedOrigins is not configured; cross-origin browser requests will be rejected.");
}

app.UseExceptionHandler();

app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseTenantResolution();
app.UseAuthorization();

app.MapOpenApi().AllowAnonymous();

app.MapGet("/health", async (
    [Microsoft.AspNetCore.Mvc.FromServices] Npgsql.NpgsqlDataSource dataSource,
    [Microsoft.AspNetCore.Mvc.FromServices] ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    try
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        await command.ExecuteScalarAsync(cancellationToken);

        return Results.Ok(new
        {
            status = "healthy",
            database = "connected",
            timestampUtc = DateTimeOffset.UtcNow,
        });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Health check could not reach the database.");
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
app.MapCatalogImportEndpoints();
app.MapProductEndpoints();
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
app.MapDeviceEndpoints();
app.MapDeliveryEndpoints();

app.Run();
