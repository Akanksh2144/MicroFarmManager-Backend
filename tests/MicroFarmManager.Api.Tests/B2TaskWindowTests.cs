using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class B2TaskWindowTests
{
    private static readonly DateOnly Today = new(2026, 9, 30);

    [Fact]
    public void Horizon_is_seven_days_after_the_target_date()
    {
        Assert.Equal(new DateOnly(2026, 10, 7), TaskDateWindow.Horizon(Today));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3, true)]
    [InlineData(7, true)]
    [InlineData(8, false)]
    public void Tasks_due_within_the_next_seven_days_are_included(int daysAhead, bool expected)
    {
        Assert.Equal(expected, TaskDateWindow.InWindow(Today.AddDays(daysAhead), Today, isOpen: false));
        Assert.Equal(expected, TaskDateWindow.InWindow(Today.AddDays(daysAhead), Today, isOpen: true));
    }

    [Fact]
    public void Past_tasks_are_included_only_while_open()
    {
        var lastWeek = Today.AddDays(-5);

        Assert.True(TaskDateWindow.InWindow(lastWeek, Today, isOpen: true));
        Assert.False(TaskDateWindow.InWindow(lastWeek, Today, isOpen: false));
    }

    [Fact]
    public void Date_type_is_relative_to_today()
    {
        Assert.Equal("overdue", TaskDateWindow.Classify(Today.AddDays(-1), Today));
        Assert.Equal("today", TaskDateWindow.Classify(Today, Today));
        Assert.Equal("upcoming", TaskDateWindow.Classify(Today.AddDays(6), Today));
    }
}
