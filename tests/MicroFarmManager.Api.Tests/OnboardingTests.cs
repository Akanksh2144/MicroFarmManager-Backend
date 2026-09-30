using System.Security.Claims;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class OnboardingRequestValidatorTests
{
    [Fact]
    public void NullCurrencyAndMeasurementSystemReturnValidationErrors()
    {
        var request = ValidRequest() with
        {
            Currency = null,
            MeasurementSystem = null,
        };

        var errors = OnboardingRequestValidator.Validate(request);

        Assert.Contains(nameof(request.Currency), errors);
        Assert.Contains(nameof(request.MeasurementSystem), errors);
    }

    [Fact]
    public void MeasurementSystemIsCaseInsensitive()
    {
        var request = ValidRequest() with { MeasurementSystem = " Metric " };

        var errors = OnboardingRequestValidator.Validate(request);

        Assert.DoesNotContain(nameof(request.MeasurementSystem), errors);
    }

    [Fact]
    public void InvalidSlugIsRejected()
    {
        var request = ValidRequest() with { Slug = "Green Valley" };

        var errors = OnboardingRequestValidator.Validate(request);

        Assert.Contains(nameof(request.Slug), errors);
    }

    private static CreateOrganizationRequest ValidRequest() => new()
    {
        Name = "Green Valley Farm",
        Slug = "green-valley-farm",
        Timezone = "Asia/Kolkata",
        Currency = "INR",
        MeasurementSystem = "metric",
        Country = "IN",
    };
}

public sealed class TenantResolutionMiddlewareTests
{
    [Fact]
    public async Task AuthenticatedPreTenantPostCanReachOnboardingEndpoint()
    {
        var nextCalled = false;
        var middleware = new TenantResolutionMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = AuthenticatedContext("POST", "/api/v1/onboarding/organization");

        await middleware.InvokeAsync(context, new AmbientTenantContext(), new CallerAccess(), new FakeMembershipDirectory());

        Assert.True(nextCalled);
    }

    [Theory]
    [InlineData("GET", "/api/v1/onboarding/organization")]
    [InlineData("POST", "/api/v1/onboarding/anything-else")]
    [InlineData("GET", "/api/v1/facilities")]
    public async Task OtherApiRoutesStillRequireFarmClaim(string method, string path)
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
    public async Task ValidFarmClaimPopulatesTenantContext()
    {
        var farmId = Guid.NewGuid();
        var middleware = new TenantResolutionMiddleware(_ => Task.CompletedTask);
        var context = AuthenticatedContext("GET", "/api/v1/facilities", farmId);
        var tenant = new AmbientTenantContext();

        await middleware.InvokeAsync(context, tenant, new CallerAccess(), new FakeMembershipDirectory(null, farmId));

        Assert.True(tenant.HasFarm);
        Assert.Equal(farmId, tenant.FarmId.Value);
    }

    [Fact]
    public async Task FarmClaimWithoutActiveMembershipIsRejected()
    {
        var nextCalled = false;
        var middleware = new TenantResolutionMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = AuthenticatedContext("GET", "/api/v1/facilities", Guid.NewGuid());
        var tenant = new AmbientTenantContext();

        await middleware.InvokeAsync(context, tenant, new CallerAccess(), new FakeMembershipDirectory());

        Assert.False(nextCalled);
        Assert.False(tenant.HasFarm);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    private static DefaultHttpContext AuthenticatedContext(
        string method,
        string path,
        Guid? farmId = null)
    {
        var claims = new List<Claim> { new("sub", Guid.NewGuid().ToString()) };
        if (farmId is not null)
        {
            claims.Add(new Claim("farm_id", farmId.Value.ToString()));
        }

        return new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
            Request =
            {
                Method = method,
                Path = path,
            },
        };
    }
}
