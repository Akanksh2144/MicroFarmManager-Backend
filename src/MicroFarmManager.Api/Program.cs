using MicroFarmManager.Api.Contracts;
using MicroFarmManager.Domain.Scheduling;
using MicroFarmManager.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddMicroFarmInfrastructure(
    builder.Configuration.GetConnectionString("Postgres")
    ?? "Host=localhost;Port=5432;Database=microfarm;Username=microfarm;Password=microfarm");

var app = builder.Build();

app.UseExceptionHandler();
app.MapOpenApi();

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    timestampUtc = DateTimeOffset.UtcNow,
}))
.WithName("Health");

// Stateless what-if planning. Persistence-backed planning lands with the
// orders module; the engine itself is already the single source of truth.
app.MapPost("/api/v1/planning/preview", (PlanPreviewRequest request) =>
{
    var proposal = ProductionPlanner.Plan(request.ToDomain());
    return Results.Ok(PlanPreviewResponse.From(proposal));
})
.WithName("PreviewProductionPlan");

app.Run();
