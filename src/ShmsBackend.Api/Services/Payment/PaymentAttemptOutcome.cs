namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// The statuses a M-Pesa checkout attempt can be in. "Unconfirmed" and "PaidAtMpesa" are the two that mean
/// "M-Pesa has not given us a final answer yet": they keep the one-payment-at-a-time block in place.
/// </summary>
public static class AttemptStatuses
{
    public const string Processing = "Processing";
    /// <summary>The screen or a sweep gave up waiting. M-Pesa has NOT said the payment failed, so money may still have been taken.</summary>
    public const string Unconfirmed = "Unconfirmed";
    /// <summary>M-Pesa's own status check says the customer paid, but the callback with the receipt never reached us.</summary>
    public const string PaidAtMpesa = "PaidAtMpesa";
    public const string Success = "Success";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";

    /// <summary>
    /// An unresolved attempt blocks a new prompt only for this long. M-Pesa can answer status questions for about 3 days, so after that
    /// the attempt can no longer be settled automatically: it is flagged to the accountants instead of locking the tenant out of paying.
    /// </summary>
    public static readonly TimeSpan OpenWindow = TimeSpan.FromDays(3);

    /// <summary>True while M-Pesa has not given a final answer. No new payment prompt is allowed for the tenant while one is open.</summary>
    public static bool IsOpen(string? status) =>
        status == Processing || status == Unconfirmed || status == PaidAtMpesa;
}

public enum AttemptOutcomeKind
{
    Waiting,
    Confirming,
    PaidAwaitingReceipt,
    Paid,
    InsufficientFunds,
    WrongPin,
    Cancelled,
    Expired,
    Failed
}

/// <param name="IsFinal">M-Pesa has given its last word on this attempt.</param>
/// <param name="CanRetry">Safe to send a new prompt. Only ever true when M-Pesa itself said the payment did not go through.</param>
public record AttemptOutcome(AttemptOutcomeKind Kind, string Message, bool IsFinal, bool CanRetry);

/// <summary>What a payment screen receives: the server decides the words and whether to stop waiting or offer a retry.</summary>
public record AttemptOutcomeView(string Kind, string Message, bool IsFinal, bool CanRetry);

/// <summary>
/// Decides what a customer or staff member is told about a payment attempt. One rule sits behind all of it:
/// "no money was taken" is said ONLY when M-Pesa itself reported a failure. A timeout on our side, an unknown status or a
/// missing answer is never treated as a failure, because the customer may already have paid.
/// </summary>
public static class PaymentAttemptOutcome
{
    /// <summary>How long we show "check your phone" before we say we are still confirming.</summary>
    public static readonly TimeSpan WaitingWindow = TimeSpan.FromSeconds(120);

    private const string NoMoneyTaken = "No money was taken.";

    public static AttemptOutcome Describe(
        string? attemptStatus, string? resultCode, DateTime createdAtUtc, DateTime nowUtc, string? receipt = null)
    {
        var code = (resultCode ?? string.Empty).Trim();

        switch (attemptStatus)
        {
            case AttemptStatuses.Success:
                return new(AttemptOutcomeKind.Paid,
                    string.IsNullOrWhiteSpace(receipt) ? "Payment received." : $"Payment received. Receipt {receipt}.",
                    true, false);

            case AttemptStatuses.PaidAtMpesa:
                return new(AttemptOutcomeKind.PaidAwaitingReceipt,
                    "M-Pesa confirms your payment. We are finalising it and will notify you as soon as it is recorded. Please do not pay again.",
                    false, false);

            case AttemptStatuses.Processing:
                return nowUtc - createdAtUtc < WaitingWindow
                    ? new(AttemptOutcomeKind.Waiting, "Check your phone and enter your M-Pesa PIN.", false, false)
                    : Confirming();

            case AttemptStatuses.Unconfirmed:
                return Confirming();

            case AttemptStatuses.Cancelled:
                return Cancelled();

            case AttemptStatuses.Failed:
                // A "Failed" row with no M-Pesa result code is one of our own timeouts, not an answer from M-Pesa.
                if (code.Length == 0) return Confirming();
                return ByCode(code);

            default:
                // Anything unknown is treated as undecided, never as a failure.
                return Confirming();
        }
    }

    /// <summary>
    /// The outcome for a payment screen. Staff paying on the tenant's behalf get the same decision worded about the
    /// tenant ("the tenant cancelled") instead of "you cancelled"; the decision itself (final, retry) never changes.
    /// </summary>
    public static AttemptOutcomeView View(
        string? attemptStatus, string? resultCode, DateTime createdAtUtc, DateTime nowUtc, string? receipt, bool forStaff)
    {
        var o = Describe(attemptStatus, resultCode, createdAtUtc, nowUtc, receipt);
        if (forStaff) o = ForStaff(o);
        return new AttemptOutcomeView(o.Kind.ToString(), o.Message, o.IsFinal, o.CanRetry);
    }

    public static AttemptOutcome ForStaff(AttemptOutcome o) => o.Kind switch
    {
        AttemptOutcomeKind.Waiting => o with { Message = "Ask the tenant to check their phone and enter their M-Pesa PIN." },
        AttemptOutcomeKind.Confirming => o with { Message = "We are confirming this payment with M-Pesa. Do not send another prompt. If money left the tenant's account, it will be confirmed and you and the tenant will be notified." },
        AttemptOutcomeKind.PaidAwaitingReceipt => o with { Message = "M-Pesa confirms the tenant paid. We are finalising it and will notify you and the tenant. Do not send another prompt." },
        AttemptOutcomeKind.InsufficientFunds => o with { Message = $"The tenant's M-Pesa balance was too low. {NoMoneyTaken} They can top up and you can try again." },
        AttemptOutcomeKind.WrongPin => o with { Message = $"The tenant entered a wrong M-Pesa PIN. {NoMoneyTaken} You can try again." },
        AttemptOutcomeKind.Cancelled => o with { Message = $"The tenant cancelled the prompt. {NoMoneyTaken}" },
        AttemptOutcomeKind.Expired => o with { Message = $"The prompt expired before the tenant entered a PIN. {NoMoneyTaken}" },
        _ => o
    };

    private static AttemptOutcome ByCode(string code) => code switch
    {
        "0" => new(AttemptOutcomeKind.Paid, "Payment received.", true, false),
        "1" or "1001" => new(AttemptOutcomeKind.InsufficientFunds,
            $"Your M-Pesa balance was too low. {NoMoneyTaken} Top up and try again.", true, true),
        "2001" => new(AttemptOutcomeKind.WrongPin,
            $"Wrong M-Pesa PIN. {NoMoneyTaken} Try again and enter it carefully.", true, true),
        "1032" => Cancelled(),
        "1037" => new(AttemptOutcomeKind.Expired,
            $"The prompt expired before a PIN was entered. {NoMoneyTaken}", true, true),
        "1002" => new(AttemptOutcomeKind.Failed,
            $"The M-Pesa transaction limit was exceeded. {NoMoneyTaken}", true, true),
        _ => new(AttemptOutcomeKind.Failed,
            $"M-Pesa could not complete this payment. {NoMoneyTaken} You can try again.", true, true)
    };

    private static AttemptOutcome Cancelled() =>
        new(AttemptOutcomeKind.Cancelled, $"You cancelled the prompt. {NoMoneyTaken}", true, true);

    private static AttemptOutcome Confirming() =>
        new(AttemptOutcomeKind.Confirming,
            "We are confirming this payment with M-Pesa. Please do not pay again. If money left your account, we will confirm it and notify you by app, email and push.",
            false, false);
}
