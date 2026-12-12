using FluentAssertions;
using ShmsBackend.Api.Services.Payment;
using Xunit;

namespace ShmsBackend.Tests;

public class DailyJobPlanTests
{
    private static DateTime At(int hour, int day = 12) => new(2026, 12, day, hour, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Before_its_usual_hour_it_waits()
        => DailyJobPlan.IsDue(At(7), null, 8, 19).Should().BeFalse();

    [Fact]
    public void At_its_usual_hour_it_runs()
        => DailyJobPlan.IsDue(At(8), null, 8, 19).Should().BeTrue();

    [Fact]
    public void An_API_that_was_down_at_the_usual_hour_catches_up_later_the_same_day()
        => DailyJobPlan.IsDue(At(14), null, 8, 19).Should().BeTrue();

    [Fact]
    public void After_it_has_run_today_it_does_not_run_again()
        => DailyJobPlan.IsDue(At(14), At(8), 8, 19).Should().BeFalse();

    [Fact]
    public void It_runs_again_the_next_day()
        => DailyJobPlan.IsDue(At(8, 13), At(8, 12), 8, 19).Should().BeTrue();

    [Fact]
    public void A_late_night_restart_does_not_fire_it_it_waits_for_the_morning()
        => DailyJobPlan.IsDue(At(21), null, 8, 19).Should().BeFalse();
}
