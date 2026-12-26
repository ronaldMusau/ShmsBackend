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
        var t = await PaymentListTotals.ReadAsync(db.Payments);
        t.Should().Be(new PaymentListTotals(0, 0m, 0m, 0m, 0m));
    }

    [Fact]
    public async Task Totals_split_pending_and_overdue_by_due_date()
    {
        using var db = NewDb();
        db.Payments.AddRange(
            Row(PaymentTransactionStatus.Paid, 5000m, 0m, 20m),
            Row(PaymentTransactionStatus.Paid, 3m, 0m, null),                 // missing charge counts as 0
            Row(PaymentTransactionStatus.PartiallyPaid, 1m, 4999m, 10m),      // not yet due: pending; its charge was collected
            Row(PaymentTransactionStatus.Pending, 0m, 700m, 30m),             // not yet due: pending; charge not collected yet
            Row(PaymentTransactionStatus.Overdue, 0m, 6000m, 40m, -40),       // charge not collected yet
            Row(PaymentTransactionStatus.Overdue, 0m, 250m, null, -40),
            Row(PaymentTransactionStatus.PartiallyPaid, 4m, 6m, 2m, -1),      // past due, part-paid: overdue; its charge was collected
            Row(PaymentTransactionStatus.Pending, 0m, 10m, null, -1),         // past due, not marked yet: overdue
            Row(PaymentTransactionStatus.Overdue, 3m, 7m, 3m, -40));          // overdue and part-paid: its charge was collected
        await db.SaveChangesAsync();

        var t = await PaymentListTotals.ReadAsync(db.Payments);

        t.Count.Should().Be(9);
        t.Collected.Should().Be(5011m);          // 5,000 + 3 + 1 + 4 + 3
        t.Pending.Should().Be(5699m);            // 4,999 + 700 (not yet due)
        t.Overdue.Should().Be(6273m);            // 6,000 + 250 + 6 + 10 + 7
        t.ServiceCharge.Should().Be(35m);        // 20 + 0 + 10 + 2 + 3, never the uncollected 30 and 40
    }

    [Fact]
    public async Task A_filtered_query_totals_only_its_own_rows()
    {
        using var db = NewDb();
        db.Payments.AddRange(
            Row(PaymentTransactionStatus.Paid, 100m, 0m, 5m),
            Row(PaymentTransactionStatus.Paid, 900m, 0m, 5m));
        await db.SaveChangesAsync();

        var t = await PaymentListTotals.ReadAsync(db.Payments.Where(p => p.AmountPaid > 500m));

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

        var t = await PaymentListTotals.ReadAsync(db.Payments);

        t.Collected.Should().Be(50m);
    }
}
