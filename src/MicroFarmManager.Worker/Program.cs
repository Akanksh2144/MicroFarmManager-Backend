using MicroFarmManager.Infrastructure;
using MicroFarmManager.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddMicroFarmInfrastructure(
    builder.Configuration.GetConnectionString("Postgres")
    ?? "Host=localhost;Port=5432;Database=microfarm;Username=microfarm;Password=microfarm");

builder.Services.AddHostedService<PlanningHeartbeatWorker>();

var host = builder.Build();
host.Run();
