using MicroFarmManager.Api.Contracts;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddSupabaseAuthentication(builder.Configuration);
builder.Services.AddMicroFarmInfrastructure(
    builder.Configuration.GetConnectionString("Postgres")
    ?? "Host=localhost;Port=5432;Database=microfarm;Username=microfarm;Password=microfarm");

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

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    timestampUtc = DateTimeOffset.UtcNow,
}))
.WithName("Health")
.AllowAnonymous();

// Stateless what-if planning. Persistence-backed planning lands with the
// orders module; the engine itself is already the single source of truth.
app.MapPost("/api/v1/planning/preview", (PlanPreviewRequest request) =>
{
    var proposal = ProductionPlanner.Plan(request.ToDomain());
    return Results.Ok(PlanPreviewResponse.From(proposal));
})
.WithName("PreviewProductionPlan")
.RequireAuthorization();

app.MapOnboardingEndpoints();
app.MapMeEndpoints();
app.MapOrganizationEndpoints();
app.MapCatalogEndpoints();
app.MapBatchEndpoints();

app.Run();
