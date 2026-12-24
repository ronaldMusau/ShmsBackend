using Microsoft.EntityFrameworkCore;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities.Portal;
using PaymentRecord = ShmsBackend.Data.Models.Entities.Portal.Payment;

namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// Keeps the months already billed in line with a house's rent changes (rule set 19 Dec 2026):
///  - a month already paid in full stays paid, even at the old rent (no top-up is owed);
///  - every month from a change's effective month that is not yet paid in full is billed at that change's rent
///    (and an unpaid initial payment at its rent and deposit), including months paid ahead, so a tenant paying in
///    advance sees the new rent before the month arrives.
/// Before this, a change only updated House.RentFee, so rows created earlier (months paid ahead, or created while
/// the change was waiting) kept the old rent for good.
/// The rent for a month is the latest change whose effective month is on or before it, applied or not. Months
/// before a house's first change are never touched: the rent they were billed at is the one that applied then.
/// </summary>
public static class RentChangeBilling
{
    public readonly record struct Change(int EffectiveYear, int EffectiveMonth, decimal Rent, decimal Deposit)
    {
        public int Index => EffectiveYear * 12 + (EffectiveMonth - 1);
    }

    public enum Outcome { Unchanged, Rebilled, SkippedPaid, SkippedOverpaid, ClosedAtPaid }

    private static int Index(int year, int month) => year * 12 + (month - 1);

    /// <summary>The change that sets the rent for a month, or null when none is effective by then.</summary>
    public static Change? ChangeFor(int year, int month, IReadOnlyCollection<Change> changes)
    {
        var ym = Index(year, month);
        Change? best = null;
        foreach (var c in changes)
            if (c.Index <= ym && (best == null || c.Index > best.Value.Index))
                best = c;
        return best;
    }

    /// <summary>
    /// Bills one row at the given rent (and deposit, for an initial payment) if it is not yet paid in full.
    /// A rent cut on a part-paid month where more than the new rent is already paid (Ronald, 24 Dec 2026): what is
    /// paid is paid. The month is closed at the amount paid, with nothing owed, no cashback and no credit. (An
    /// initial payment with that case is still left for review, as rent and deposit can't be split safely.)
    /// </summary>
    public static Outcome Apply(PaymentRecord row, decimal rent, decimal deposit)
    {
        if (row.IsDeleted || row.PaymentStatus == PaymentTransactionStatus.Cancelled) return Outcome.Unchanged;
        if (row.Balance <= 0) return Outcome.SkippedPaid;
        if (row.PaymentType != PaymentType.Rent && row.PaymentType != PaymentType.InitialPayment) return Outcome.Unchanged;

        var isInitial = row.PaymentType == PaymentType.InitialPayment;
        var newAmount = isInitial ? rent + deposit : rent;
        if (row.Amount == newAmount && row.RentAmount == rent && (!isInitial || row.DepositAmount == deposit))
            return Outcome.Unchanged;
        if (row.AmountPaid > newAmount)
        {
            if (isInitial) return Outcome.SkippedOverpaid;
            row.Amount = row.AmountPaid;       // closed at what was paid: no balance, no credit (paid minus due = 0)
            row.RentAmount = row.AmountPaid;
            row.Balance = 0;
            row.PaymentStatus = PaymentTransactionStatus.Paid;
            row.UpdatedAt = DateTime.UtcNow;
            return Outcome.ClosedAtPaid;
        }

        row.Amount = newAmount;
        row.RentAmount = rent;
        if (isInitial) row.DepositAmount = deposit;
        row.Balance = newAmount - row.AmountPaid;
        if (row.Balance <= 0)
            row.PaymentStatus = PaymentTransactionStatus.Paid;
        else if (row.AmountPaid > 0 && row.PaymentStatus == PaymentTransactionStatus.Pending)
            row.PaymentStatus = PaymentTransactionStatus.PartiallyPaid;
        row.UpdatedAt = DateTime.UtcNow;
        return Outcome.Rebilled;
    }

    /// <summary>
    /// Re-bills a house's rows from <paramref name="fromYear"/>/<paramref name="fromMonth"/> onwards. Each month gets the
    /// rent of the latest change effective by then; with none (only after a cancelled change), the house's own rent.
    /// Pass a from-month no earlier than the first change, or the house's own rent would be pushed onto older months.
    /// Does not save: the caller saves with its own work.
    /// </summary>
    public static async Task<(int Rebilled, List<PaymentRecord> Overpaid)> RebillHouseAsync(
        ShmsDbContext context, Guid houseId, int fromYear, int fromMonth)
    {
        var house = await context.Houses.FirstOrDefaultAsync(h => h.Id == houseId);
        if (house == null) return (0, new List<PaymentRecord>());

        var changes = await context.PendingRentChanges
            .Where(c => c.HouseId == houseId)
            .Select(c => new Change(c.EffectiveYear, c.EffectiveMonth, c.NewRentFee, c.NewDepositFee))
            .ToListAsync();
        // Changes already added in this unit of work but not saved yet (the approval adds then re-bills).
        changes.AddRange(context.ChangeTracker.Entries<PendingRentChange>()
            .Where(e => e.State == EntityState.Added && e.Entity.HouseId == houseId)
            .Select(e => new Change(e.Entity.EffectiveYear, e.Entity.EffectiveMonth, e.Entity.NewRentFee, e.Entity.NewDepositFee)));
        // ...and drop any removed in this unit of work (a cancel removes then re-bills).
        var removed = context.ChangeTracker.Entries<PendingRentChange>()
            .Where(e => e.State == EntityState.Deleted && e.Entity.HouseId == houseId)
            .Select(e => new Change(e.Entity.EffectiveYear, e.Entity.EffectiveMonth, e.Entity.NewRentFee, e.Entity.NewDepositFee))
            .ToList();
        foreach (var r in removed) changes.Remove(r);

        var fromIndex = Index(fromYear, fromMonth);
        var rows = await context.Payments
            .Where(p => p.HouseId == houseId && !p.IsDeleted && p.Balance > 0
                && (p.Year > fromYear || (p.Year == fromYear && p.Month >= fromMonth)))
            .ToListAsync();

        var rebilled = 0;
        var overpaid = new List<PaymentRecord>();
        foreach (var row in rows)
        {
            if (Index(row.Year, row.Month) < fromIndex) continue;
            var change = ChangeFor(row.Year, row.Month, changes);
            var rent = change?.Rent ?? house.RentFee;
            var deposit = change?.Deposit ?? house.DepositFee;
            switch (Apply(row, rent, deposit))
            {
                case Outcome.Rebilled: rebilled++; break;
                case Outcome.SkippedOverpaid: overpaid.Add(row); break;
            }
        }
        return (rebilled, overpaid);
    }

    /// <summary>Re-bills every house that has a rent change, each from its first change. Safe to repeat.</summary>
    public static async Task<(int Rebilled, List<PaymentRecord> Overpaid)> RebillAllAsync(ShmsDbContext context)
    {
        var firsts = await context.PendingRentChanges
            .GroupBy(c => c.HouseId)
            .Select(g => new { HouseId = g.Key, First = g.Min(c => c.EffectiveYear * 12 + c.EffectiveMonth - 1) })
            .ToListAsync();

        var total = 0;
        var overpaid = new List<PaymentRecord>();
        foreach (var f in firsts)
        {
            var (n, o) = await RebillHouseAsync(context, f.HouseId, f.First / 12, f.First % 12 + 1);
            total += n;
            overpaid.AddRange(o);
        }
        return (total, overpaid);
    }
}
