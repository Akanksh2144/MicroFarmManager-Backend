using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Realtime;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class FacilityGrantTests
{
    private static readonly Guid North = Guid.NewGuid();
    private static readonly Guid South = Guid.NewGuid();
    private static readonly Guid Closed = Guid.NewGuid();

    private static readonly HashSet<Guid> Active = [North, South];

    private static readonly FacilityAccessScope NorthOnly = new(false, [North]);

    [Fact]
    public void All_facilities_caller_can_grant_all_facilities()
    {
        var decision = TeamAuthorization.EvaluateFacilityGrant(FacilityAccessScope.Everything, true, null, Active);

        Assert.Null(decision.Violation);
        Assert.True(decision.AllFacilities);
        Assert.Empty(decision.FacilityIds);
    }

    [Fact]
    public void Limited_caller_cannot_grant_all_facilities()
    {
        var decision = TeamAuthorization.EvaluateFacilityGrant(NorthOnly, true, null, Active);

        Assert.Equal(StatusCodes.Status403Forbidden, decision.Violation?.StatusCode);
    }

    [Fact]
    public void Limited_caller_can_grant_own_facilities()
    {
        var decision = TeamAuthorization.EvaluateFacilityGrant(NorthOnly, false, [North, North], Active);

        Assert.Null(decision.Violation);
        Assert.False(decision.AllFacilities);
        Assert.Equal([North], decision.FacilityIds);
    }

    [Fact]
    public void Limited_caller_cannot_grant_facilities_outside_own_scope()
    {
        var decision = TeamAuthorization.EvaluateFacilityGrant(NorthOnly, false, [North, South], Active);

        Assert.Equal(StatusCodes.Status403Forbidden, decision.Violation?.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Specific_access_needs_at_least_one_facility(bool passEmptyGuid)
    {
        Guid[]? ids = passEmptyGuid ? [Guid.Empty] : null;
        var decision = TeamAuthorization.EvaluateFacilityGrant(FacilityAccessScope.Everything, false, ids, Active);

        Assert.Equal(StatusCodes.Status400BadRequest, decision.Violation?.StatusCode);
        Assert.Equal("FacilityIds", decision.Violation?.Field);
    }

    [Fact]
    public void Inactive_or_foreign_facilities_are_rejected()
    {
        var decision = TeamAuthorization.EvaluateFacilityGrant(FacilityAccessScope.Everything, false, [North, Closed], Active);

        Assert.Equal(StatusCodes.Status400BadRequest, decision.Violation?.StatusCode);
    }

    [Fact]
    public void Limited_caller_cannot_change_member_with_broader_access()
    {
        var allTarget = TeamAuthorization.EvaluateFacilityGrant(NorthOnly, false, [North], Active, FacilityAccessScope.Everything);
        var otherTarget = TeamAuthorization.EvaluateFacilityGrant(NorthOnly, false, [North], Active, new FacilityAccessScope(false, [North, South]));

        Assert.Equal(StatusCodes.Status403Forbidden, allTarget.Violation?.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, otherTarget.Violation?.StatusCode);
    }

    [Fact]
    public void Limited_caller_can_change_member_within_own_scope()
    {
        var decision = TeamAuthorization.EvaluateFacilityGrant(NorthOnly, false, [North], Active, new FacilityAccessScope(false, [North]));

        Assert.Null(decision.Violation);
    }

    [Fact]
    public void All_facilities_caller_can_narrow_any_member()
    {
        var decision = TeamAuthorization.EvaluateFacilityGrant(FacilityAccessScope.Everything, false, [South], Active, FacilityAccessScope.Everything);

        Assert.Null(decision.Violation);
        Assert.Equal([South], decision.FacilityIds);
    }

    [Fact]
    public void Limited_caller_cannot_reach_members_outside_own_facilities()
    {
        Assert.Equal(StatusCodes.Status403Forbidden, TeamAuthorization.EvaluateFacilityReach(NorthOnly, FacilityAccessScope.Everything)?.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, TeamAuthorization.EvaluateFacilityReach(NorthOnly, new(false, [South]))?.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, TeamAuthorization.EvaluateFacilityReach(NorthOnly, new(false, [North, South]))?.StatusCode);
    }

    [Fact]
    public void Members_within_reach_can_be_managed()
    {
        Assert.Null(TeamAuthorization.EvaluateFacilityReach(NorthOnly, new(false, [North])));
        Assert.Null(TeamAuthorization.EvaluateFacilityReach(FacilityAccessScope.Everything, FacilityAccessScope.Everything));
        Assert.Null(TeamAuthorization.EvaluateFacilityReach(FacilityAccessScope.Everything, new(false, [South])));
    }

    [Fact]
    public void Realtime_event_facility_is_read_from_object_and_json_payloads()
    {
        var fromObject = new RealtimeEvent(Guid.NewGuid(), "alert.created", new { facilityId = North }, DateTimeOffset.UtcNow);
        var fromJson = new RealtimeEvent(
            Guid.NewGuid(),
            "alert.created",
            JsonSerializer.SerializeToElement(new { facilityId = South.ToString() }),
            DateTimeOffset.UtcNow);
        var orgWide = new RealtimeEvent(Guid.NewGuid(), "batch.updated", new { batchId = Guid.NewGuid(), facilityId = (Guid?)null }, DateTimeOffset.UtcNow);

        Assert.Equal(North, RealtimeEventFacility.Of(fromObject));
        Assert.Equal(South, RealtimeEventFacility.Of(fromJson));
        Assert.Null(RealtimeEventFacility.Of(orgWide));
    }
}
