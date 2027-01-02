using Microsoft.EntityFrameworkCore;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Enums;
using ShmsBackend.Data.Models.Entities.Portal;

namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// The moving-out notice stage (rebuild, Ronald, 2 Jan 2027): the months a tenant may pick, the forfeit
/// breakdown shown before a notice or a month change is sent, the deposit's months on a sitting tenant's rent rows,
/// and an incoming tenant who hasn't paid yet when the outgoing tenant's month changes.
/// </summary>
public class VacateNoticeService
{
    // Marks a rent row that was closed because the deposit covers its month, so it can be put back if the
    // moving-out month changes or the notice is cancelled.
    public const string DepositMonthMark = "[Covered by the deposit] ";

    private readonly ShmsDbContext _context;
    private readonly IPaymentService _paymentService;
    private readonly VacateOwedCalculator _owed;

    public VacateNoticeService(ShmsDbContext context, IPaymentService paymentService, VacateOwedCalculator owed)
    {
        _context = context;
        _paymentService = paymentService;
        _owed = owed;
    }

    /// <summary>The deposit months a sitting tenant actually paid (0 when the flat has the tenant pay to the last month).</summary>
    public async Task<int> DepositMonthsForAsync(Tenant tenant, Flat flat)
    {
        if (!flat.SitDeposit || flat.DepositMonths <= 0) return 0;
        if (tenant.DepositAlreadySitting == false) return 0;
        var initial = await _context.Payments.AsNoTracking()
            .Where(p => p.TenantId == tenant.Id && p.IsInitialPayment && p.TenancyCycle == tenant.TenancyCycle && !p.IsDeleted)
            .Select(p => new { p.DepositAmount, p.RentAmount })
            .FirstOrDefaultAsync();
        return VacateMonthRules.DepositMonthsCovered(true, initial?.DepositAmount, initial?.RentAmount, flat.DepositMonths);
    }

