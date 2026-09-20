using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using MicroFarmManager.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MicroFarmManager.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMicroFarmInfrastructure(
        this IServiceCollection services,
        string connectionString)
    {
        services.AddDbContext<MicroFarmDbContext>(options => options.UseNpgsql(connectionString));
        services.AddScoped<AmbientTenantContext>();
        services.AddScoped<ITenantContext>(provider => provider.GetRequiredService<AmbientTenantContext>());

        return services;
    }
}
