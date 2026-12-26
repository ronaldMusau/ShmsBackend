using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities.Portal;
using PaymentRecord = ShmsBackend.Data.Models.Entities.Portal.Payment;
using Xunit;

namespace ShmsBackend.Tests;

public class PaymentListTotalsTests
{
    private static ShmsDbContext NewDb()
        => new(new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static PaymentRecord Row(PaymentTransactionStatus status, decimal amountPaid, decimal balance, decimal? serviceCharge, int dueInDays = 10)
        => new()
        {
            Id = Guid.NewGuid(),
            PaymentStatus = status,
            AmountPaid = amountPaid,
            Balance = balance,
            ServiceChargeAmount = serviceCharge,
            DueDate = ShmsBackend.Api.Utilities.Eat.Today.AddDays(dueInDays)
        };

    [Fact]
    public async Task No_rows_gives_all_zeros()
    {
        using var db = NewDb();
        var t = await PaymentListTotals.ReadAsync(db.Payments, db.PaymentCheckoutAttempts);
        t.Should().Be(new PaymentListTotals(0, 0m, 0m, 0m, 0m));
    }

    private static PaymentCheckoutAttempt Prompt(PaymentRecord row, string status, decimal? charge)
        => new() { Id = Guid.NewGuid(), PaymentId = row.Id, CheckoutRequestId = Guid.NewGuid().ToString(), AttemptStatus = status, ServiceChargeAmount = charge };

    [Fact]
    public async Task Totals_split_pending_and_overdue_by_due_date()
    {
        using var db = NewDb();
        var paid = Row(PaymentTransactionStatus.Paid, 5000m, 0m, 20m);
        var paidSmall = Row(PaymentTransactionStatus.Paid, 3m, 0m, null);
        var partNotDue = Row(PaymentTransactionStatus.PartiallyPaid, 1m, 4999m, 10m);      // not yet due: pending
        var pending = Row(PaymentTransactionStatus.Pending, 0m, 700m, 30m);                 // not yet due: pending
        var overdue = Row(PaymentTransactionStatus.Overdue, 0m, 6000m, 40m, -40);
        var overdueSmall = Row(PaymentTransactionStatus.Overdue, 0m, 250m, null, -40);
        var partPastDue = Row(PaymentTransactionStatus.PartiallyPaid, 4m, 6m, 2m, -1);      // past due, part-paid: overdue
        var pendingPastDue = Row(PaymentTransactionStatus.Pending, 0m, 10m, null, -1);      // past due, not marked yet: overdue
        var overduePart = Row(PaymentTransactionStatus.Overdue, 3m, 7m, 3m, -40);           // overdue and part-paid
        db.Payments.AddRange(paid, paidSmall, partNotDue, pending, overdue, overdueSmall, partPastDue, pendingPastDue, overduePart);
        db.PaymentCheckoutAttempts.AddRange(
            Prompt(paid, "Success", 20m),
            Prompt(partNotDue, "Success", 10m),
            Prompt(partPastDue, "Success", 2m), Prompt(partPastDue, "Success", 2m),   // paid in two prompts: two charges
            Prompt(overduePart, "Success", null),                                     // older prompt with no charge kept: the row's 3
            Prompt(pending, "Failed", 30m),                                           // failed prompt collected nothing
            Prompt(overdue, "Cancelled", 40m));
        await db.SaveChangesAsync();

        var t = await PaymentListTotals.ReadAsync(db.Payments, db.PaymentCheckoutAttempts);

        t.Count.Should().Be(9);
        t.Collected.Should().Be(5011m);          // 5,000 + 3 + 1 + 4 + 3
        t.Pending.Should().Be(5699m);            // 4,999 + 700 (not yet due)
        t.Overdue.Should().Be(6273m);            // 6,000 + 250 + 6 + 10 + 7
        t.ServiceCharge.Should().Be(37m);        // 20 + 10 + 2 + 2 + 3: one charge per successful prompt
    }

    [Fact]
    public async Task Older_row_with_a_receipt_and_no_prompt_counts_its_stored_charge()
    {
        using var db = NewDb();
        var old = Row(PaymentTransactionStatus.Paid, 10m, 0m, 3m);
        old.MpesaReceiptNumber = "OLD123";
        db.Payments.Add(old);
        await db.SaveChangesAsync();

        var t = await PaymentListTotals.ReadAsync(db.Payments, db.PaymentCheckoutAttempts);

        t.ServiceCharge.Should().Be(3m);
    }

    [Fact]
    public async Task A_filtered_query_totals_only_its_own_rows()
    {
        using var db = NewDb();
        db.Payments.AddRange(
            Row(PaymentTransactionStatus.Paid, 100m, 0m, 5m),
            Row(PaymentTransactionStatus.Paid, 900m, 0m, 5m));
        await db.SaveChangesAsync();

        var t = await PaymentListTotals.ReadAsync(db.Payments.Where(p => p.AmountPaid > 500m), db.PaymentCheckoutAttempts);

        t.Count.Should().Be(1);
        t.Collected.Should().Be(900m);
    }

    [Fact]
    public async Task Collected_counts_part_payments_on_overdue_rows_but_never_failed_or_cancelled()
    {
        using var db = NewDb();
        db.Payments.AddRange(
            Row(PaymentTransactionStatus.Overdue, 50m, 200m, null),
            Row(PaymentTransactionStatus.Failed, 70m, 0m, null),
            Row(PaymentTransactionStatus.Cancelled, 80m, 0m, null));
        await db.SaveChangesAsync();

        var t = await PaymentListTotals.ReadAsync(db.Payments, db.PaymentCheckoutAttempts);

        t.Collected.Should().Be(50m);
    }
}
