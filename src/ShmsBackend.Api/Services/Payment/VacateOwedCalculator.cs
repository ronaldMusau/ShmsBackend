using Microsoft.EntityFrameworkCore;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Enums;
using ShmsBackend.Data.Models.Entities.Portal;

namespace ShmsBackend.Api.Services.Payment;

// Vacate-aware "how much can this tenant still pay" logic. Depends only on the DbContext so RewardService can
// use it directly — RewardService can't take IPaymentService (PaymentService already depends on IRewardService).
// IPaymentService exposes the same methods by delegating here.
public class VacateOwedCalculator
{
    private readonly ShmsDbContext _context;

    public VacateOwedCalculator(ShmsDbContext context)
    {
        _context = context;
    }

    /// <summary>
    /// The rent and deposit for one month of a house, whatever has happened since:
    /// an unapplied change in force by that month gives its new price; otherwise, if a change has already applied
    /// from a LATER month, the month is before it and keeps that change's old price; otherwise the house's price.
    /// </summary>
    public async Task<(decimal Rent, decimal Deposit)> PriceForMonthAsync(House house, int month, int year)
    {
        var pending = await GetApplicableRentChangeAsync(house.Id, month, year);
        if (pending != null) return (pending.NewRentFee, pending.NewDepositFee);

        var laterApplied = await _context.PendingRentChanges
            .Where(pc => pc.HouseId == house.Id && pc.AppliedAt != null && pc.OldRentFee != null
                && (pc.EffectiveYear > year || (pc.EffectiveYear == year && pc.EffectiveMonth > month)))
            .OrderBy(pc => pc.EffectiveYear).ThenBy(pc => pc.EffectiveMonth)
            .FirstOrDefaultAsync();
        if (laterApplied != null) return (laterApplied.OldRentFee!.Value, laterApplied.OldDepositFee ?? house.DepositFee);

        return (house.RentFee, house.DepositFee);
    }

    // A moving-out notice that has been approved and isn't finished yet (2 Jan 2027: the notice is approved first,
    // before the inspection). ClosedAt marks a finished one; a cancelled one is never in force.
    public async Task<VacateRequest?> GetActiveApprovedVacateRequestAsync(Guid tenantId)
    {
        return await _context.VacateRequests
            .Where(v => v.TenantId == tenantId && v.NoticeApprovedAt != null && v.ClosedAt == null && !v.IsDeleted
                && v.Status != "Cancelled" && v.Status != "Closed")
            .OrderByDescending(v => v.CreatedAt)
            .FirstOrDefaultAsync();
    }

    // The unapplied rent change in force by the given month: the latest one effective on or before it.
    // GenerateMonthlyPaymentsAsync applies every due change to House.RentFee before billing a month, so the
    // rate it bills is this change's NewRentFee, or the current House.RentFee when there's none.
    public async Task<PendingRentChange?> GetApplicableRentChangeAsync(Guid houseId, int month, int year)
    {
        return await _context.PendingRentChanges
            .Where(pc => pc.HouseId == houseId && pc.AppliedAt == null
                && (pc.EffectiveYear < year || (pc.EffectiveYear == year && pc.EffectiveMonth <= month)))
            .OrderByDescending(pc => pc.EffectiveYear)
            .ThenByDescending(pc => pc.EffectiveMonth)
            .FirstOrDefaultAsync();
    }

