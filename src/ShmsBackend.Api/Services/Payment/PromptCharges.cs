using Microsoft.EntityFrameworkCore;
using ShmsBackend.Data.Models.Entities.Portal;
using PaymentRecord = ShmsBackend.Data.Models.Entities.Portal.Payment;

namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// The service charge is a per-prompt fee, not a monthly one: every successful M-Pesa prompt carries its own charge,
/// and a month paid in four parts collected four charges. A rent row only keeps the latest prompt's charge, so totals
/// must add the charges of the successful prompts instead (26 Dec 2026: QA-2's November showed KES 2 when 4 × 2 = 8 was
/// collected). Same rule as the service charge ledger (ServiceChargeQueryService): each successful prompt counts once,
/// on the month it was sent for; a row from before prompts were recorded (an M-Pesa receipt but no successful prompt)
/// counts its stored charge.
/// </summary>
public static class PromptCharges
{
    private const string Success = "Success";

    /// <summary>Total service charge collected by the successful prompts for these rows.</summary>
    public static async Task<decimal> TotalAsync(IQueryable<PaymentRecord> rows, IQueryable<PaymentCheckoutAttempt> attempts)
    {
        var fromPrompts = await (from a in attempts
                                 where a.AttemptStatus == Success
                                 join p in rows on a.PaymentId equals p.Id
                                 select a.ServiceChargeAmount ?? p.ServiceChargeAmount ?? 0m).SumAsync(x => (decimal?)x) ?? 0m;
        var older = await rows
            .Where(p => p.MpesaReceiptNumber != null && !attempts.Any(a => a.PaymentId == p.Id && a.AttemptStatus == Success))
            .SumAsync(p => (decimal?)(p.ServiceChargeAmount ?? 0m)) ?? 0m;
        return fromPrompts + older;
    }

    /// <summary>Service charge collected per row, for the rows listed (rows with none are left out).</summary>
    public static async Task<Dictionary<Guid, decimal>> ByRowAsync(IQueryable<PaymentRecord> allRows,
        IQueryable<PaymentCheckoutAttempt> attempts, ICollection<Guid> ids)
    {
        if (ids.Count == 0) return new();
        var rows = allRows.Where(p => ids.Contains(p.Id));
        var fromPrompts = await (from a in attempts
                                 where a.AttemptStatus == Success && ids.Contains(a.PaymentId)
                                 join p in rows on a.PaymentId equals p.Id
                                 group (a.ServiceChargeAmount ?? p.ServiceChargeAmount ?? 0m) by a.PaymentId into g
                                 select new { Id = g.Key, Charge = g.Sum() }).ToListAsync();
        var older = await rows
            .Where(p => p.MpesaReceiptNumber != null && !attempts.Any(a => a.PaymentId == p.Id && a.AttemptStatus == Success))
            .Select(p => new { p.Id, Charge = p.ServiceChargeAmount ?? 0m }).ToListAsync();
        var result = new Dictionary<Guid, decimal>();
        foreach (var x in fromPrompts.Concat(older))
            result[x.Id] = result.GetValueOrDefault(x.Id) + x.Charge;
        return result;
    }
}
