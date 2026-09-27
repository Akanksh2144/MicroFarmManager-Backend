using MicroFarmManager.Api.Contracts;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddSupabaseAuthentication(builder.Configuration);
var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? Environment.GetEnvironmentVariable("DATABASE_URL")
    ?? Environment.GetEnvironmentVariable("POSTGRES_URL")
    ?? "Host=localhost;Port=5432;Database=microfarm;Username=microfarm;Password=microfarm";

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
        TrustServerCertificate = true,
    };
    connectionString = csb.ConnectionString;
}

builder.Services.AddMicroFarmInfrastructure(connectionString);

// The browser client is served from a different origin, so CORS is part of the
// deployment contract. Configure Cors:AllowedOrigins in production.
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];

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

app.UseExceptionHandler();

app.UseCors();
app.UseAuthentication();
app.UseTenantResolution();
app.UseAuthorization();

app.MapOpenApi().AllowAnonymous();

app.MapGet("/health", async (
    [Microsoft.AspNetCore.Mvc.FromServices] Npgsql.NpgsqlDataSource dataSource,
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
        return Results.Json(new
        {
            status = "unhealthy",
            database = "disconnected",
            error = ex.Message,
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
