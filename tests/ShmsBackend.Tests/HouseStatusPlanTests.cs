using FluentAssertions;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Models.Entities.Portal;
using Xunit;

namespace ShmsBackend.Tests;

/// <summary>The house status follows the months due so far; paying ahead never changes it (18 Dec 2026, house BS5).</summary>
public class HouseStatusPlanTests
{
    private static readonly DateTime Now = new(2026, 12, 18, 18, 0, 0, DateTimeKind.Utc);
    private static HouseStatusPlan.DueRow Row(int y, int m, decimal paid, decimal balance, int dueDay = 5)
        => new(y, m, paid, balance, new DateTime(y, m, dueDay, 0, 0, 0, DateTimeKind.Utc));

    [Fact]
    public void A_part_payment_on_a_month_ahead_is_ahead()
        => HouseStatusPlan.IsAhead(2027, 9, Now).Should().BeTrue();

    [Fact]
    public void This_month_is_not_ahead()
        => HouseStatusPlan.IsAhead(2026, 12, Now).Should().BeFalse();

    [Fact]
    public void Every_due_month_paid_is_paid_even_with_a_part_paid_month_ahead()
        => HouseStatusPlan.For(new[] { Row(2026, 11, 2, 0), Row(2026, 12, 3, 0), Row(2027, 9, 1, 1) }, Now)
            .Should().Be(PaymentStatus.Paid);

    [Fact]
    public void Clearing_an_old_month_while_a_due_month_still_owes_is_not_paid()
        => HouseStatusPlan.For(new[] { Row(2026, 10, 2, 0), Row(2026, 11, 0, 2) }, Now)
            .Should().Be(PaymentStatus.Overdue);

    [Fact]
    public void This_month_part_paid_before_its_due_date_is_part_paid()
        => HouseStatusPlan.For(new[] { Row(2026, 11, 2, 0), Row(2026, 12, 1, 1, dueDay: 28) }, Now)
            .Should().Be(PaymentStatus.PartiallyPaid);

    [Fact]
    public void This_month_unpaid_before_its_due_date_is_not_paid()
        => HouseStatusPlan.For(new[] { Row(2026, 12, 0, 2, dueDay: 28) }, Now)
            .Should().Be(PaymentStatus.NotPaid);

    [Fact]
    public void A_due_month_past_its_due_date_with_a_balance_is_overdue()
        => HouseStatusPlan.For(new[] { Row(2026, 12, 1, 1, dueDay: 5) }, Now)
            .Should().Be(PaymentStatus.Overdue);
}
