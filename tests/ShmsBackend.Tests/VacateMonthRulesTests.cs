using FluentAssertions;
using ShmsBackend.Api.Services.Payment;
using Xunit;

namespace ShmsBackend.Tests;

// Moving-out month rules (Ronald, 2 Jan 2027).
public class VacateMonthRulesTests
{
    private static readonly DateTime Jan2 = new(2027, 1, 2, 10, 0, 0);
    private static readonly DateTime Jan29 = new(2027, 1, 29, 10, 0, 0);

    [Fact]
    public void Before_the_deadline_the_first_month_is_this_month()
        => VacateMonthRules.FirstMonth(Jan2, 28).Should().Be(new DateTime(2027, 1, 1));

    [Fact]
    public void After_the_deadline_the_first_month_is_next_month()
        => VacateMonthRules.FirstMonth(Jan29, 28).Should().Be(new DateTime(2027, 2, 1));

    [Fact]
    public void Not_sitting_starts_at_the_first_month_and_offers_six()
        => VacateMonthRules.AllowedMonths(Jan2, 28, 0).Should().HaveCount(6)
            .And.StartWith(new DateTime(2027, 1, 1)).And.EndWith(new DateTime(2027, 6, 1));

    [Fact]
    public void Sitting_two_months_in_January_starts_in_March()
        // Ronald's example: in January, two deposit months cover February and March, so the earliest month is March.
        => VacateMonthRules.EarliestMonth(Jan2, 28, 2).Should().Be(new DateTime(2027, 3, 1));

    [Fact]
    public void Sitting_three_months_after_the_deadline_starts_in_May()
        // After the deadline the first month is February; three deposit months cover March, April and May.
        => VacateMonthRules.EarliestMonth(Jan29, 28, 3).Should().Be(new DateTime(2027, 5, 1));

    [Fact]
    public void Deposit_months_come_from_what_was_paid()
        => VacateMonthRules.DepositMonthsCovered(true, 20m, 10m, 1).Should().Be(2);

    [Fact]
    public void Not_sitting_covers_no_months()
        => VacateMonthRules.DepositMonthsCovered(false, 20m, 10m, 2).Should().Be(0);

    [Fact]
    public void Without_a_first_payment_the_flat_setting_is_used()
        => VacateMonthRules.DepositMonthsCovered(true, null, null, 3).Should().Be(3);

    [Theory]
    [InlineData(2027, 1, false)]
    [InlineData(2027, 2, true)]
    [InlineData(2027, 3, true)]
    [InlineData(2027, 4, false)]
    public void The_covered_months_end_with_the_moving_out_month(int y, int m, bool covered)
        => VacateMonthRules.IsDepositCovered(y, m, 2027, 3, 2).Should().Be(covered);
}
