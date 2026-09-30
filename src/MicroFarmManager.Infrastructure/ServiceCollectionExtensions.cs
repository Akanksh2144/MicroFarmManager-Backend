using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using MicroFarmManager.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MicroFarmManager.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMicroFarmInfrastructure(
        this IServiceCollection services,
        string connectionString)
    {
        // Enum mappings must live on the data source so EF Core translates the
        // CLR enums to the PostgreSQL enum types owned by the schema repo.
        var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
        dataSourceBuilder.MapEnum<UomDimension>("uom_dimension");
        dataSourceBuilder.MapEnum<CropCategory>("crop_category");
        dataSourceBuilder.MapEnum<BatchStatus>("batch_status");
        dataSourceBuilder.MapEnum<BatchProductionType>("batch_production_type");
        dataSourceBuilder.MapEnum<TraySize>("tray_size");
        dataSourceBuilder.MapEnum<GrowingMedium>("growing_medium");
        dataSourceBuilder.MapEnum<CustomerType>("customer_type");
        dataSourceBuilder.MapEnum<PaymentTermsType>("payment_terms_type");
        dataSourceBuilder.MapEnum<SalesOrderStatus>("sales_order_status");
        dataSourceBuilder.MapEnum<OrderFulfillmentStatus>("order_fulfillment_status");
        dataSourceBuilder.MapEnum<OrderPaymentStatus>("order_payment_status");
        dataSourceBuilder.MapEnum<RecipeType>("recipe_type");
        dataSourceBuilder.MapEnum<TaskCategory>("task_category");
        dataSourceBuilder.MapEnum<TaskPriority>("task_priority");
        dataSourceBuilder.MapEnum<OperationalTaskStatus>("task_status");
        dataSourceBuilder.MapEnum<ConsumableCategory>("consumable_category");
        dataSourceBuilder.MapEnum<SeedLotStatus>("seed_lot_status");
        dataSourceBuilder.MapEnum<InventoryTransactionType>("inventory_transaction_type");
        dataSourceBuilder.MapEnum<HarvestQualityGrade>("harvest_quality_grade");
        dataSourceBuilder.MapEnum<PackagedStockStatus>("packaged_stock_status");
        dataSourceBuilder.MapEnum<InventoryLocationType>("inventory_location_type");
        var dataSource = dataSourceBuilder.Build();

        services.AddSingleton(dataSource);
        services.AddScoped<CallerClaimInterceptor>();
        services.AddDbContext<MicroFarmDbContext>((provider, options) => options
            .UseNpgsql(dataSource)
            .AddInterceptors(provider.GetRequiredService<CallerClaimInterceptor>()));
        services.AddScoped<AmbientTenantContext>();
        services.AddScoped<ITenantContext>(provider => provider.GetRequiredService<AmbientTenantContext>());
        services.AddSingleton<IMembershipDirectory, MembershipDirectory>();
        services.AddScoped<CallerAccess>();

        services.AddScoped<MicroFarmManager.Application.Planning.IPlanningDataProvider, MicroFarmManager.Infrastructure.Planning.EfPlanningDataProvider>();
        services.AddScoped<MicroFarmManager.Application.Planning.IProductionPlanStore, MicroFarmManager.Infrastructure.Planning.EfProductionPlanStore>();
        services.AddScoped<MicroFarmManager.Application.Planning.IProductionPlanningService, MicroFarmManager.Application.Planning.ProductionPlanningService>();

        services.AddSingleton<MicroFarmManager.Infrastructure.Realtime.RealtimeEventService>();
        services.AddSingleton<IRealtimeEventService>(provider => provider.GetRequiredService<MicroFarmManager.Infrastructure.Realtime.RealtimeEventService>());
        services.AddHostedService<MicroFarmManager.Infrastructure.Realtime.PostgresRealtimeBridge>();

        return services;
    }
}
