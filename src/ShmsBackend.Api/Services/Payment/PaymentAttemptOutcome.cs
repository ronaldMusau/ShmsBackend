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

    /// <summary>
    /// How long a prompt can still be paid. M-Pesa expires an unanswered prompt on the phone after about a minute, and a
    /// correct PIN brings the callback within about 15 seconds (9-15 s in live tests), so 90 seconds covers a PIN entered at
    /// the last moment. After that nobody can pay it, so a second prompt cannot charge twice. A cancel or wrong PIN is
    /// answered by M-Pesa at once and never waits for this.
    /// </summary>
    public static readonly TimeSpan PromptLife = TimeSpan.FromSeconds(90);

    /// <summary>
    /// How long an unanswered prompt waits for M-Pesa to give a real answer. A prompt past its life on the phone is called
    /// "unanswered" (pay again) only once M-Pesa has actually been asked and said it has nothing: if our checks were refused
    /// (rate limited) or failed, we do not know whether the PIN was entered, so it stays "confirming". If M-Pesa never gives
    /// a real answer, after this long the prompt is treated as unanswered anyway, so a tenant is never locked out for long.
    /// (25 Dec 2026: a paid KES 1 prompt was called "expired, pay again" while every check was being rate limited.)
    /// </summary>
    public static readonly TimeSpan UnansweredCap = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether an open attempt still stops a new prompt. Only attempts with a sign of payment keep blocking for the whole
    /// <see cref="OpenWindow"/>: M-Pesa said it was paid (PaidAtMpesa), or a success callback arrived and is held for
    /// M-Pesa's confirmation. A prompt with no answer blocks while it can still be paid on the phone (<see cref="PromptLife"/>)
    /// and after that until M-Pesa really answers that it has nothing (the attempt is then marked
    /// <see cref="CallbackLogMarks.NoAnswer"/>), or <see cref="UnansweredCap"/> passes. It is still asked about in the
    /// background for the whole window; if M-Pesa later says it was paid, it is recorded, or flagged as a possible second
    /// charge if a newer payment already settled the bill. Keep in step with <see cref="BlocksNewPromptSql"/>.
    /// </summary>
    public static bool BlocksNewPrompt(string? status, string? resultDesc, DateTime? processedAt, DateTime createdAtUtc, DateTime nowUtc)
    {
        if (processedAt != null || createdAtUtc <= nowUtc - OpenWindow) return false;
        if (status == PaidAtMpesa) return true;
        if (status == Unconfirmed && resultDesc == CallbackLogMarks.Held) return true;
        if (status != Processing && status != Unconfirmed) return false;
        if (createdAtUtc > nowUtc - PromptLife) return true;
        return createdAtUtc > nowUtc - UnansweredCap && resultDesc != CallbackLogMarks.NoAnswer;
    }

    /// <summary>
    /// The cut-offs the database queries use for <see cref="BlocksNewPrompt"/>: (open since, still payable since, still
    /// waiting for M-Pesa's answer since). An unanswered Processing/Unconfirmed attempt blocks when
    /// CreatedAt &gt; LiveSince, or CreatedAt &gt; AskedSince and ResultDesc is not <see cref="CallbackLogMarks.NoAnswer"/>.
    /// </summary>
    public static (DateTime OpenSince, DateTime LiveSince, DateTime AskedSince) BlocksNewPromptSql(DateTime nowUtc)
        => (nowUtc - OpenWindow, nowUtc - PromptLife, nowUtc - UnansweredCap);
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
    Failed,
    /// <summary>M-Pesa never answered and the prompt has expired on the phone. Not "no money was taken": we do not know.</summary>
    NoAnswer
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
    /// <summary>How long we show "check your phone" (about the prompt's life on the phone) before we say we are still confirming.</summary>
    public static readonly TimeSpan WaitingWindow = TimeSpan.FromSeconds(60);

    private const string NoMoneyTaken = "No money was taken.";

    public static AttemptOutcome Describe(
        string? attemptStatus, string? resultCode, DateTime createdAtUtc, DateTime nowUtc, string? receipt = null, string? resultDesc = null)
    {
        // Unanswered (the person may pay again) only once M-Pesa really said it has nothing (the attempt is marked NoAnswer),
        // or it never answered at all within UnansweredCap. Until then it is still confirming: the PIN may have been entered.
        var expiredUnanswered = resultDesc != CallbackLogMarks.Held
            && (resultDesc == CallbackLogMarks.NoAnswer || nowUtc - createdAtUtc >= AttemptStatuses.UnansweredCap);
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
                    : expiredUnanswered ? NoAnswer() : Confirming();

            case AttemptStatuses.Unconfirmed:
                return expiredUnanswered ? NoAnswer() : Confirming();

            case AttemptStatuses.Cancelled:
                return Cancelled();

            case AttemptStatuses.Failed:
                // A "Failed" row with no M-Pesa result code is one of our own timeouts, not an answer from M-Pesa.
                if (code.Length == 0) return expiredUnanswered ? NoAnswer() : Confirming();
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
        string? attemptStatus, string? resultCode, DateTime createdAtUtc, DateTime nowUtc, string? receipt, bool forStaff, string? resultDesc = null)
    {
        var o = Describe(attemptStatus, resultCode, createdAtUtc, nowUtc, receipt, resultDesc);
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
        AttemptOutcomeKind.NoAnswer => o with { Message = "M-Pesa did not answer this prompt and it has expired, so it can no longer be paid. You can send a new prompt. If money did leave the tenant's account, it will be recorded automatically and you will be notified." },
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

    private static AttemptOutcome NoAnswer() =>
        new(AttemptOutcomeKind.NoAnswer,
            "M-Pesa did not answer this prompt and it has expired, so it can no longer be paid. You can pay again. If money did leave your account, it will be recorded automatically and we will notify you.",
            // Not final: M-Pesa is still asked in the background, and a later "paid" must reach a screen still showing this.
            false, true);

    private static AttemptOutcome Confirming() =>
        new(AttemptOutcomeKind.Confirming,
            "We are confirming this payment with M-Pesa. Please do not pay again. If money left your account, we will confirm it and notify you by app, email and push.",
            false, false);
}
