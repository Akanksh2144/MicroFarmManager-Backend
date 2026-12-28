using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class RequirePermissionFilterTests
{
    [Fact]
    public async Task HandlerRunsWhenPermissionHeld()
    {
        var filter = new RequirePermissionFilter("orders:edit");
        var (context, invocation) = CreateInvocation(new FakePermissionChecker("orders:edit"));
        var nextCalled = false;

        var result = await filter.InvokeAsync(invocation, _ =>
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        });

        Assert.True(nextCalled);
        Assert.IsAssignableFrom<IResult>(result);
    }

    [Fact]
    public async Task ForbiddenProblemWhenPermissionMissing()
    {
        var filter = new RequirePermissionFilter("orders:edit");
        var (context, invocation) = CreateInvocation(new FakePermissionChecker());
        var nextCalled = false;

        var result = await filter.InvokeAsync(invocation, _ =>
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        });

        Assert.False(nextCalled);
        var httpResult = Assert.IsAssignableFrom<IResult>(result);
        await httpResult.ExecuteAsync(context);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task AnyOfPassesWhenOnePermissionHeld()
    {
        var filter = new RequirePermissionFilter("inventory:consume", "production:batch_edit");
        var (_, invocation) = CreateInvocation(new FakePermissionChecker("production:batch_edit"));
        var nextCalled = false;

        await filter.InvokeAsync(invocation, _ =>
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        });

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task AllRequiredCodesAreForwardedToChecker()
    {
        var checker = new FakePermissionChecker();
        var filter = new RequirePermissionFilter("orders:edit", "orders:fulfill");
        var (_, invocation) = CreateInvocation(checker);

        await filter.InvokeAsync(invocation, _ => ValueTask.FromResult<object?>(Results.Ok()));

        Assert.Equal(new[] { "orders:edit", "orders:fulfill" }, checker.RequestedCodes);
    }

    [Fact]
    public async Task ActiveMemberFilterRejectsRemovedMember()
    {
        var filter = new RequireActiveMemberFilter();
        var (context, invocation) = CreateInvocation(new FakePermissionChecker { IsMember = false });
        var nextCalled = false;

        var result = await filter.InvokeAsync(invocation, _ =>
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        });

        Assert.False(nextCalled);
        await Assert.IsAssignableFrom<IResult>(result).ExecuteAsync(context);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task ActiveMemberFilterPassesActiveMember()
    {
        var filter = new RequireActiveMemberFilter();
        var (_, invocation) = CreateInvocation(new FakePermissionChecker());
        var nextCalled = false;

        await filter.InvokeAsync(invocation, _ =>
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        });

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task ModuleFilterRefusesABrandWithTheModuleOff()
    {
        var filter = new RequireModuleFilter(Modules.Farm);
        var (context, invocation) = CreateInvocation(new FakePermissionChecker());
        var nextCalled = false;

        var result = await filter.InvokeAsync(invocation, _ =>
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        });

        Assert.False(nextCalled);
        await Assert.IsAssignableFrom<IResult>(result).ExecuteAsync(context);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task ModuleFilterPassesABrandWithTheModuleOn()
    {
        var filter = new RequireModuleFilter(Modules.Farm);
        var (_, invocation) = CreateInvocation(new FakePermissionChecker { EnabledModules = [Modules.Farm] });
        var nextCalled = false;

        await filter.InvokeAsync(invocation, _ =>
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        });

        Assert.True(nextCalled);
    }

    private static (DefaultHttpContext Context, EndpointFilterInvocationContext Invocation) CreateInvocation(
        IPermissionChecker checker)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(checker)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        return (context, new DefaultEndpointFilterInvocationContext(context));
    }

    private sealed class FakePermissionChecker(params string[] granted) : IPermissionChecker
    {
        private readonly HashSet<string> _granted = new(granted, StringComparer.Ordinal);

        public IReadOnlyCollection<string> RequestedCodes { get; private set; } = [];

        public bool IsMember { get; init; } = true;

        public string[] EnabledModules { get; init; } = [];

        public Task<bool> IsModuleEnabledAsync(string moduleCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(EnabledModules.Contains(moduleCode));

        public Task<bool> IsActiveMemberAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(IsMember);

        public Task<bool> HasPermissionAsync(string permissionCode, CancellationToken cancellationToken = default)
        {
            RequestedCodes = [permissionCode];
            return Task.FromResult(_granted.Contains(permissionCode));
        }

        public Task<bool> HasAnyPermissionAsync(IReadOnlyCollection<string> permissionCodes, CancellationToken cancellationToken = default)
        {
            RequestedCodes = permissionCodes;
            return Task.FromResult(permissionCodes.Any(_granted.Contains));
        }

        public Task<bool> HasFacilityAccessAsync(Guid facilityId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<bool> HasRoleAsync(string roleCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }
}
