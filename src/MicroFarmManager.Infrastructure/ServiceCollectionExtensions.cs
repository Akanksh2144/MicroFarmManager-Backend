using System.Diagnostics;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using MicroFarmManager.Infrastructure.Realtime;
using MicroFarmManager.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace MicroFarmManager.Infrastructure;

public static class ServiceCollectionExtensions
{
    // CLR enums and the PostgreSQL enum types owned by the schema repo. Each must
    // be mapped on the data source (parameters, readers) and on the EF options
    // (model and query translation); EF otherwise treats the column as integer.
    internal static readonly (Type ClrType, string PgName)[] EnumMappings =
    [
        (typeof(CropCategory), "crop_category"),
        (typeof(BatchStatus), "batch_status"),
        (typeof(BatchProductionType), "batch_production_type"),
        (typeof(TraySize), "tray_size"),
        (typeof(GrowingMedium), "growing_medium"),
        (typeof(CustomerType), "customer_type"),
        (typeof(PaymentTermsType), "payment_terms_type"),
        (typeof(SalesOrderStatus), "sales_order_status"),
        (typeof(OrderFulfillmentStatus), "order_fulfillment_status"),
        (typeof(OrderPaymentStatus), "order_payment_status"),
        (typeof(RecipeType), "recipe_type"),
        (typeof(TaskCategory), "task_category"),
        (typeof(TaskPriority), "task_priority"),
        (typeof(OperationalTaskStatus), "task_status"),
        (typeof(TaskRecurrenceFrequency), "task_recurrence_frequency"),
        (typeof(ConsumableCategory), "consumable_category"),
        (typeof(UomDimension), "uom_dimension"),
        (typeof(SeedLotStatus), "seed_lot_status"),
        (typeof(InventoryTransactionType), "inventory_transaction_type"),
        (typeof(HarvestQualityGrade), "harvest_quality_grade"),
        (typeof(PackagedStockStatus), "packaged_stock_status"),
        (typeof(InventoryLocationType), "inventory_location_type"),
        (typeof(ProductType), "product_type"),
    ];

    public static IServiceCollection AddMicroFarmInfrastructure(
        this IServiceCollection services,
        string connectionString)
    {
        var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
        foreach (var (clrType, pgName) in EnumMappings)
        {
            dataSourceBuilder.MapEnum(clrType, pgName);
        }

        // Queries outside a recorded request trace (health checks, unsampled
        // requests) would otherwise surface as standalone database traces.
        dataSourceBuilder.ConfigureTracing(tracing => tracing
            .ConfigureCommandFilter(_ => Activity.Current is { Recorded: true })
            .ConfigureBatchFilter(_ => Activity.Current is { Recorded: true }));
        var dataSource = dataSourceBuilder.Build();

        services.AddSingleton(dataSource);
        services.AddScoped<CallerClaimInterceptor>();
        services.AddDbContext<MicroFarmDbContext>((provider, options) => options
            .UseNpgsql(dataSource, npgsql =>
            {
                foreach (var (clrType, pgName) in EnumMappings)
                {
                    npgsql.MapEnum(clrType, pgName);
                }
            })
            .AddInterceptors(provider.GetRequiredService<CallerClaimInterceptor>()));
        services.AddScoped<AmbientTenantContext>();
        services.AddScoped<ITenantContext>(provider => provider.GetRequiredService<AmbientTenantContext>());
        services.AddScoped<AmbientCallerContext>();
        services.AddScoped<ICallerContext>(provider => provider.GetRequiredService<AmbientCallerContext>());
        services.AddScoped<ITenantMembershipLookup, TenantMembershipLookup>();
        services.AddScoped<IPermissionChecker, MicroFarmManager.Infrastructure.Security.SqlPermissionChecker>();

        services.AddScoped<MicroFarmManager.Application.Planning.IPlanningDataProvider, MicroFarmManager.Infrastructure.Planning.EfPlanningDataProvider>();
        services.AddScoped<MicroFarmManager.Application.Planning.IProductionPlanStore, MicroFarmManager.Infrastructure.Planning.EfProductionPlanStore>();
        services.AddScoped<MicroFarmManager.Application.Planning.IProductionPlanningService, MicroFarmManager.Application.Planning.ProductionPlanningService>();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<Operations.WorkerHeartbeats>();

        services.AddSingleton<RealtimeEventHub>();
        services.AddSingleton<PostgresRealtimeEventService>();
        services.AddSingleton<IRealtimeEventService>(provider => provider.GetRequiredService<PostgresRealtimeEventService>());
        services.AddHostedService<RealtimeNotifyPublisher>();
        services.AddHostedService<RealtimeNotifyListener>();

        return services;
    }
}
