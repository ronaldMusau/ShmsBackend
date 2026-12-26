using ShmsBackend.Api.Utilities;
using ShmsBackend.Data.Models.Entities.Portal;
using PaymentRecord = ShmsBackend.Data.Models.Entities.Portal.Payment;

namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// One rule for whether a rent row is owed now (overdue) or not yet due (pending). Ronald, 26 Dec 2026: a month
/// is pending until its due date (Nairobi), and from the day after it every shilling still owed on it is overdue,
/// part-paid or not. A part-payment never turns an overdue month back into a pending one.
/// </summary>
public static class RowStatus
{
    /// <summary>True when the row still owes money and its due date (a Nairobi calendar date) has passed.</summary>
    public static bool IsPastDue(PaymentRecord row) =>
        row.Balance > 0 && row.DueDate != default && row.DueDate.Date < Eat.Today;

    /// <summary>
    /// The stored status after money is added to or taken off a row: Paid when nothing is owed, Overdue when it still
    /// owes after its due date (part-paid or not), otherwise part-paid or pending. No 3-day wait (Ronald, 26 Dec 2026:
    /// rent due on the 5th is overdue on the 6th, and the overdue notice goes that day).
    /// </summary>
    public static PaymentTransactionStatus After(PaymentRecord row)
    {
        if (row.Balance <= 0) return PaymentTransactionStatus.Paid;
        if (row.PaymentStatus == PaymentTransactionStatus.Overdue) return PaymentTransactionStatus.Overdue;
        if (row.DueDate != default && row.DueDate.Date < Eat.Today) return PaymentTransactionStatus.Overdue;
        return row.AmountPaid > 0 ? PaymentTransactionStatus.PartiallyPaid : PaymentTransactionStatus.Pending;
    }

    /// <summary>
    /// The status a screen shows for a row: a month still owing money after its due date shows as Overdue, even when
    /// it was part-paid or the daily check has not marked it yet. Used in the payment lists sent to every portal and the app.
    /// </summary>
    public static string Shown(PaymentTransactionStatus status, decimal balance, DateTime dueDate) =>
        balance > 0 && dueDate != default && dueDate.Date < Eat.Today
        && (status == PaymentTransactionStatus.Pending || status == PaymentTransactionStatus.PartiallyPaid)
            ? PaymentTransactionStatus.Overdue.ToString()
            : status.ToString();
}
