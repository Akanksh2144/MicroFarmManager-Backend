using MicroFarmManager.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddHostedService<PlanningHeartbeatWorker>();

var host = builder.Build();
host.Run();
