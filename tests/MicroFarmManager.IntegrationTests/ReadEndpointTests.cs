using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// Every read endpoint, called by a farm owner with no filters. These run the
/// endpoint's real SQL against the real schema, which is where column, enum
/// and view mismatches surface.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class ReadEndpointTests(ApiFactory factory)
{
    public static TheoryData<string> Routes =>
    [
        "/api/v1/me",
        "/api/v1/onboarding",
        "/api/v1/organization",
        "/api/v1/organization/modules",
        "/api/v1/organization/setup-list",
        "/api/v1/organization/members",
        "/api/v1/reference/enums",
        "/api/v1/facilities",
        "/api/v1/facilities/zones",
        "/api/v1/crops",
        "/api/v1/customers",
        "/api/v1/orders",
        "/api/v1/batches",
        "/api/v1/tasks",
        "/api/v1/tasks/seed-prep",
        "/api/v1/planning/live-preview",
        "/api/v1/inventory/items",
        "/api/v1/inventory/consumables",
        "/api/v1/inventory/seed-lots",
        "/api/v1/inventory/transactions",
        "/api/v1/harvest/logs",
        "/api/v1/harvest/allocations",
        "/api/v1/packaged-stock",
        "/api/v1/packaged-stock/skus",
        "/api/v1/products",
        "/api/v1/catalog/templates",
        "/api/v1/reports/yield",
        "/api/v1/reports/loss",
        "/api/v1/reports/economics",
        "/api/v1/reports/product-sales",
        "/api/v1/reports/capacity",
        "/api/v1/reports/traceability",
        "/api/v1/notifications",
    ];

    [IntegrationTheory]
    [MemberData(nameof(Routes))]
    public async Task OwnerCanReadEndpoint(string route)
    {
        var farm = await factory.SharedFarm;

        using var response = await farm.Client.GetAsync(route);

        await response.AssertStatusAsync(HttpStatusCode.OK);
    }
}
