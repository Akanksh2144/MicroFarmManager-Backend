using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class MemberChangeGuardTests
{
    [Fact]
    public void ManagerCannotGrantOwnerRole()
    {
        var result = MemberChangeGuard.CheckRoleGrant(callerIsOwner: false, "owner");

        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(result));
    }

    [Theory]
    [InlineData(true, "owner")]
    [InlineData(false, "manager")]
    [InlineData(false, "grower")]
    public void AllowedRoleGrantsPass(bool callerIsOwner, string roleCode)
    {
        Assert.Null(MemberChangeGuard.CheckRoleGrant(callerIsOwner, roleCode));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ManagerCannotChangeOwner(bool removesAccess)
    {
        var target = new MemberTarget(HoldsOwnerRole: true, IsActiveOwner: true, OtherActiveOwners: 1);

        var result = MemberChangeGuard.CheckMemberChange(callerIsOwner: false, target, removesAccess);

        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(result));
    }

    [Fact]
    public void ManagerCannotReactivateSuspendedOwner()
    {
        var target = new MemberTarget(HoldsOwnerRole: true, IsActiveOwner: false, OtherActiveOwners: 1);

        var result = MemberChangeGuard.CheckMemberChange(callerIsOwner: false, target, removesAccess: false);

        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(result));
    }

    [Fact]
    public void LastActiveOwnerCannotLoseAccess()
    {
        var target = new MemberTarget(HoldsOwnerRole: true, IsActiveOwner: true, OtherActiveOwners: 0);

        var result = MemberChangeGuard.CheckMemberChange(callerIsOwner: true, target, removesAccess: true);

        Assert.Equal(StatusCodes.Status409Conflict, StatusOf(result));
    }

    [Fact]
    public void LastOwnerCanStillEditProfileFields()
    {
        var target = new MemberTarget(HoldsOwnerRole: true, IsActiveOwner: true, OtherActiveOwners: 0);

        Assert.Null(MemberChangeGuard.CheckMemberChange(callerIsOwner: true, target, removesAccess: false));
    }

    [Fact]
    public void OwnerCanRemoveOwnerWhenAnotherRemains()
    {
        var target = new MemberTarget(HoldsOwnerRole: true, IsActiveOwner: true, OtherActiveOwners: 1);

        Assert.Null(MemberChangeGuard.CheckMemberChange(callerIsOwner: true, target, removesAccess: true));
    }

    [Fact]
    public void ManagerCanRemoveNonOwner()
    {
        var target = new MemberTarget(HoldsOwnerRole: false, IsActiveOwner: false, OtherActiveOwners: 1);

        Assert.Null(MemberChangeGuard.CheckMemberChange(callerIsOwner: false, target, removesAccess: true));
    }

    private static int? StatusOf(IResult? result) =>
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;
}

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
