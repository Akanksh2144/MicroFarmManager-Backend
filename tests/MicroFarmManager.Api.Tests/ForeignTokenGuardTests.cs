using MicroFarmManager.Infrastructure.Push;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class ForeignTokenGuardTests
{
    [Fact]
    public void NothingIsDeletedBeforeAnySend()
    {
        var guard = new ForeignTokenGuard(new ManualClock());

        Assert.Equal(0, Approvals(guard, 10));
    }

    [Fact]
    public void OneSendCannotLicenseDeletingManyTokens()
    {
        var guard = new ForeignTokenGuard(new ManualClock());
        guard.RecordSent();

        Assert.Equal(0, Approvals(guard, 50));
        Assert.Equal(50, guard.Mismatches);
        Assert.Equal(0, guard.Deleted);
    }

    [Fact]
    public void AStrayTokenAmongServedDevicesIsDeleted()
    {
        var guard = new ForeignTokenGuard(new ManualClock());
        Sends(guard, 30);

        Assert.True(guard.ApproveDeletion());
    }

    [Fact]
    public void DeletionsAreCappedPerHourAndResumeAfterIt()
    {
        var clock = new ManualClock();
        var guard = new ForeignTokenGuard(clock);
        Sends(guard, 1000);

        Assert.Equal(ForeignTokenGuard.MaxDeletionsPerHour, Approvals(guard, 20));
        Assert.Equal(0, Approvals(guard, 10));

        clock.Advance(TimeSpan.FromMinutes(61));

        Assert.True(guard.ApproveDeletion());
        Assert.Equal(21, guard.Deleted);
    }

    [Fact]
    public void InterleavedSendsKeepApprovingUntilTheCap()
    {
        var guard = new ForeignTokenGuard(new ManualClock());
        var approvals = new List<bool>();
        for (var i = 0; i < 30; i++)
        {
            Sends(guard, 3);
            approvals.Add(guard.ApproveDeletion());
        }

        Assert.All(approvals.Take(ForeignTokenGuard.MaxDeletionsPerHour), Assert.True);
        Assert.All(approvals.Skip(ForeignTokenGuard.MaxDeletionsPerHour), Assert.False);
    }

    private static void Sends(ForeignTokenGuard guard, int count)
    {
        for (var i = 0; i < count; i++)
        {
            guard.RecordSent();
        }
    }

    private static int Approvals(ForeignTokenGuard guard, int mismatches) =>
        Enumerable.Range(0, mismatches).Count(_ => guard.ApproveDeletion());

    internal sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 3, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