    public static string MonthLabel(int year, int month)
        => new DateTime(year, month, 1).ToString("MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// What a moving-out month means for this tenant, shown (and confirmed) before the notice or a change is sent:
    /// the months the deposit covers, rent still to pay, and the money paid ahead that will be forfeited once the
    /// arrears and damages are settled.
    /// </summary>
    public async Task<VacateBreakdown> BreakdownAsync(Tenant tenant, House house, int vacateMonth, int vacateYear, int depositMonthsCovered)
    {
        var lastBilledIndex = vacateYear * 12 + vacateMonth - depositMonthsCovered;
        var lastBilledYear = (lastBilledIndex - 1) / 12;
        var lastBilledMonth = (lastBilledIndex - 1) % 12 + 1;

        var covered = new List<string>();
        for (var i = lastBilledIndex + 1; i <= vacateYear * 12 + vacateMonth; i++)
            covered.Add(MonthLabel((i - 1) / 12, (i - 1) % 12 + 1));

        // Only the rent part of the first payment can be paid ahead; its deposit part never is.
        var rows = (await _context.Payments.AsNoTracking()
            .Where(p => p.TenantId == tenant.Id && p.HouseId == house.Id && p.TenancyCycle == tenant.TenancyCycle
                && !p.IsDeleted && p.AmountPaid > 0)
            .Select(p => new { p.Year, p.Month, p.AmountPaid, p.IsInitialPayment, p.DepositAmount })
            .ToListAsync())
            .Select(p => new { p.Year, p.Month, p.IsInitialPayment,
                AmountPaid = p.IsInitialPayment ? Math.Max(0m, p.AmountPaid - (p.DepositAmount ?? 0m)) : p.AmountPaid })
            .Where(p => p.AmountPaid > 0)
            .ToList();
        var forfeitMonths = rows
            .Where(r => r.Year * 12 + r.Month > lastBilledIndex)
            .OrderBy(r => r.Year).ThenBy(r => r.Month)
            .Select(r => new VacateBreakdownMonth(MonthLabel(r.Year, r.Month), r.AmountPaid,
                r.Year * 12 + r.Month > vacateYear * 12 + vacateMonth ? "after your moving-out month"
                : r.IsInitialPayment ? "rent in your first payment, for a month your deposit covers" : "a month your deposit covers"))
            .ToList();

        var forfeit = await _paymentService.GetForfeitableAdvanceAsync(
            tenant.Id, house.Id, tenant.TenancyCycle, vacateMonth, vacateYear, depositMonthsCovered);

        // Rent still to pay up to the last month before the deposit's months (or the moving-out month).
        decimal stillToPay = 0m;
        var now = ShmsBackend.Api.Utilities.Eat.Now;
        if (lastBilledIndex >= now.Year * 12 + now.Month)
            stillToPay = (await _owed.GetOwedThroughMonthAsync(tenant.Id, house.Id, tenant.TenancyCycle, lastBilledMonth, lastBilledYear, ignoreNotice: true)).Total;
        else
            stillToPay = (await _owed.GetOwedThroughMonthAsync(tenant.Id, house.Id, tenant.TenancyCycle, lastBilledMonth, lastBilledYear, ignoreNotice: true)).Overdue;

        return new VacateBreakdown
        {
            VacateMonth = vacateMonth,
            VacateYear = vacateYear,
            VacateLabel = MonthLabel(vacateYear, vacateMonth),
            DepositMonthsCovered = depositMonthsCovered,
            DepositCoversMonths = covered,
            PayThroughLabel = depositMonthsCovered > 0 ? MonthLabel(lastBilledYear, lastBilledMonth) : MonthLabel(vacateYear, vacateMonth),
            RentStillToPay = stillToPay,
            ForfeitAmount = forfeit,
            ForfeitMonths = forfeitMonths
        };
    }

    /// <summary>
    /// Puts the deposit's months on a sitting tenant's rent rows once a notice (or a month change) is approved:
    /// an unpaid row in those months is removed (the deposit pays it), a part-paid one is closed at what was paid
    /// (that money counts as paid ahead). Rows closed this way for an earlier month are put back first.
    /// Saves nothing; the caller saves.
    /// </summary>
    public async Task ApplyDepositMonthsAsync(VacateRequest request)
    {
        await RestoreDepositMonthsAsync(request);
        if (!request.SitDeposit || request.DepositMonthsCovered <= 0) return;

        var rows = await _context.Payments
            .Where(p => p.TenantId == request.TenantId && p.HouseId == request.HouseId && p.TenancyCycle == request.TenancyCycle
                && !p.IsDeleted && !p.IsInitialPayment && p.Balance > 0)
            .ToListAsync();
        foreach (var row in rows.Where(r => VacateMonthRules.IsDepositCovered(r.Year, r.Month, request.VacateYear, request.VacateMonth, request.DepositMonthsCovered)))
        {
            row.Description = DepositMonthMark + (row.Description ?? string.Empty);
            row.UpdatedAt = DateTime.UtcNow;
            if (row.AmountPaid <= 0)
            {
                row.IsDeleted = true;
                row.DeletedAt = DateTime.UtcNow;
            }
            else
            {
                row.Amount = row.AmountPaid;
                row.Balance = 0m;
                row.PaymentStatus = PaymentTransactionStatus.Paid;
            }
        }
    }

    /// <summary>Undoes <see cref="ApplyDepositMonthsAsync"/>: removed rows come back unpaid, closed ones owe their rent again.</summary>
    public async Task RestoreDepositMonthsAsync(VacateRequest request)
    {
        var marked = await _context.Payments.IgnoreQueryFilters()
            .Where(p => p.TenantId == request.TenantId && p.HouseId == request.HouseId && p.TenancyCycle == request.TenancyCycle
                && p.Description != null && p.Description.StartsWith(DepositMonthMark))
            .ToListAsync();
        foreach (var row in marked)
        {
            row.Description = row.Description!.Substring(DepositMonthMark.Length);
            row.UpdatedAt = DateTime.UtcNow;
            if (row.IsDeleted && row.AmountPaid <= 0)
            {
                row.IsDeleted = false;
                row.DeletedAt = null;
            }
            else if (row.RentAmount is decimal rent && rent > row.Amount)
            {
                row.Amount = rent;
                row.Balance = row.Amount - row.AmountPaid;
                row.PaymentStatus = RowStatus.After(row);
            }
        }
    }

    /// <summary>Someone has already paid to move in after this tenant: the notice can no longer be cancelled or moved.</summary>
    public Task<bool> PaidSuccessorExistsAsync(VacateRequest request)
        => _context.Tenants.AnyAsync(t => t.HouseId == request.HouseId && t.Id != request.TenantId && !t.IsDeleted
            && t.TenantStatus != ShmsBackend.Data.Models.Enums.TenantStatus.SettlingVacate && t.HasCompletedInitialPayment);

    /// <summary>
    /// An incoming tenant who registered but hasn't paid yet was given a start month after the old moving-out month;
    /// when that month changes or the notice is cancelled they are removed (like a stale registration), and their
    /// explorer interest goes back to Pending. Saves nothing; the caller saves.
    /// </summary>
    public async Task<int> RemoveUnpaidSuccessorsAsync(VacateRequest request)
    {
        var unpaid = await _context.Tenants
            .Where(t => t.HouseId == request.HouseId && t.Id != request.TenantId && !t.IsDeleted
                && t.TenantStatus != ShmsBackend.Data.Models.Enums.TenantStatus.SettlingVacate && !t.HasCompletedInitialPayment)
            .ToListAsync();
        var interestIds = unpaid.Where(t => t.SourceExplorerInterestId.HasValue).Select(t => t.SourceExplorerInterestId!.Value).ToList();
        if (interestIds.Count > 0)
            foreach (var i in await _context.ExplorerInterests.Where(ei => interestIds.Contains(ei.Id)).ToListAsync())
                i.Status = "Pending";
        foreach (var t in unpaid)
        {
            t.IsDeleted = true;
            t.DeletedAt = DateTime.UtcNow;
        }
        return unpaid.Count;
    }
}

public class VacateBreakdown
{
    public int VacateMonth { get; set; }
    public int VacateYear { get; set; }
    public string VacateLabel { get; set; } = string.Empty;
    public int DepositMonthsCovered { get; set; }
    public List<string> DepositCoversMonths { get; set; } = new();
    public string PayThroughLabel { get; set; } = string.Empty;
    public decimal RentStillToPay { get; set; }
    public decimal ForfeitAmount { get; set; }
    public List<VacateBreakdownMonth> ForfeitMonths { get; set; } = new();
}

public record VacateBreakdownMonth(string Month, decimal AmountPaid, string Why);
