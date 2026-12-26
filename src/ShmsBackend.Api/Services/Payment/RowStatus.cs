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
    /// <summary>Days after the due date before the daily check marks a row Overdue and sends the overdue notice.</summary>
    public const int NoticeAfterDays = 3;

    /// <summary>True when the row still owes money and its due date (a Nairobi calendar date) has passed.</summary>
    public static bool IsPastDue(PaymentRecord row) =>
        row.Balance > 0 && row.DueDate != default && row.DueDate.Date < Eat.Today;

    /// <summary>
    /// The stored status after money is added to or taken off a row. A row already Overdue stays Overdue while it
    /// owes anything; otherwise it becomes Overdue on the same day the daily check would mark it, so the overdue
    /// notice timing is unchanged. Screens and totals use <see cref="IsPastDue"/> to count it as overdue from the
    /// day after the due date.
    /// </summary>
    public static PaymentTransactionStatus After(PaymentRecord row)
    {
        if (row.Balance <= 0) return PaymentTransactionStatus.Paid;
        if (row.PaymentStatus == PaymentTransactionStatus.Overdue) return PaymentTransactionStatus.Overdue;
        if (row.DueDate != default && row.DueDate.Date < Eat.Today.AddDays(-NoticeAfterDays)) return PaymentTransactionStatus.Overdue;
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
