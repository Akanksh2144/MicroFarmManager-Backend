using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class OrderStatusPermissionTests
{
    [Theory]
    [InlineData(SalesOrderStatus.InPreparation, "orders:fulfill")]
    [InlineData(SalesOrderStatus.Packed, "orders:fulfill")]
    [InlineData(SalesOrderStatus.OutForDelivery, "orders:fulfill")]
    [InlineData(SalesOrderStatus.Delivered, "orders:fulfill")]
    [InlineData(SalesOrderStatus.Draft, "orders:edit")]
    [InlineData(SalesOrderStatus.Confirmed, "orders:edit")]
    [InlineData(SalesOrderStatus.Cancelled, "orders:edit")]
    public void TargetStatusSelectsPermission(SalesOrderStatus target, string expected)
    {
        Assert.Equal(expected, OrderEndpoints.RequiredPermissionForStatus(target));
    }
}
