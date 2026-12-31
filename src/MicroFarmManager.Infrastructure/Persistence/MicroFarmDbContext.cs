using System.Text.RegularExpressions;
using MicroFarmManager.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Infrastructure.Persistence;

/// <summary>
/// Maps the persistence records onto the existing Supabase schema. The schema
/// is owned by the SQL migration repo, so this context never runs migrations;
/// it only reads and writes. Tenant isolation is enforced here: every query
/// filters on the organization id carried by the token's farm_id claim.
/// </summary>
public sealed class MicroFarmDbContext : DbContext
{
    private readonly ITenantContext _tenant;

    public MicroFarmDbContext(DbContextOptions<MicroFarmDbContext> options, ITenantContext tenant)
        : base(options)
    {
        _tenant = tenant;
    }

    public DbSet<OrganizationRecord> Organizations => Set<OrganizationRecord>();

    public DbSet<FacilityRecord> Facilities => Set<FacilityRecord>();

    public DbSet<CropRecord> Crops => Set<CropRecord>();

    public DbSet<CropGrowStageRecord> CropGrowStages => Set<CropGrowStageRecord>();

    public DbSet<CropSeedMixComponentRecord> CropSeedMixComponents => Set<CropSeedMixComponentRecord>();

    public DbSet<CustomerRecord> Customers => Set<CustomerRecord>();

    public DbSet<SalesOrderRecord> SalesOrders => Set<SalesOrderRecord>();

    public DbSet<SalesOrderLineRecord> SalesOrderLines => Set<SalesOrderLineRecord>();

    public DbSet<BatchRecord> Batches => Set<BatchRecord>();

    public DbSet<BatchGrowStageRecord> BatchGrowStages => Set<BatchGrowStageRecord>();

    public DbSet<TaskRecord> Tasks => Set<TaskRecord>();

    public DbSet<TaskRecurrenceRecord> TaskRecurrences => Set<TaskRecurrenceRecord>();

    public DbSet<ConsumableItemRecord> ConsumableItems => Set<ConsumableItemRecord>();

    public DbSet<SeedLotRecord> SeedLots => Set<SeedLotRecord>();

    public DbSet<SupplierRecord> Suppliers => Set<SupplierRecord>();

    public DbSet<InventoryTransactionRecord> InventoryTransactions => Set<InventoryTransactionRecord>();

    public DbSet<SalesOrderAllocationRecord> SalesOrderAllocations => Set<SalesOrderAllocationRecord>();

    public DbSet<ProductRecord> Products => Set<ProductRecord>();

    public DbSet<HarvestLogRecord> HarvestLogs => Set<HarvestLogRecord>();

    public DbSet<PackagedStockRecord> PackagedStock => Set<PackagedStockRecord>();

    public DbSet<InventoryLocationRecord> InventoryLocations => Set<InventoryLocationRecord>();

    public DbSet<InventoryBalanceRecord> InventoryBalances => Set<InventoryBalanceRecord>();

    public DbSet<SystemAlertRecord> SystemAlerts => Set<SystemAlertRecord>();

    public DbSet<ProductRecipeItemRecord> ProductRecipeItems => Set<ProductRecipeItemRecord>();

    public DbSet<ProductionPlanVersionRecord> ProductionPlanVersions => Set<ProductionPlanVersionRecord>();

    public DbSet<BatchLossRecord> BatchLosses => Set<BatchLossRecord>();

    public DbSet<BatchCustomerAllocationRecord> BatchCustomerAllocations => Set<BatchCustomerAllocationRecord>();

    public DbSet<SurplusLotRecord> SurplusLots => Set<SurplusLotRecord>();

    public DbSet<StandingOrderRecord> StandingOrders => Set<StandingOrderRecord>();

