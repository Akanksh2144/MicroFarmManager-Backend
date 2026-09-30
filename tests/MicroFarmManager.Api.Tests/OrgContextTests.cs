using System.Security.Claims;
using MicroFarmManager.Api.Endpoints;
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
    public async Task PreTenantRequestsPassWithoutFarmClaim(string method, string path)
    {
        var nextCalled = false;
        var middleware = new TenantResolutionMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(AuthenticatedContext(method, path), new AmbientTenantContext(), new CallerAccess(), new FakeMembershipDirectory());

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

        await middleware.InvokeAsync(context, new AmbientTenantContext(), new CallerAccess(), new FakeMembershipDirectory());

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task MissingFarmClaimFallsBackToActiveMembership()
    {
        var orgId = Guid.NewGuid();
        var nextCalled = false;
        var middleware = new TenantResolutionMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var tenant = new AmbientTenantContext();

        await middleware.InvokeAsync(
            AuthenticatedContext("GET", "/api/v1/organization"),
            tenant,
            new CallerAccess(),
            new FakeMembershipDirectory(orgId));

        Assert.True(nextCalled);
        Assert.Equal(orgId, tenant.FarmId.Value);
    }

    private static DefaultHttpContext AuthenticatedContext(string method, string path) =>
        new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", Guid.NewGuid().ToString())],
                "test")),
            Request = { Method = method, Path = path },
        };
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
