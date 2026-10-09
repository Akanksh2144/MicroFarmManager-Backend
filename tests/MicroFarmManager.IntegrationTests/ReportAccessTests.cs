using System.Net;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>Who can read which report, for which facility and date range.</summary>
[Collection(ApiCollection.Name)]
public sealed class ReportAccessTests(ApiFactory factory)
{
    public static TheoryData<string> FilteredReports =>
    [
        "/api/v1/reports/yield",
        "/api/v1/reports/loss",
        "/api/v1/reports/economics",
    ];

    [IntegrationTheory]
    [MemberData(nameof(FilteredReports))]
    public async Task ABackwardsDateRangeIsRefused(string route)
    {
        var farm = await factory.SharedFarm;

        var problem = await farm.Client.SendExpectingAsync(HttpMethod.Get, $"{route}?from=2026-10-09&to=2026-10-01", null, HttpStatusCode.BadRequest);

        Assert.Contains("from", problem.GetProperty("errors").EnumerateObject().Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
    }

    [IntegrationTheory]
    [MemberData(nameof(FilteredReports))]
    public async Task AnotherFarmsFacilityReadsAsNotFound(string route)
    {
        var farm = await factory.CreateFarmAsync("reports-mine");
        var other = await factory.CreateFarmAsync("reports-theirs");

        await farm.Client.SendExpectingAsync(HttpMethod.Get, $"{route}?facilityId={other.RequireFacility()}", null, HttpStatusCode.BadRequest);
    }

    [IntegrationFact]
    public async Task MembersWithoutReportsCannotReadThem()
    {
        var farm = await factory.CreateFarmAsync("reports-packer");
        var packer = await MemberAsync(farm, new Dictionary<string, string> { ["pack"] = "edit" });

        foreach (var route in new[] { "/api/v1/reports/yield", "/api/v1/reports/loss", "/api/v1/reports/economics", "/api/v1/reports/inventory-usage", "/api/v1/reports/traceability" })
        {
            await packer.SendExpectingAsync(HttpMethod.Get, route, null, HttpStatusCode.Forbidden);
        }
    }

    [IntegrationFact]
    public async Task AMemberLimitedToOneSiteCannotReadAnothersReport()
    {
        var farm = await factory.CreateFarmAsync("reports-site");
        var second = await farm.Client.PostExpectingAsync("/api/v1/facilities", new
        {
            name = "Second site",
            code = $"S{Guid.NewGuid():N}"[..8].ToUpperInvariant(),
            country = "IN",
            timezone = "Asia/Kolkata",
        }, HttpStatusCode.Created);
        var analyst = await MemberAsync(farm, new Dictionary<string, string> { ["reports"] = "view" }, [farm.RequireFacility()]);

        await analyst.GetExpectingOkAsync($"/api/v1/reports/yield?facilityId={farm.RequireFacility()}");
        await analyst.GetExpectingOkAsync("/api/v1/reports/yield");
        await analyst.SendExpectingAsync(HttpMethod.Get, $"/api/v1/reports/yield?facilityId={second.Id()}", null, HttpStatusCode.Forbidden);
        await analyst.SendExpectingAsync(HttpMethod.Get, $"/api/v1/reports/economics?facilityId={second.Id()}", null, HttpStatusCode.Forbidden);
    }

    private async Task<HttpClient> MemberAsync(TestFarm farm, Dictionary<string, string> areas, Guid[]? facilityIds = null)
    {
        var email = $"member-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var invite = await farm.Client.PostExpectingAsync("/api/v1/organization/members", new
        {
            email,
            areas,
            allFacilities = facilityIds is null,
            facilityIds,
        }, HttpStatusCode.Created);
        var membershipId = invite.Id();

        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        using (var preTenant = factory.CreateClient(TestTokens.Issue(userId, email)))
        {
            await preTenant.PostExpectingAsync($"/api/v1/me/invitations/{membershipId}/accept", new { }, HttpStatusCode.OK);
        }

        return factory.CreateClient(TestTokens.Issue(userId, email, farm.OrganizationId, membershipId));
    }
}
