using System.Security.Claims;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class OrgContextMiddlewareTests
{
    [Theory]
    [InlineData("GET", "/api/v1/me")]
    [InlineData("POST", "/api/v1/me/active-organization")]
    [InlineData("POST", "/api/v1/onboarding/organization")]
    [InlineData("GET", "/api/v1/onboarding")]
    [InlineData("POST", "/api/v1/onboarding/complete")]
    public async Task PreTenantRequestsPassWithoutFarmClaim(string method, string path)
    {
        var nextCalled = false;
        var middleware = new TenantResolutionMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(AuthenticatedContext(method, path), new AmbientTenantContext(), new AmbientCallerContext(), new FakeTenantMembershipLookup());

        Assert.True(nextCalled);
    }

    [Theory]
    [InlineData("GET", "/api/v1/organization")]
    [InlineData("PATCH", "/api/v1/organization")]
    [InlineData("DELETE", "/api/v1/me")]
    [InlineData("GET", "/api/v1/me/anything")]
    public async Task TenantRoutesStillRequireFarmClaim(string method, string path)
    {
        var nextCalled = false;
        var middleware = new TenantResolutionMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = AuthenticatedContext(method, path);

        await middleware.InvokeAsync(context, new AmbientTenantContext(), new AmbientCallerContext(), new FakeTenantMembershipLookup());

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task MissingFarmClaimFallsBackToActiveMembership()
    {
        var organizationId = Guid.NewGuid();
        var nextCalled = false;
        var middleware = new TenantResolutionMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var tenant = new AmbientTenantContext();

        await middleware.InvokeAsync(
            AuthenticatedContext("GET", "/api/v1/facilities"),
            tenant,
            new AmbientCallerContext(),
            new FakeTenantMembershipLookup(organizationId));

        Assert.True(nextCalled);
        Assert.True(tenant.HasFarm);
        Assert.Equal(organizationId, tenant.FarmId.Value);
    }

    [Fact]
    public async Task CallerContextIsPopulatedFromClaims()
    {
        var userId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var middleware = new TenantResolutionMiddleware(_ => Task.CompletedTask);
        var caller = new AmbientCallerContext();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("sub", userId.ToString()),
                    new Claim("membership_id", membershipId.ToString()),
                    new Claim("farm_id", Guid.NewGuid().ToString()),
                ],
                "test")),
            Request = { Method = "GET", Path = "/api/v1/facilities" },
        };

        await middleware.InvokeAsync(context, new AmbientTenantContext(), caller, new FakeTenantMembershipLookup());

        Assert.Equal(userId, caller.UserId);
        Assert.Equal(membershipId, caller.MembershipId);
    }

    [Fact]
    public async Task CallerContextIsNullForMissingClaims()
    {
        var middleware = new TenantResolutionMiddleware(_ => Task.CompletedTask);
        var caller = new AmbientCallerContext();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([], "test")),
            Request = { Method = "GET", Path = "/api/v1/me" },
        };

        await middleware.InvokeAsync(context, new AmbientTenantContext(), caller, new FakeTenantMembershipLookup());

        Assert.Null(caller.UserId);
        Assert.Null(caller.MembershipId);
    }

    private static DefaultHttpContext AuthenticatedContext(string method, string path) =>
        new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", Guid.NewGuid().ToString())],
                "test")),
            Request = { Method = method, Path = path },
        };

    private sealed class FakeTenantMembershipLookup(Guid? organizationId = null) : ITenantMembershipLookup
    {
        public Task<Guid?> FindActiveOrganizationIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(organizationId);
    }
}

public sealed class OrgAdminRoleTests
{
    [Theory]
    // JwtBearer may split a JSON array claim into one claim per element.
    [InlineData("owner", true)]
    [InlineData("manager", true)]
    [InlineData("grower", false)]
    [InlineData("viewer", false)]
    // ...or keep the raw JSON array as a single claim value.
    [InlineData("[\"owner\"]", true)]
    [InlineData("[\"manager\",\"grower\"]", true)]
    [InlineData("[\"grower\",\"viewer\"]", false)]
    [InlineData("[]", false)]
    [InlineData("not json", false)]
    public void HasOrgAdminRoleEvaluatesAppRolesClaim(string claimValue, bool expected)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("app_roles", claimValue)],
            "test"));

        Assert.Equal(expected, OrganizationEndpoints.HasOrgAdminRole(user));
    }

    [Fact]
    public void SplitClaimsAreCombined()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("app_roles", "grower"), new Claim("app_roles", "manager")],
            "test"));

        Assert.True(OrganizationEndpoints.HasOrgAdminRole(user));
    }

    [Fact]
    public void MissingAppRolesClaimIsNotAdmin()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([], "test"));

        Assert.False(OrganizationEndpoints.HasOrgAdminRole(user));
    }
}

public sealed class OrganizationSettingsValidatorTests
{
    [Fact]
    public void EmptyPatchIsValid()
    {
        var errors = OrganizationSettingsValidator.Validate(new UpdateOrganizationRequest());

        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyNameIsRejected(string name)
    {
        var errors = OrganizationSettingsValidator.Validate(new UpdateOrganizationRequest { Name = name });

        Assert.Contains("Name", errors);
    }

    [Theory]
    [InlineData("US")]
    [InlineData("USDD")]
    public void CurrencyMustBeThreeLetters(string currency)
    {
        var errors = OrganizationSettingsValidator.Validate(new UpdateOrganizationRequest { Currency = currency });

        Assert.Contains("Currency", errors);
    }

    [Theory]
    [InlineData("metric")]
    [InlineData(" Metric ")]
    [InlineData("IMPERIAL")]
    public void MeasurementSystemAcceptsKnownValuesCaseInsensitive(string measurementSystem)
    {
        var errors = OrganizationSettingsValidator.Validate(
            new UpdateOrganizationRequest { MeasurementSystem = measurementSystem });

        Assert.DoesNotContain("MeasurementSystem", errors);
    }

    [Fact]
    public void UnknownMeasurementSystemIsRejected()
    {
        var errors = OrganizationSettingsValidator.Validate(
            new UpdateOrganizationRequest { MeasurementSystem = "units" });

        Assert.Contains("MeasurementSystem", errors);
    }

    [Theory]
    [InlineData("Asia/Kolkata")]
    [InlineData("UTC")]
    public void ValidIanaTimezoneIsAccepted(string timezone)
    {
        var errors = OrganizationSettingsValidator.Validate(new UpdateOrganizationRequest { Timezone = timezone });

        Assert.DoesNotContain("Timezone", errors);
    }

    [Theory]
    [InlineData("Mars/Olympus_Mons")]
    [InlineData("   ")]
    public void InvalidTimezoneIsRejected(string timezone)
    {
        var errors = OrganizationSettingsValidator.Validate(new UpdateOrganizationRequest { Timezone = timezone });

        Assert.Contains("Timezone", errors);
    }
}
