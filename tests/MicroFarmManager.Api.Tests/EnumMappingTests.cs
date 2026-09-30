using MicroFarmManager.Infrastructure;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class EnumMappingTests
{
    [Fact]
    public void EveryEnumPropertyMapsToItsPostgresEnumType()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMicroFarmInfrastructure("Host=localhost;Database=unused;Username=unused;Password=unused");
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MicroFarmDbContext>();

        var expected = MicroFarmManager.Infrastructure.ServiceCollectionExtensions.EnumMappings.ToDictionary(m => m.ClrType, m => m.PgName);
        var enumProperties = db.Model.GetEntityTypes()
            .SelectMany(entity => entity.GetProperties())
            .Where(property => (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType).IsEnum)
            .ToList();

        Assert.NotEmpty(enumProperties);
        Assert.All(enumProperties, property =>
        {
            var enumType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            Assert.True(expected.TryGetValue(enumType, out var pgName), $"{enumType.Name} has no PostgreSQL enum mapping.");
            Assert.Equal(pgName, property.GetRelationalTypeMapping().StoreType);
        });
    }
}
