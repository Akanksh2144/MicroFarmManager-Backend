using MicroFarmManager.Infrastructure;
using MicroFarmManager.Infrastructure.Push;
using MicroFarmManager.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddMicroFarmInfrastructure(PostgresConnectionString.Resolve(
    builder.Configuration.GetConnectionString("Postgres"),
    builder.Environment.IsDevelopment()));

builder.Services.AddHostedService<PlanningHeartbeatWorker>();
builder.Services.AddMicroFarmPush(builder.Configuration);

var host = builder.Build();
host.Run();
