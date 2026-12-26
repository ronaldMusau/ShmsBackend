using FluentAssertions;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Api.Utilities;
using ShmsBackend.Data.Models.Entities.Portal;
using Xunit;
using PaymentRecord = ShmsBackend.Data.Models.Entities.Portal.Payment;

namespace ShmsBackend.Tests;

/// <summary>A month is pending until its due date and overdue after it, part-paid or not (26 Dec 2026).</summary>
public class RowStatusTests
{
    private static PaymentRecord Row(decimal amount, decimal paid, DateTime due, PaymentTransactionStatus status) =>
        new() { Amount = amount, AmountPaid = paid, Balance = amount - paid, DueDate = due, PaymentStatus = status };

    [Fact]
    public void Overdue_month_part_paid_stays_overdue()
        => RowStatus.After(Row(10, 4, Eat.Today.AddDays(-40), PaymentTransactionStatus.Overdue))
            .Should().Be(PaymentTransactionStatus.Overdue);

    [Fact]
    public void Month_long_past_due_part_paid_becomes_overdue()
        => RowStatus.After(Row(10, 4, Eat.Today.AddDays(-20), PaymentTransactionStatus.Pending))
            .Should().Be(PaymentTransactionStatus.Overdue);

    [Fact]
    public void Part_paid_the_day_after_the_due_date_is_overdue()
        => RowStatus.After(Row(10, 4, Eat.Today.AddDays(-1), PaymentTransactionStatus.Pending))
            .Should().Be(PaymentTransactionStatus.Overdue);

    [Fact]
    public void Part_paid_on_the_due_date_is_part_paid()
        => RowStatus.After(Row(10, 4, Eat.Today, PaymentTransactionStatus.Pending))
            .Should().Be(PaymentTransactionStatus.PartiallyPaid);

    [Fact]
    public void Month_not_yet_due_part_paid_is_part_paid()
        => RowStatus.After(Row(10, 4, Eat.Today.AddDays(5), PaymentTransactionStatus.Pending))
            .Should().Be(PaymentTransactionStatus.PartiallyPaid);

    [Fact]
    public void Fully_paid_month_is_paid_even_if_it_was_overdue()
        => RowStatus.After(Row(10, 10, Eat.Today.AddDays(-40), PaymentTransactionStatus.Overdue))
            .Should().Be(PaymentTransactionStatus.Paid);

    [Fact]
    public void Shown_as_overdue_the_day_after_the_due_date()
        => RowStatus.Shown(PaymentTransactionStatus.PartiallyPaid, 6, Eat.Today.AddDays(-1)).Should().Be("Overdue");

    [Fact]
    public void Shown_as_pending_on_the_due_date()
        => RowStatus.Shown(PaymentTransactionStatus.Pending, 10, Eat.Today).Should().Be("Pending");

    [Fact]
    public void Paid_month_is_shown_paid()
        => RowStatus.Shown(PaymentTransactionStatus.Paid, 0, Eat.Today.AddDays(-30)).Should().Be("Paid");
}
