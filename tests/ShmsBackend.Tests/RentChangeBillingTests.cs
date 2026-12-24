using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities.Portal;
using Xunit;

namespace ShmsBackend.Tests;

/// <summary>
/// Reported 19 Dec 2026: a rent change effective December 2026 (KES 2 → 3) showed KES 3 for December only; January 2027
/// onwards stayed at KES 2, because those months had rows created before the change and nothing ever re-billed them.
/// Rule: months paid in full at the old rent stay paid; every month from the effective month not yet paid in full is
/// billed at the new rent, months paid ahead included.
/// </summary>
public class RentChangeBillingTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid HouseId = Guid.NewGuid();

    private static ShmsDbContext Db(string name)
        => new(new DbContextOptionsBuilder<ShmsDbContext>().UseInMemoryDatabase(name).Options);

    private static Payment Row(int year, int month, decimal amount, decimal paid,
        PaymentType type = PaymentType.Rent, decimal? deposit = null) => new()
    {
        Id = Guid.NewGuid(), TenantId = TenantId, HouseId = HouseId, FlatId = Guid.NewGuid(), TenancyCycle = 1,
        Year = year, Month = month, Amount = amount, AmountPaid = paid, Balance = amount - paid,
        RentAmount = deposit.HasValue ? amount - deposit.Value : amount, DepositAmount = deposit,
        PaymentType = type, IsInitialPayment = type == PaymentType.InitialPayment,
        PaymentStatus = paid >= amount ? PaymentTransactionStatus.Paid
            : paid > 0 ? PaymentTransactionStatus.PartiallyPaid : PaymentTransactionStatus.Pending,
        DueDate = new DateTime(year, month, 5)
    };

    private static ShmsDbContext SeedReportedCase(string name, decimal houseRent, bool applied)
    {
        var db = Db(name);
        db.Houses.Add(new House { Id = HouseId, HouseNumber = "T1", RentFee = houseRent, DepositFee = 2, FlatId = Guid.NewGuid() });
        db.PendingRentChanges.Add(new PendingRentChange
        {
            Id = Guid.NewGuid(), HouseId = HouseId, NewRentFee = 3, NewDepositFee = 3,
            EffectiveMonth = 12, EffectiveYear = 2026, AppliedAt = applied ? DateTime.UtcNow : null
        });
        db.Payments.AddRange(
            Row(2026, 11, 2, 0),   // before the change: never touched
            Row(2026, 12, 3, 3),   // the month the change took effect, paid at the new rent
            Row(2027, 1, 2, 2),    // paid ahead in full at the old rent: stays paid
            Row(2027, 2, 2, 1),    // part paid ahead: rest billed at the new rent
            Row(2027, 3, 2, 0));   // row made ahead, nothing paid: new rent
        db.SaveChanges();
        return db;
    }

    private static Payment Month(ShmsDbContext db, int year, int month)
        => db.Payments.Single(p => p.Year == year && p.Month == month);

    [Fact]
    public async Task Reported_case_unpaid_months_from_the_effective_month_get_the_new_rent()
    {
        using var db = SeedReportedCase(nameof(Reported_case_unpaid_months_from_the_effective_month_get_the_new_rent), 3, applied: true);

        var (rebilled, overpaid) = await RentChangeBilling.RebillAllAsync(db);
        await db.SaveChangesAsync();

        rebilled.Should().Be(2);
        overpaid.Should().BeEmpty();
        Month(db, 2026, 11).Amount.Should().Be(2, "months before the change keep the rent of their time");
        Month(db, 2026, 12).Amount.Should().Be(3);
        Month(db, 2027, 1).Amount.Should().Be(2, "a month paid in full at the old rent stays paid");
        Month(db, 2027, 1).PaymentStatus.Should().Be(PaymentTransactionStatus.Paid);

        var feb = Month(db, 2027, 2);
        feb.Amount.Should().Be(3);
        feb.RentAmount.Should().Be(3);
        feb.Balance.Should().Be(2);
        feb.PaymentStatus.Should().Be(PaymentTransactionStatus.PartiallyPaid);

        var mar = Month(db, 2027, 3);
        mar.Amount.Should().Be(3);
        mar.Balance.Should().Be(3);
        mar.PaymentStatus.Should().Be(PaymentTransactionStatus.Pending);
    }

    [Fact]
    public async Task Scheduled_but_not_yet_applied_change_already_rebills_months_paid_ahead()
    {
        // House still at the old rent; the change waits for December.
        using var db = SeedReportedCase(nameof(Scheduled_but_not_yet_applied_change_already_rebills_months_paid_ahead), 2, applied: false);

        await RentChangeBilling.RebillHouseAsync(db, HouseId, 2026, 12);
        await db.SaveChangesAsync();

        Month(db, 2026, 11).Amount.Should().Be(2);
        Month(db, 2027, 3).Amount.Should().Be(3);
    }

    [Fact]
    public async Task Running_twice_changes_nothing_the_second_time()
    {
        using var db = SeedReportedCase(nameof(Running_twice_changes_nothing_the_second_time), 3, applied: true);
        await RentChangeBilling.RebillAllAsync(db);
        await db.SaveChangesAsync();

        var (again, _) = await RentChangeBilling.RebillAllAsync(db);
        again.Should().Be(0);
    }

    [Fact]
    public async Task Cancelling_puts_unpaid_months_back_to_the_house_rent()
    {
        using var db = SeedReportedCase(nameof(Cancelling_puts_unpaid_months_back_to_the_house_rent), 2, applied: false);
        await RentChangeBilling.RebillHouseAsync(db, HouseId, 2026, 12);
        await db.SaveChangesAsync();
        Month(db, 2027, 3).Amount.Should().Be(3);

        db.PendingRentChanges.Remove(db.PendingRentChanges.Single());
        var (_, overpaid) = await RentChangeBilling.RebillHouseAsync(db, HouseId, 2026, 12);
        await db.SaveChangesAsync();

        overpaid.Should().BeEmpty();
        Month(db, 2027, 2).Amount.Should().Be(2);
        Month(db, 2027, 2).Balance.Should().Be(1);
        Month(db, 2027, 3).Amount.Should().Be(2);
    }

    [Fact]
    public async Task Later_change_wins_from_its_own_month()
    {
        using var db = SeedReportedCase(nameof(Later_change_wins_from_its_own_month), 3, applied: true);
        db.PendingRentChanges.Add(new PendingRentChange
        {
            Id = Guid.NewGuid(), HouseId = HouseId, NewRentFee = 5, NewDepositFee = 5, EffectiveMonth = 3, EffectiveYear = 2027
        });
        db.SaveChanges();

        await RentChangeBilling.RebillAllAsync(db);
        await db.SaveChangesAsync();

        Month(db, 2027, 2).Amount.Should().Be(3);
        Month(db, 2027, 3).Amount.Should().Be(5);
    }

    [Fact]
    public void Unpaid_initial_payment_gets_new_rent_and_deposit()
    {
        var row = Row(2027, 1, 4, 0, PaymentType.InitialPayment, deposit: 2);

        RentChangeBilling.Apply(row, rent: 3, deposit: 3).Should().Be(RentChangeBilling.Outcome.Rebilled);

        row.Amount.Should().Be(6);
        row.RentAmount.Should().Be(3);
        row.DepositAmount.Should().Be(3);
        row.Balance.Should().Be(6);
    }

    [Fact]
    public void Rent_cut_below_what_is_already_paid_closes_the_month_at_what_was_paid()
    {
        // Rent 3, 2.50 paid, cut to 2: what is paid is paid. Nothing owed, no cashback, no credit.
        var row = Row(2027, 2, 3, 2.5m);

        RentChangeBilling.Apply(row, rent: 2, deposit: 2).Should().Be(RentChangeBilling.Outcome.ClosedAtPaid);
        row.Amount.Should().Be(2.5m);
        row.AmountPaid.Should().Be(2.5m);
        row.Balance.Should().Be(0);
        row.PaymentStatus.Should().Be(PaymentTransactionStatus.Paid);
    }

    [Fact]
    public void Rent_cut_to_exactly_what_is_paid_marks_the_month_paid()
    {
        var row = Row(2027, 2, 3, 2);

        RentChangeBilling.Apply(row, rent: 2, deposit: 2).Should().Be(RentChangeBilling.Outcome.Rebilled);
        row.Balance.Should().Be(0);
        row.PaymentStatus.Should().Be(PaymentTransactionStatus.Paid);
    }

    [Fact]
    public void Other_charges_and_cancelled_rows_are_never_touched()
    {
        var charge = Row(2027, 2, 2, 0, PaymentType.ServiceCharge);
        var cancelled = Row(2027, 2, 2, 0);
        cancelled.PaymentStatus = PaymentTransactionStatus.Cancelled;

        RentChangeBilling.Apply(charge, 3, 3).Should().Be(RentChangeBilling.Outcome.Unchanged);
        RentChangeBilling.Apply(cancelled, 3, 3).Should().Be(RentChangeBilling.Outcome.Unchanged);
        charge.Amount.Should().Be(2);
        cancelled.Amount.Should().Be(2);
    }
}
