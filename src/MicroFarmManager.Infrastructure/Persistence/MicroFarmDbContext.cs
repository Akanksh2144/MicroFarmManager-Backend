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

    public DbSet<CropVarietyRecord> CropVarieties => Set<CropVarietyRecord>();

    public DbSet<GrowingRecipeRecord> GrowingRecipes => Set<GrowingRecipeRecord>();

    public DbSet<CustomerRecord> Customers => Set<CustomerRecord>();

    public DbSet<SalesOrderRecord> SalesOrders => Set<SalesOrderRecord>();

    public DbSet<SalesOrderLineRecord> SalesOrderLines => Set<SalesOrderLineRecord>();

    public DbSet<BatchRecord> Batches => Set<BatchRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<OrganizationRecord>(entity =>
        {
            entity.ToTable("organizations");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Currency).HasColumnType("character(3)");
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
        });

        modelBuilder.Entity<CropVarietyRecord>(entity =>
        {
            entity.ToTable("crop_varieties");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<GrowingRecipeRecord>(entity =>
        {
            entity.ToTable("growing_recipes");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<CustomerRecord>(entity =>
        {
            entity.ToTable("customers");
            entity.HasKey(record => record.Id);
            entity.Property(record => record.Currency).HasColumnType("character(3)");
            entity.Property(record => record.DeliveryCountry).HasColumnType("character(2)");
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<SalesOrderRecord>(entity =>
        {
            entity.ToTable("sales_orders");
            entity.HasKey(record => record.Id);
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
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
        });

        modelBuilder.Entity<BatchRecord>(entity =>
        {
            entity.ToTable("batches");
            entity.HasKey(record => record.Id);
            entity.HasQueryFilter(record => record.OrganizationId == _tenant.FarmId.Value);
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
