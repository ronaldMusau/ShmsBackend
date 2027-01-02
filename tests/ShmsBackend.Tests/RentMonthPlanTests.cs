using FluentAssertions;
using ShmsBackend.Api.Services.Payment;
using Xunit;
using YM = ShmsBackend.Api.Services.Payment.RentMonthPlan.YearMonth;

namespace ShmsBackend.Tests;

public class RentMonthPlanTests
{
    private static readonly YM Dec26 = new(2026, 12);

    private static IReadOnlyList<YM> Plan(YM? lease, YM? firstRow, YM[] existing, YM? vacate = null, bool sit = false)
        => RentMonthPlan.MonthsToCreate(Dec26, lease, firstRow, existing, vacate, sit);

    [Fact]
    public void A_missed_month_in_the_middle_is_filled_in()
        // TEST-A: rows for September, October and December, none for November.
        => Plan(new YM(2026, 9), new YM(2026, 9), new[] { new YM(2026, 9), new YM(2026, 10), Dec26 })
            .Should().Equal(new YM(2026, 11));

    [Fact]
    public void The_current_month_is_still_created_as_before()
        => Plan(new YM(2026, 9), new YM(2026, 9), new[] { new YM(2026, 9), new YM(2026, 10), new YM(2026, 11) })
            .Should().Equal(Dec26);

    [Fact]
    public void Nothing_is_created_when_every_month_has_a_row()
        => Plan(new YM(2026, 11), new YM(2026, 11), new[] { new YM(2026, 11), Dec26 }).Should().BeEmpty();

    [Fact]
    public void Never_before_the_lease_starts()
        => Plan(new YM(2027, 1), new YM(2026, 10), new[] { new YM(2026, 10) }).Should().BeEmpty();

    [Fact]
    public void Never_before_the_first_row_on_the_current_house()
        => Plan(new YM(2026, 1), new YM(2026, 11), new[] { new YM(2026, 11) }).Should().Equal(Dec26);

    [Fact]
    public void With_no_row_on_the_current_house_only_this_month_is_considered()
        => Plan(new YM(2026, 1), null, Array.Empty<YM>()).Should().Equal(Dec26);

    [Fact]
    public void Never_more_than_twelve_months_back()
    {
        var p = Plan(null, new YM(2020, 1), Array.Empty<YM>());
        p.First().Should().Be(new YM(2025, 12));
        p.Should().HaveCount(13);
    }

    [Fact]
    public void Never_after_the_vacate_month()
        => Plan(new YM(2026, 9), new YM(2026, 9), new[] { new YM(2026, 9) }, vacate: new YM(2026, 10))
            .Should().Equal(new YM(2026, 10));

    [Fact]
    public void The_vacate_month_is_skipped_when_the_deposit_sits_in_for_it()
        => Plan(new YM(2026, 9), new YM(2026, 9), new[] { new YM(2026, 9) }, vacate: new YM(2026, 10), sit: true)
            .Should().BeEmpty();

    [Fact]
    public void Year_boundaries_are_handled()
        => RentMonthPlan.MonthsToCreate(new YM(2027, 2), null, new YM(2026, 11), new[] { new YM(2026, 11), new YM(2027, 1) }, null, false)
            .Should().Equal(new YM(2026, 12), new YM(2027, 2));

    [Fact]
    public void Two_deposit_months_skip_the_last_two_months()
        // Vacating Dec 2026 with 2 deposit months: Nov and Dec are the deposit's, only Oct is billed.
        => RentMonthPlan.MonthsToCreate(Dec26, new YM(2026, 9), new YM(2026, 9), new[] { new YM(2026, 9) }, new YM(2026, 12), 2)
            .Should().Equal(new YM(2026, 10));
}