    public DbSet<StandingOrderLineRecord> StandingOrderLines => Set<StandingOrderLineRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<OrganizationRecord>(entity =>
        {
            entity.ToTable("organizations");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Currency).HasColumnType("character(3)");
            entity.Property(record => record.OnboardingDetails).HasColumnType("jsonb");
            entity.Property(record => record.OrderCode).ValueGeneratedOnAdd();
            entity.HasQueryFilter(record => record.Id == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<FacilityRecord>(entity =>
        {
            entity.ToTable("facilities");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Country).HasColumnType("character(2)");
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<CropRecord>(entity =>
        {
            entity.ToTable("crops");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);

            entity.HasOne<CropRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.ForkedFromCropId, record.OrganizationId })
                .HasPrincipalKey(crop => new { crop.Id, crop.OrganizationId })
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<CropGrowStageRecord>(entity =>
        {
            entity.ToTable("crop_grow_stages");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Amount).HasColumnType("numeric(6,1)");
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);

            entity.HasOne<CropRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.CropId, record.OrganizationId })
                .HasPrincipalKey(crop => new { crop.Id, crop.OrganizationId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CropSeedMixComponentRecord>(entity =>
        {
            entity.ToTable("crop_seed_mix_components");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);

            entity.HasOne<CropRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.CropId, record.OrganizationId })
                .HasPrincipalKey(crop => new { crop.Id, crop.OrganizationId })
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<CropRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.ComponentCropId, record.OrganizationId })
                .HasPrincipalKey(crop => new { crop.Id, crop.OrganizationId })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(record => new { record.CropId, record.ComponentCropId }).IsUnique();
        });

        modelBuilder.Entity<CustomerRecord>(entity =>
        {
            entity.ToTable("customers");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Currency).HasColumnType("character(3)");
            entity.Property(record => record.DeliveryCountry).HasColumnType("character(2)");
            // One that was joined into another is empty, and nothing points at it.
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value && record.JoinedInto == null);
        });

        modelBuilder.Entity<SalesOrderRecord>(entity =>
        {
            entity.ToTable("sales_orders");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.RefundedAmount).ValueGeneratedOnAddOrUpdate();
            entity.Property(record => record.ReducedAmount).ValueGeneratedOnAddOrUpdate();
            entity.Property(record => record.Currency).HasColumnType("character(3)");
            entity.Property(record => record.DeliveryCountry).HasColumnType("character(2)");
            entity.Property(record => record.OrderDate)
                .HasDefaultValueSql("CURRENT_DATE")
                .ValueGeneratedOnAdd();
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<SalesOrderLineRecord>(entity =>
        {
            entity.ToTable("sales_order_lines");
            entity.Property<uint>("xmin").IsRowVersion();
            entity.HasKey(record => record.Id);
            entity.Property(record => record.RefundedQuantity).ValueGeneratedOnAddOrUpdate();
            entity.Property(record => record.LineSubtotal).ValueGeneratedOnAddOrUpdate();
            entity.Property(record => record.LineTax).ValueGeneratedOnAddOrUpdate();
            entity.Property(record => record.LineTotal).ValueGeneratedOnAddOrUpdate();
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);

            // Mirrors fk_sales_order_lines_order_org. Declaring it is what makes
            // EF insert the order before its lines in a single SaveChanges.
            entity.HasOne<SalesOrderRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.SalesOrderId, record.OrganizationId })
                .HasPrincipalKey(order => new { order.Id, order.OrganizationId });
        });

        modelBuilder.Entity<BatchRecord>(entity =>
        {
            entity.ToTable("batches");
            entity.Property<uint>("xmin").IsRowVersion();
            entity.HasKey(record => record.Id);
            entity.Property(record => record.WasteGrams).HasDefaultValueSql("0.0");
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);

            entity.HasOne<CropRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.CropId, record.OrganizationId })
                .HasPrincipalKey(crop => new { crop.Id, crop.OrganizationId })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<BatchGrowStageRecord>(entity =>
        {
            entity.ToTable("batch_grow_stages");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Amount).HasColumnType("numeric(6,1)");
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<TaskRecord>(entity =>
        {
            entity.ToTable("tasks");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<TaskRecurrenceRecord>(entity =>
        {
            entity.ToTable("task_recurrences");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<ConsumableItemRecord>(entity =>
        {
            entity.ToTable("consumable_items");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<SeedLotRecord>(entity =>
        {
            entity.ToTable("seed_lots");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.ReceivedDate).HasDefaultValueSql("CURRENT_DATE");
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);

            entity.HasOne<CropRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.CropId, record.OrganizationId })
                .HasPrincipalKey(crop => new { crop.Id, crop.OrganizationId })
                .OnDelete(DeleteBehavior.Restrict);

            // Mirrors fk_seed_lots_supplier_org, so a new supplier is inserted first.
            entity.HasOne<SupplierRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.SupplierId, record.OrganizationId })
                .HasPrincipalKey(supplier => new { supplier.Id, supplier.OrganizationId })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SupplierRecord>(entity =>
        {
            entity.ToTable("suppliers");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<InventoryTransactionRecord>(entity =>
        {
            entity.ToTable("inventory_transactions");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Currency).HasColumnType("character(3)");
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);

            // Mirrors fk_inv_tx_balance_org, so a new balance is inserted first.
            entity.HasOne<InventoryBalanceRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.BalanceId, record.OrganizationId })
                .HasPrincipalKey(balance => new { balance.Id, balance.OrganizationId });
        });

        modelBuilder.Entity<SalesOrderAllocationRecord>(entity =>
        {
            entity.ToTable("sales_order_allocations");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);

            // Mirrors fk_order_alloc_stock_org.
            entity.HasOne<PackagedStockRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.PackagedStockId, record.OrganizationId })
                .HasPrincipalKey(stock => new { stock.Id, stock.OrganizationId })
                .IsRequired()
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ProductRecord>(entity =>
        {
            entity.ToTable("products");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Currency).HasColumnType("character(3)");
            entity.Property(record => record.CountsStock).ValueGeneratedOnAddOrUpdate();
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);

            entity.HasOne<CropRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.CropId, record.OrganizationId })
                .HasPrincipalKey(crop => new { crop.Id, crop.OrganizationId })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<HarvestLogRecord>(entity =>
        {
            entity.ToTable("harvest_logs");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.NetYieldGrams).ValueGeneratedOnAddOrUpdate();
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<PackagedStockRecord>(entity =>
        {
            entity.ToTable("packaged_stock");
            entity.Property<uint>("xmin").IsRowVersion();
            entity.HasKey(record => record.Id);
            entity.Property(record => record.UnitsAvailable).ValueGeneratedOnAddOrUpdate();
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<InventoryLocationRecord>(entity =>
        {
            entity.ToTable("inventory_locations");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<InventoryBalanceRecord>(entity =>
        {
            entity.ToTable("inventory_balances");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.QuantityAvailable).ValueGeneratedOnAddOrUpdate();
            entity.Property(record => record.Currency).HasColumnType("character(3)");
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);

            // Mirrors fk_inv_balances_location_org, so a new location is inserted first.
            entity.HasOne<InventoryLocationRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.LocationId, record.FacilityId, record.OrganizationId })
                .HasPrincipalKey(location => new { location.Id, location.FacilityId, location.OrganizationId });

            // Mirror fk_inv_balances_consumable_org and fk_inv_balances_seed_lot_org, so an item
            // created together with its opening stock is inserted before the balance.
            entity.HasOne<ConsumableItemRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.ConsumableItemId, record.OrganizationId })
                .HasPrincipalKey(item => new { item.Id, item.OrganizationId })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SeedLotRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.SeedLotId, record.OrganizationId })
                .HasPrincipalKey(lot => new { lot.Id, lot.OrganizationId })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SystemAlertRecord>(entity =>
        {
            entity.ToTable("system_alerts");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Metadata).HasColumnType("jsonb");
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<ProductRecipeItemRecord>(entity =>
        {
            entity.ToTable("product_recipe_items");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);

            // Mirrors fk_recipe_items_product_org and uq_recipe_items_prod_variety,
            // so a new product is inserted before its items and replacing a blend
            // deletes the old rows before inserting the new ones.
            entity.HasOne<ProductRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.ProductId, record.OrganizationId })
                .HasPrincipalKey(product => new { product.Id, product.OrganizationId });
            entity.HasOne<CropRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.CropId, record.OrganizationId })
                .HasPrincipalKey(crop => new { crop.Id, crop.OrganizationId })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(record => new { record.ProductId, record.CropId }).IsUnique();
        });

        modelBuilder.Entity<ProductionPlanVersionRecord>(entity =>
        {
            entity.ToTable("production_plan_versions");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Summary).HasColumnType("jsonb");
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<BatchLossRecord>(entity =>
        {
            entity.ToTable("batch_losses");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.LoggedAt).HasDefaultValueSql("now()");
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<BatchCustomerAllocationRecord>(entity =>
        {
            entity.ToTable("batch_customer_allocations");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
            // So EF inserts the batch before its tray splits; the database FK is on (batch_id, organization_id).
            entity.HasOne<BatchRecord>()
                .WithMany()
                .HasForeignKey(record => record.BatchId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SurplusLotRecord>(entity =>
        {
            entity.ToTable("surplus_lots");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Quantity).HasPrecision(10, 2);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<StandingOrderRecord>(entity =>
        {
            entity.ToTable("customer_standing_orders");
            entity.HasKey(record => record.Id);
            entity.HasAlternateKey(record => new { record.Id, record.OrganizationId });
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<StandingOrderLineRecord>(entity =>
        {
            entity.ToTable("customer_standing_order_lines");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Quantity).HasPrecision(10, 2);
            entity.Property(record => record.UnitPrice).HasPrecision(12, 2);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
            entity.HasOne<StandingOrderRecord>()
                .WithMany()
                .HasForeignKey(record => new { record.StandingOrderId, record.OrganizationId })
                .HasPrincipalKey(order => new { order.Id, order.OrganizationId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            // The existing schema is snake_case throughout; translate every
            // property instead of annotating each column by hand.
            foreach (var property in entityType.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.Name));
            }

            // Server-side timestamp defaults keep inserts clean; the schema's
            // update trigger maintains updated_at on every write.
            var createdAt = entityType.FindProperty("CreatedAt");
            if (createdAt is not null)
            {
                createdAt.SetDefaultValueSql("now()");
                createdAt.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.OnAdd;
            }

            var updatedAt = entityType.FindProperty("UpdatedAt");
            if (updatedAt is not null)
            {
                updatedAt.SetDefaultValueSql("now()");
                updatedAt.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.OnAddOrUpdate;
            }
        }
    }

    private static string ToSnakeCase(string name) =>
        Regex.Replace(name, "(?<=[a-z0-9])[A-Z]", match => "_" + match.Value).ToLowerInvariant();
}
