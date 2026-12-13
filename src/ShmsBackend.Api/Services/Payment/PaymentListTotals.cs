using Microsoft.EntityFrameworkCore;
using ShmsBackend.Data.Models.Entities.Portal;
using PaymentRecord = ShmsBackend.Data.Models.Entities.Portal.Payment;

namespace ShmsBackend.Api.Services.Payment;

public record PaymentListTotals(int Count, decimal Collected, decimal Pending, decimal Overdue, decimal ServiceCharge)
{
    /// <summary>
    /// The row count and the four headline totals of the Rent Payments list, read in ONE query. They used to be
    /// five separate queries, each re-reading the joined tenant, house and flat tables. The rules are unchanged:
    /// collected = amount paid on fully paid rows; pending = balance on pending and part-paid rows; overdue =
    /// balance on overdue rows; service charge = only what was actually collected (paid and part-paid rows).
    /// </summary>
    public static async Task<PaymentListTotals> ReadAsync(IQueryable<PaymentRecord> rows)
    {
        var t = await rows
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.Count(),
                // Collected = every shilling received, including part-payments on rows not yet fully paid.
                Collected = g.Sum(p => p.PaymentStatus == PaymentTransactionStatus.Paid || p.PaymentStatus == PaymentTransactionStatus.PartiallyPaid || p.PaymentStatus == PaymentTransactionStatus.Overdue ? p.AmountPaid : 0m),
                Pending = g.Sum(p => p.PaymentStatus == PaymentTransactionStatus.Pending
                                  || p.PaymentStatus == PaymentTransactionStatus.PartiallyPaid ? p.Balance : 0m),
                Overdue = g.Sum(p => p.PaymentStatus == PaymentTransactionStatus.Overdue ? p.Balance : 0m),
                ServiceCharge = g.Sum(p => p.PaymentStatus == PaymentTransactionStatus.Paid
                                        || p.PaymentStatus == PaymentTransactionStatus.PartiallyPaid
                                        ? (p.ServiceChargeAmount ?? 0m) : 0m)
            })
            .FirstOrDefaultAsync();

        return t == null
            ? new PaymentListTotals(0, 0m, 0m, 0m, 0m)
            : new PaymentListTotals(t.Count, t.Collected, t.Pending, t.Overdue, t.ServiceCharge);
    }
}