    // Rent still owed up to and including the through-month, net of what's paid — the mirror of
    // PaymentService.GetForfeitableAdvanceAsync. Both parts stop at the through-month: a row after it is never
    // owed (it's forfeited at settlement), even once its due date has passed.
    //  - Overdue: existing rows whose due date has passed.
    //  - Remaining: existing rows not yet due, plus an estimate for each month from the current month through
    //    the through-month that has no row yet, billed the way GenerateMonthlyPaymentsAsync would bill it.
    // ignoreNotice: for the breakdown of a month the tenant is only looking at (a new notice or a change of month),
    // the current notice's deposit months must not be skipped (2 Jan 2027).
    public async Task<VacateOwedBreakdown> GetOwedThroughMonthAsync(
        Guid tenantId, Guid houseId, int tenancyCycle, int throughMonth, int throughYear, bool ignoreNotice = false)
    {
        var today = ShmsBackend.Api.Utilities.Eat.Today;   // due dates are Nairobi calendar dates

        var rowsThrough = _context.Payments.Where(p =>
            p.TenantId == tenantId
            && p.HouseId == houseId
            && p.TenancyCycle == tenancyCycle
            && !p.IsDeleted
            && p.PaymentStatus != PaymentTransactionStatus.Cancelled
            && p.PaymentStatus != PaymentTransactionStatus.Failed
            && (p.Year < throughYear || (p.Year == throughYear && p.Month <= throughMonth)));

        // Looking at another month (ignoreNotice): a row closed at what was paid because the current notice's
        // deposit covers its month owes its full rent again, as it will once that month is no longer covered
        // (VacateNoticeService.RestoreDepositMonthsAsync). Rows the deposit removed are estimated below.
        var mark = VacateNoticeService.DepositMonthMark;
        var overdue = ignoreNotice
            ? await rowsThrough.Where(p => p.DueDate < today)
                .SumAsync(p => (p.Description != null && p.Description.StartsWith(mark) && p.RentAmount != null && p.RentAmount > p.Amount ? p.RentAmount.Value : p.Amount) - p.AmountPaid > 0
                    ? (p.Description != null && p.Description.StartsWith(mark) && p.RentAmount != null && p.RentAmount > p.Amount ? p.RentAmount.Value : p.Amount) - p.AmountPaid : 0m)
            : await rowsThrough.Where(p => p.DueDate < today)
                .SumAsync(p => p.Amount - p.AmountPaid > 0 ? p.Amount - p.AmountPaid : 0m);

        var remaining = ignoreNotice
            ? await rowsThrough.Where(p => p.DueDate >= today)
                .SumAsync(p => (p.Description != null && p.Description.StartsWith(mark) && p.RentAmount != null && p.RentAmount > p.Amount ? p.RentAmount.Value : p.Amount) - p.AmountPaid > 0
                    ? (p.Description != null && p.Description.StartsWith(mark) && p.RentAmount != null && p.RentAmount > p.Amount ? p.RentAmount.Value : p.Amount) - p.AmountPaid : 0m)
            : await rowsThrough.Where(p => p.DueDate >= today)
                .SumAsync(p => p.Amount - p.AmountPaid > 0 ? p.Amount - p.AmountPaid : 0m);

        remaining += await EstimateUnbilledMonthsAsync(tenantId, houseId, tenancyCycle, throughMonth, throughYear, today, ignoreNotice);

        return new VacateOwedBreakdown { Overdue = overdue, Remaining = remaining, Total = overdue + remaining };
    }

    private async Task<decimal> EstimateUnbilledMonthsAsync(
        Guid tenantId, Guid houseId, int tenancyCycle, int throughMonth, int throughYear, DateTime today, bool ignoreNotice = false)
    {
        var house = await _context.Houses.AsNoTracking().FirstOrDefaultAsync(h => h.Id == houseId);
        if (house == null) return 0m;

        var tenant = await _context.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId);
        var vacate = ignoreNotice ? null : await GetActiveApprovedVacateRequestAsync(tenantId);
        // The months the deposit sits for (the last N up to the moving-out month) are never billed.
        var coveredMonths = vacate != null && vacate.SitDeposit ? Math.Max(1, vacate.DepositMonthsCovered) : 0;

        // Same "month already covered" check as GenerateMonthlyPaymentsAsync — any non-deleted row, initial included.
        var billedMonths = (await _context.Payments
            .Where(p => p.TenantId == tenantId && p.HouseId == houseId && p.TenancyCycle == tenancyCycle && !p.IsDeleted)
            .Select(p => new { p.Year, p.Month })
            .ToListAsync())
            .Select(p => (p.Year, p.Month))
            .ToHashSet();

        var estimate = 0m;
        var cursorMonth = today.Month;
        var cursorYear = today.Year;
        while (cursorYear < throughYear || (cursorYear == throughYear && cursorMonth <= throughMonth))
        {
            // GenerateMonthlyPaymentsAsync bills nothing before the lease start, nor the months the deposit sits for.
            var beforeLeaseStart = tenant?.LeaseStartMonth != null && tenant.LeaseStartYear != null
                && (cursorYear < tenant.LeaseStartYear.Value
                    || (cursorYear == tenant.LeaseStartYear.Value && cursorMonth < tenant.LeaseStartMonth.Value));

            var depositCovered = vacate != null
                && VacateMonthRules.IsDepositCovered(cursorYear, cursorMonth, vacate.VacateYear, vacate.VacateMonth, coveredMonths);
            if (!billedMonths.Contains((cursorYear, cursorMonth)) && !beforeLeaseStart && !depositCovered)
            {
                estimate += (await PriceForMonthAsync(house, cursorMonth, cursorYear)).Rent;
            }

            cursorMonth++;
            if (cursorMonth > 12) { cursorMonth = 1; cursorYear++; }
        }

        return estimate;
    }
}
