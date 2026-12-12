using FluentAssertions;
using ShmsBackend.Api.Services.Payment;
using Xunit;

namespace ShmsBackend.Tests;

public class MonthlyGenerationPlanTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 11, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_fresh_start_catches_up_straight_away()
        => MonthlyGenerationPlan.IsDue(Now, null, null).Should().BeTrue();

    [Fact]
    public void Missing_the_midnight_window_is_caught_up_later_in_the_day()
        => MonthlyGenerationPlan.IsDue(new DateTime(2026, 12, 1, 14, 30, 0, DateTimeKind.Utc), null, null).Should().BeTrue();

    [Fact]
    public void Once_the_month_has_succeeded_it_does_not_run_again()
        => MonthlyGenerationPlan.IsDue(Now, Now.AddDays(-5), Now.AddDays(-5)).Should().BeFalse();

    [Fact]
    public void A_new_month_is_due_even_though_last_month_succeeded()
        => MonthlyGenerationPlan.IsDue(new DateTime(2027, 1, 1, 0, 5, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc), null).Should().BeTrue();

    [Fact]
    public void The_same_month_number_in_another_year_is_not_treated_as_done()
        => MonthlyGenerationPlan.IsDue(new DateTime(2027, 12, 3, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc), null).Should().BeTrue();

    [Fact]
    public void A_failed_attempt_waits_before_trying_again()
        => MonthlyGenerationPlan.IsDue(Now, null, Now.AddMinutes(-5)).Should().BeFalse();

    [Fact]
    public void A_failed_attempt_is_retried_after_the_wait()
        => MonthlyGenerationPlan.IsDue(Now, null, Now.AddMinutes(-16)).Should().BeTrue();
}
