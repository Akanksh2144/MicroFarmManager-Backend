using MicroFarmManager.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace MicroFarmManager.Infrastructure.Persistence;

public sealed class MicroFarmDbContext : DbContext
{
    private readonly ITenantContext _tenant;

    public MicroFarmDbContext(DbContextOptions<MicroFarmDbContext> options, ITenantContext tenant)
        : base(options)
    {
        _tenant = tenant;
    }

    public DbSet<FarmRecord> Farms => Set<FarmRecord>();

    public DbSet<VarietyRecord> Varieties => Set<VarietyRecord>();

    public DbSet<RecipeVersionRecord> RecipeVersions => Set<RecipeVersionRecord>();

    public DbSet<CustomerRecord> Customers => Set<CustomerRecord>();

    public DbSet<OrderRecord> Orders => Set<OrderRecord>();

    public DbSet<OrderLineRecord> OrderLines => Set<OrderLineRecord>();

    public DbSet<BatchRecord> Batches => Set<BatchRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<FarmRecord>(entity =>
        {
            entity.ToTable("farms");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Name).HasMaxLength(200).IsRequired();
            entity.Property(record => record.TimeZoneId).HasMaxLength(100).IsRequired();
        });

        modelBuilder.Entity<VarietyRecord>(entity =>
        {
            entity.ToTable("varieties");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Name).HasMaxLength(200).IsRequired();
            entity.HasIndex(record => new { record.FarmId, record.Name }).IsUnique();
            entity.HasQueryFilter(record => record.FarmId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<RecipeVersionRecord>(entity =>
        {
            entity.ToTable("recipe_versions");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.SoakHours).HasPrecision(6, 2);
            entity.Property(record => record.ExpectedSaleableYieldGramsPerTray).HasPrecision(12, 3);
            entity.Property(record => record.SeedGramsPerTray).HasPrecision(12, 3);
            entity.HasIndex(record => new { record.FarmId, record.VarietyId, record.Version }).IsUnique();
            entity.HasQueryFilter(record => record.FarmId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<CustomerRecord>(entity =>
        {
            entity.ToTable("customers");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Name).HasMaxLength(200).IsRequired();
            entity.Property(record => record.Segment).HasMaxLength(40).IsRequired();
            entity.Property(record => record.Phone).HasMaxLength(40);
            entity.HasIndex(record => new { record.FarmId, record.Name });
            entity.HasQueryFilter(record => record.FarmId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<OrderRecord>(entity =>
        {
            entity.ToTable("orders");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Status).HasMaxLength(40).IsRequired();
            entity.HasIndex(record => new { record.FarmId, record.DeliveryDate });
            entity.HasQueryFilter(record => record.FarmId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<OrderLineRecord>(entity =>
        {
            entity.ToTable("order_lines");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.FulfillmentForm).HasMaxLength(40).IsRequired();
            entity.Property(record => record.QuantityGrams).HasPrecision(12, 3);
            entity.HasIndex(record => new { record.FarmId, record.OrderId });
            entity.HasQueryFilter(record => record.FarmId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<BatchRecord>(entity =>
        {
            entity.ToTable("batches");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Stage).HasMaxLength(40).IsRequired();
            entity.Property(record => record.HarvestedGrams).HasPrecision(12, 3);
            entity.Property(record => record.UnallocatedGrams).HasPrecision(12, 3);
            entity.HasIndex(record => new { record.FarmId, record.ExpectedHarvestDate });
            entity.HasQueryFilter(record => record.FarmId == _tenant.FarmId.Value);
        });
    }
}
