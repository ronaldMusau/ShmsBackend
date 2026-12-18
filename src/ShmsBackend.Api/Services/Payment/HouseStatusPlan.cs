using ShmsBackend.Data.Models.Entities.Portal;

namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// The house's payment status (shown on dashboards and lists) follows the months that are due: this month and earlier.
/// A month paid ahead never changes it (18 Dec 2026: KES 1 towards September 2027 turned a fully paid house into "Part paid"),
/// and clearing an old month never shows "Paid" while a later due month is still owing.
/// </summary>
public static class HouseStatusPlan
{
    public readonly record struct DueRow(int Year, int Month, decimal AmountPaid, decimal Balance, DateTime DueDate);

    /// <summary>True when a row is for a month after the current one (paid ahead): it leaves the house status alone.</summary>
    public static bool IsAhead(int year, int month, DateTime nowUtc) => year * 12 + month > nowUtc.Year * 12 + nowUtc.Month;

    /// <summary>The status from the rows due so far (this month and earlier, the current tenancy, initial payment excluded).</summary>
    public static PaymentStatus For(IEnumerable<DueRow> rows, DateTime nowUtc)
    {
        var due = rows.Where(r => !IsAhead(r.Year, r.Month, nowUtc)).ToList();
        var owing = due.Where(r => r.Balance > 0).ToList();
        if (owing.Count == 0) return PaymentStatus.Paid;
        if (owing.Any(r => r.DueDate < nowUtc)) return PaymentStatus.Overdue;
        return owing.Any(r => r.AmountPaid > 0) ? PaymentStatus.PartiallyPaid : PaymentStatus.NotPaid;
    }
}
