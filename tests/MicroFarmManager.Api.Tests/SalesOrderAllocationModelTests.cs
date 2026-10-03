using MicroFarmManager.Infrastructure.Persistence;
using MicroFarmManager.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class SalesOrderAllocationModelTests
{
    [Fact]
    public void AnAllocationAlwaysPointsAtALotThatCannotBeDeletedUnderIt()
    {
        var options = new DbContextOptionsBuilder<MicroFarmDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=unused")
            .Options;
        using var db = new MicroFarmDbContext(options, new AmbientTenantContext());

        var allocation = db.Model.FindEntityType(typeof(SalesOrderAllocationRecord))!;
        var stockId = allocation.FindProperty(nameof(SalesOrderAllocationRecord.PackagedStockId))!;
        var toStock = Assert.Single(allocation.GetForeignKeys(), fk => fk.PrincipalEntityType.ClrType == typeof(PackagedStockRecord));

        Assert.False(stockId.IsNullable);
        Assert.Equal(typeof(Guid), stockId.ClrType);
        Assert.True(toStock.IsRequired);
        Assert.Equal(DeleteBehavior.Restrict, toStock.DeleteBehavior);
    }
}
