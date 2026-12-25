using FluentAssertions;
using ShmsBackend.Api.Helpers;
using Xunit;

namespace ShmsBackend.Tests;

public class FlatSettingsRulesTests
{
    [Fact]
    public void Values_left_out_are_not_checked()
        => FlatSettingsRules.Problem(null, null, null).Should().BeNull();

    [Fact]
    public void Values_in_range_pass()
        => FlatSettingsRules.Problem(5, 3, 15).Should().BeNull();

    [Theory]
    [InlineData(0)]
    [InlineData(29)]
    public void Rent_due_day_outside_1_to_28_is_refused(int day)
        => FlatSettingsRules.Problem(day, null, null).Should().Contain("Rent due day");

    [Theory]
    [InlineData(-1)]
    [InlineData(25)]
    public void Grace_period_outside_0_to_24_months_is_refused(int months)
        => FlatSettingsRules.Problem(null, months, null).Should().Contain("grace period");

    [Fact]
    public void Grace_period_of_0_means_none_and_is_allowed()
        => FlatSettingsRules.Problem(null, 0, null).Should().BeNull();

    [Theory]
    [InlineData(0)]
    [InlineData(150)]
    public void Vacate_day_outside_1_to_28_is_refused(int day)
        => FlatSettingsRules.Problem(null, null, day).Should().Contain("vacate notice");
}
