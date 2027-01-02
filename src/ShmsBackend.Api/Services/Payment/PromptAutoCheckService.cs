using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Data.Context;

namespace ShmsBackend.Api.Services.Payment;

/// <summary>What M-Pesa's own status check told us about one prompt, and what to do about it.</summary>
public enum PromptAnswer
{
    /// <summary>No usable answer (still being processed, or an empty reply). Ask again later.</summary>
    NoAnswer,
    /// <summary>M-Pesa is limiting how fast it can be asked. Stop asking for this round.</summary>
    RateLimited,
    /// <summary>M-Pesa itself said the payment did not go through. Safe to close the attempt.</summary>
    NotPaid,
    /// <summary>M-Pesa says it was paid, but the callback is probably still on its way. Give it time before acting.</summary>
    PaidWaitForCallback,
    /// <summary>M-Pesa says it was paid and the callback has had its chance: record that the money is at M-Pesa.</summary>
    PaidMarkNow
}

/// <summary>
/// The rules behind the automatic M-Pesa check: when to ask, and how to read the answer. Kept free of the database
/// so every rule can be tested.
/// </summary>
public static class PromptCheckPlan
{
    /// <summary>How long a "paid" answer waits for the real callback before we record it ourselves.</summary>
    public static readonly TimeSpan CallbackGrace = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan FirstCheckAfter = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Asks about 10 s after the prompt, then every 20 s until <see cref="AttemptStatuses.UnansweredCap"/> (so a prompt past
    /// its life gets M-Pesa's real answer quickly and the payer is not kept waiting), every minute up to 10 minutes, then
    /// every 5 minutes.
    /// </summary>
    public static bool IsDue(TimeSpan age, TimeSpan? sinceLastCheck)
    {
        if (age < FirstCheckAfter) return false;
        if (age > AttemptStatuses.OpenWindow) return false; // M-Pesa can no longer be asked; the accountants are told instead
        var every = age < AttemptStatuses.UnansweredCap ? TimeSpan.FromSeconds(20)
                  : age < TimeSpan.FromMinutes(10) ? TimeSpan.FromMinutes(1)
                  : TimeSpan.FromMinutes(5);
        return sinceLastCheck == null || sinceLastCheck.Value >= every;
    }

    /// <summary>
    /// A held prompt (its success callback arrived but M-Pesa's check could not answer then) is asked about every 10 s: the
    /// callback is already here, so there is nothing to wait for. One "paid" answer, then the recorder's own, records it.
    /// </summary>
    public static readonly TimeSpan HeldCheckEvery = TimeSpan.FromSeconds(10);

    /// <summary>Every 10 s for the first 10 minutes; after that every 5 minutes, so a prompt that cannot be settled does not keep asking.</summary>
    public static bool HeldCheckDue(TimeSpan age, TimeSpan? sinceLastCheck)
    {
        if (age > AttemptStatuses.OpenWindow) return false;
        var every = age < TimeSpan.FromMinutes(10) ? HeldCheckEvery - TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(5);
        return sinceLastCheck == null || sinceLastCheck.Value >= every;
    }

    /// <summary>The second "paid" check that lets a payment be recorded automatically waits at least this long after the first.</summary>
    public static readonly TimeSpan SecondConfirmationAfter = TimeSpan.FromMinutes(1);

    /// <summary>After an API restart the first answer is still on record (the attempt is PaidAtMpesa), so it is asked again at once.</summary>
    public static bool SecondConfirmationDue(TimeSpan? sinceLastCheck) =>
        sinceLastCheck == null || sinceLastCheck.Value >= SecondConfirmationAfter;

    public static PromptAnswer Interpret(string? resultCode, string? resultDesc, TimeSpan age)
    {
        if (resultDesc == "RATE_LIMITED") return PromptAnswer.RateLimited;
        var code = (resultCode ?? string.Empty).Trim();
        // 4999 means M-Pesa is still processing it: no answer yet, never a failure
        if (code.Length == 0 || code == "4999") return PromptAnswer.NoAnswer;
        if (code == "0") return age >= CallbackGrace ? PromptAnswer.PaidMarkNow : PromptAnswer.PaidWaitForCallback;
        return PromptAnswer.NotPaid;
    }

    /// <summary>
    /// True when M-Pesa really answered the status check (HTTP 200 with a body), as opposed to refusing it (rate limited),
    /// failing it, or answering with an error page. Only a real "nothing yet" past the prompt's life lets a prompt be
    /// called unanswered: a refused or failed check tells us nothing about whether the PIN was entered.
    /// </summary>
    public static bool IsRealAnswer(STKQueryResponse r) =>
        r.ResultDesc != "RATE_LIMITED" && r.ResultDesc != MpesaService.NotAvailableYet;

    /// <summary>
    /// Whether an expired prompt may now be called unanswered (the payer told they can pay again): M-Pesa really said it
    /// has nothing after the prompt's life, or it has not managed to answer at all within <see cref="AttemptStatuses.UnansweredCap"/>.
    /// </summary>
    public static bool MayCallUnanswered(bool realNoAnswerAfterLife, TimeSpan age) =>
        realNoAnswerAfterLife || age >= AttemptStatuses.UnansweredCap;
}

/// <summary>
/// Asks M-Pesa about every open prompt (rent, complaint charge, vacate settlement) instead of waiting for the 10-minute
/// reconciliation run. If M-Pesa says it was not paid the attempt is closed; if M-Pesa says it was paid but the callback
/// never arrived the attempt is marked "PaidAtMpesa", which keeps the tenant blocked from paying again and puts the payment
/// on the accountants' list. When M-Pesa confirms it a second time, at least a minute later, the payment is recorded
/// automatically (receipt to follow) and listed under Reconciled, so the tenant's balance is right within minutes.
/// </summary>
public class PromptAutoCheckService : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(10);
    private const int MaxQueriesPerTick = 4;

    private readonly IServiceProvider _sp;
    private readonly ILogger<PromptAutoCheckService> _log;
    private readonly Dictionary<string, DateTime> _lastChecked = new();
    /// <summary>Prompts M-Pesa really answered "nothing yet" for after their life on the phone: only these may be called unanswered early.</summary>
    private readonly HashSet<string> _realNoAnswerAfterLife = new();

    public PromptAutoCheckService(IServiceProvider sp, ILogger<PromptAutoCheckService> log) { _sp = sp; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { await RunOnceAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "Automatic M-Pesa check failed"); }
            try { await TellExpiredUnansweredAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "Telling payers about expired prompts failed"); }
            try { await Task.Delay(Tick, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>The prompts among these that have a held success callback from M-Pesa (not yet applied or rejected).</summary>
    private static async Task<HashSet<string>> HeldCallbackCheckoutsAsync(ShmsDbContext db, IEnumerable<string> checkouts, CancellationToken ct)
    {
        var ids = checkouts.Where(c => !string.IsNullOrEmpty(c)).Distinct().ToList();
        if (ids.Count == 0) return new HashSet<string>();
        return (await db.MpesaCallbackLogs.AsNoTracking()
            .Where(l => ids.Contains(l.CheckoutRequestId) && l.ResultCode == 0 && !l.Applied && l.Error != null && l.Error.StartsWith(CallbackLogMarks.HeldPrefix))
            .Select(l => l.CheckoutRequestId).Distinct().ToListAsync(ct)).ToHashSet();
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ShmsDbContext>();
        var mpesa = scope.ServiceProvider.GetRequiredService<IMpesaService>();
        var healer = scope.ServiceProvider.GetRequiredService<ReconciliationHealer>();

        var now = DateTime.UtcNow;
        var since = now - AttemptStatuses.OpenWindow;
        var open = new List<(string Checkout, DateTime Created)>();
        (await db.PaymentCheckoutAttempts.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.ProcessedAt == null && a.CreatedAt > since && (a.AttemptStatus == AttemptStatuses.Processing || a.AttemptStatus == AttemptStatuses.Unconfirmed))
            .Select(a => new { a.CheckoutRequestId, a.CreatedAt }).ToListAsync(ct)).ForEach(a => open.Add((a.CheckoutRequestId, a.CreatedAt)));
        (await db.ComplaintCheckoutAttempts.AsNoTracking()
            .Where(a => a.ProcessedAt == null && a.CreatedAt > since && (a.AttemptStatus == AttemptStatuses.Processing || a.AttemptStatus == AttemptStatuses.Unconfirmed))
            .Select(a => new { a.CheckoutRequestId, a.CreatedAt }).ToListAsync(ct)).ForEach(a => open.Add((a.CheckoutRequestId, a.CreatedAt)));
        (await db.VacateCheckoutAttempts.AsNoTracking()
            .Where(a => a.ProcessedAt == null && a.CreatedAt > since && (a.AttemptStatus == AttemptStatuses.Processing || a.AttemptStatus == AttemptStatuses.Unconfirmed))
            .Select(a => new { a.CheckoutRequestId, a.CreatedAt }).ToListAsync(ct)).ForEach(a => open.Add((a.CheckoutRequestId, a.CreatedAt)));

        // held prompts: the success callback is here and only M-Pesa's own "paid" is missing, so they get the fast path below
        var held = new List<(string Checkout, DateTime Created)>();
        (await db.PaymentCheckoutAttempts.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.ProcessedAt == null && a.CreatedAt > since && a.AttemptStatus == AttemptStatuses.Unconfirmed && a.ResultDesc == CallbackLogMarks.Held)
            .Select(a => new { a.CheckoutRequestId, a.CreatedAt }).ToListAsync(ct)).ForEach(a => held.Add((a.CheckoutRequestId, a.CreatedAt)));
        (await db.ComplaintCheckoutAttempts.AsNoTracking()
            .Where(a => a.ProcessedAt == null && a.CreatedAt > since && a.AttemptStatus == AttemptStatuses.Unconfirmed && a.ResultDesc == CallbackLogMarks.Held)
            .Select(a => new { a.CheckoutRequestId, a.CreatedAt }).ToListAsync(ct)).ForEach(a => held.Add((a.CheckoutRequestId, a.CreatedAt)));
        (await db.VacateCheckoutAttempts.AsNoTracking()
            .Where(a => a.ProcessedAt == null && a.CreatedAt > since && a.AttemptStatus == AttemptStatuses.Unconfirmed && a.ResultDesc == CallbackLogMarks.Held)
            .Select(a => new { a.CheckoutRequestId, a.CreatedAt }).ToListAsync(ct)).ForEach(a => held.Add((a.CheckoutRequestId, a.CreatedAt)));
        var heldIds = held.Select(h => h.Checkout).ToHashSet();
        open = open.Where(o => !heldIds.Contains(o.Checkout)).ToList();

        // prompts M-Pesa already confirmed once (PaidAtMpesa): asked again so they can be recorded automatically
        var confirmedOnce = new List<(string Checkout, DateTime Created)>();
        (await db.PaymentCheckoutAttempts.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.ProcessedAt == null && a.CreatedAt > since && a.AttemptStatus == AttemptStatuses.PaidAtMpesa)
            .Select(a => new { a.CheckoutRequestId, a.CreatedAt }).ToListAsync(ct)).ForEach(a => confirmedOnce.Add((a.CheckoutRequestId, a.CreatedAt)));
        (await db.ComplaintCheckoutAttempts.AsNoTracking()
            .Where(a => a.ProcessedAt == null && a.CreatedAt > since && a.AttemptStatus == AttemptStatuses.PaidAtMpesa)
            .Select(a => new { a.CheckoutRequestId, a.CreatedAt }).ToListAsync(ct)).ForEach(a => confirmedOnce.Add((a.CheckoutRequestId, a.CreatedAt)));
        (await db.VacateCheckoutAttempts.AsNoTracking()
            .Where(a => a.ProcessedAt == null && a.CreatedAt > since && a.AttemptStatus == AttemptStatuses.PaidAtMpesa)
            .Select(a => new { a.CheckoutRequestId, a.CreatedAt }).ToListAsync(ct)).ForEach(a => confirmedOnce.Add((a.CheckoutRequestId, a.CreatedAt)));

        // forget prompts that are no longer open
        var openIds = open.Select(o => o.Checkout).Concat(confirmedOnce.Select(o => o.Checkout)).Concat(heldIds).ToHashSet();
        foreach (var k in _lastChecked.Keys.Where(k => !openIds.Contains(k)).ToList()) _lastChecked.Remove(k);
        _realNoAnswerAfterLife.RemoveWhere(k => !openIds.Contains(k));

        // Young prompts first: someone is usually on the payment screen. Old ones (asked every few minutes for 3 days) wait.
        var due = open.Where(o => !string.IsNullOrEmpty(o.Checkout)
                                  && PromptCheckPlan.IsDue(now - o.Created, _lastChecked.TryGetValue(o.Checkout, out var last) ? now - last : null))
            .OrderBy(o => now - o.Created < TimeSpan.FromMinutes(10) ? 0 : 1)
            .ThenBy(o => _lastChecked.TryGetValue(o.Checkout, out var l) ? l : DateTime.MinValue)
            .Take(MaxQueriesPerTick).ToList();

        // M-Pesa's own success callback is already here for these (held because M-Pesa's check could not answer when it
        // came). Together with a "paid" from the status check that is two separate confirmations, so they are recorded at
        // once instead of waiting a minute for a second status check (Ronald, 2 Jan 2027: payments should not look slow).
        var withHeldCallback = await HeldCallbackCheckoutsAsync(db, confirmedOnce.Select(o => o.Checkout).Concat(due.Select(o => o.Checkout)), ct);

        var first = true;

        // Held prompts first: the tenant is on the "confirming" screen. A clear "paid" records it at once (the recorder asks
        // M-Pesa once more, uses the amount we prompted and takes the receipt from the held callback); "not paid" closes it.
        foreach (var o in held.Where(o => !string.IsNullOrEmpty(o.Checkout)
                     && PromptCheckPlan.HeldCheckDue(now - o.Created, _lastChecked.TryGetValue(o.Checkout, out var l) ? now - l : null)).Take(3))
        {
            ct.ThrowIfCancellationRequested();
            if (!first) await Task.Delay(1500, ct);
            first = false;
            _lastChecked[o.Checkout] = now;
            try
            {
                var r = await mpesa.QuerySTKStatusAsync(o.Checkout);
                if (r.ResultDesc == "RATE_LIMITED") return;
                switch (CallbackLogMarks.ReplayPlanFor(r.ResultCode))
                {
                    case ReplayPlan.Wait:
                        break;
                    case ReplayPlan.Reject:
                        await db.MpesaCallbackLogs
                            .Where(l => l.CheckoutRequestId == o.Checkout && !l.Applied && l.Error != null && l.Error.StartsWith(CallbackLogMarks.HeldPrefix))
                            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Error, CallbackLogMarks.Rejected), ct);
                        if (await healer.CloseAttemptAsync(o.Checkout, r.ResultCode, r.ResultDesc ?? string.Empty))
                        {
                            _log.LogWarning("Held prompt {Checkout}: M-Pesa says it was not paid ({Code}); the callback was rejected and the prompt closed", o.Checkout, r.ResultCode);
                            await TellRentPayerAsync(scope.ServiceProvider, db, o.Checkout, ct);
                        }
                        break;
                    case ReplayPlan.Replay:
                        var res = await scope.ServiceProvider.GetRequiredService<ConfirmedPaymentRecorder>()
                            .RecordAsync(o.Checkout, null, null, RecordedBy.Auto, mpesaJustSaidPaid: r.ResultCode == "0");
                        if (res.Ok) _log.LogInformation("Held prompt {Checkout} recorded after M-Pesa confirmed it was paid", o.Checkout);
                        else _log.LogWarning("Held prompt {Checkout} could not be recorded: {Reason}. It will be asked again.", o.Checkout, res.Message);
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Check of held prompt {Checkout} failed; it will be asked again", o.Checkout);
            }
        }

        foreach (var o in confirmedOnce.Where(o => !string.IsNullOrEmpty(o.Checkout)
                     && (withHeldCallback.Contains(o.Checkout)
                         || PromptCheckPlan.SecondConfirmationDue(_lastChecked.TryGetValue(o.Checkout, out var l) ? now - l : null))).Take(2))
        {
            ct.ThrowIfCancellationRequested();
            if (!first) await Task.Delay(1500, ct);
            first = false;
            _lastChecked[o.Checkout] = now;
            try
            {
                var r = await mpesa.QuerySTKStatusAsync(o.Checkout);
                if (r.ResultDesc == "RATE_LIMITED") return;
                if (r.ResultCode != "0") continue; // anything but a clear "paid" leaves it for the accountants
                var res = await scope.ServiceProvider.GetRequiredService<ConfirmedPaymentRecorder>()
                    .RecordAsync(o.Checkout, null, null, RecordedBy.Auto, mpesaJustSaidPaid: true);
                if (res.Ok) _log.LogWarning("Prompt {Checkout} recorded automatically after M-Pesa confirmed it twice (receipt to follow)", o.Checkout);
                else _log.LogWarning("Prompt {Checkout} could not be recorded automatically: {Reason}. Left for the accountants.", o.Checkout, res.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Automatic recording of {Checkout} failed; it stays on the accountants' list", o.Checkout);
            }
        }

        foreach (var o in due)
        {
            ct.ThrowIfCancellationRequested();
            if (!first) await Task.Delay(1500, ct); // M-Pesa limits how fast it can be asked
            first = false;
            _lastChecked[o.Checkout] = now;
            try
            {
                var r = await mpesa.QuerySTKStatusAsync(o.Checkout);
                var age = DateTime.UtcNow - o.Created;
                switch (PromptCheckPlan.Interpret(r.ResultCode, r.ResultDesc, age))
                {
                    case PromptAnswer.RateLimited:
                        _log.LogWarning("M-Pesa is rate limiting status checks; the rest wait for the next round");
                        return;
                    case PromptAnswer.NoAnswer:
                        if (PromptCheckPlan.IsRealAnswer(r) && age >= AttemptStatuses.PromptLife)
                            _realNoAnswerAfterLife.Add(o.Checkout);
                        break;
                    case PromptAnswer.PaidWaitForCallback or PromptAnswer.PaidMarkNow when withHeldCallback.Contains(o.Checkout):
                        // The callback came first and was held: callback + this "paid" record it now, with its receipt.
                        var now2 = await scope.ServiceProvider.GetRequiredService<ConfirmedPaymentRecorder>()
                            .RecordAsync(o.Checkout, null, null, RecordedBy.Auto, mpesaJustSaidPaid: true);
                        if (now2.Ok) _log.LogInformation("Prompt {Checkout} recorded: its held callback and M-Pesa's check both say paid", o.Checkout);
                        else if (await MarkPaidAtMpesaAsync(db, o.Checkout, ct))
                            _log.LogWarning("Prompt {Checkout} could not be recorded yet ({Reason}); marked PaidAtMpesa", o.Checkout, now2.Message);
                        break;
                    case PromptAnswer.PaidWaitForCallback:
                        // Record the sign of payment at once (quietly: the callback usually follows within seconds and
                        // settles it, and says "payment received"). Once PaidAtMpesa the prompt can never be called
                        // "expired, pay again", and a second "paid" a minute later records it if the callback never comes.
                        if (await MarkPaidAtMpesaAsync(db, o.Checkout, ct))
                            _log.LogInformation("M-Pesa says prompt {Checkout} was paid; marked PaidAtMpesa while the callback is on its way", o.Checkout);
                        break;
                    case PromptAnswer.NotPaid:
                        if (await healer.CloseAttemptAsync(o.Checkout, r.ResultCode!, r.ResultDesc ?? string.Empty))
                        {
                            _log.LogInformation("M-Pesa says prompt {Checkout} was not paid ({Code}); attempt closed", o.Checkout, r.ResultCode);
                            await TellRentPayerAsync(scope.ServiceProvider, db, o.Checkout, ct);
                        }
                        break;
                    case PromptAnswer.PaidMarkNow:
                        if (await MarkPaidAtMpesaAsync(db, o.Checkout, ct))
                        {
                            _log.LogWarning("M-Pesa says prompt {Checkout} was PAID but no callback arrived; marked PaidAtMpesa for the accountants", o.Checkout);
                            await TellRentPayerAsync(scope.ServiceProvider, db, o.Checkout, ct);
                        }
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Automatic check of {Checkout} failed; it will be asked again", o.Checkout);
            }
        }
    }

    /// <summary>
    /// Tells the tenant (and the staff member who started a pay-on-behalf) what M-Pesa said about a rent prompt: it failed,
    /// or it was paid and the receipt is still on its way. Forced: in-app, push and email, ignoring notification preferences.
    /// Complaint and vacate prompts are told by their own flows. Never throws.
    /// </summary>
    private async Task TellRentPayerAsync(IServiceProvider sp, ShmsDbContext db, string checkout, CancellationToken ct)
    {
        try
        {
            var a = await db.PaymentCheckoutAttempts.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(x => x.CheckoutRequestId == checkout, ct);
            if (a == null) return;
            var p = await db.Payments.IgnoreQueryFilters().AsNoTracking()
                .Include(x => x.Tenant).Include(x => x.House)
                .FirstOrDefaultAsync(x => x.Id == a.PaymentId, ct);
            if (p == null || p.CheckoutRequestId != checkout) return; // an older prompt that a newer one replaced

            var name = $"{p.Tenant?.FirstName} {p.Tenant?.LastName}".Trim();
            if (name.Length == 0) name = "the tenant";
            var outcome = PaymentAttemptOutcome.Describe(a.AttemptStatus, a.ResultCode, a.CreatedAt, DateTime.UtcNow, null, a.ResultDesc);
            var notice = PaymentNoticeText.Build(outcome, a.RequestedAmount - (a.ServiceChargeAmount ?? 0m), $"House {p.House?.HouseNumber}", name);
            if (notice == null) return;
            await new PaymentOutcomeNotifier(db, sp.GetRequiredService<INotificationService>(), sp.GetRequiredService<IEmailService>(), _log)
                .NotifyAsync(p.TenantId, a.InitiatedByUserId, notice, "Payment", p.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Could not tell the payer about prompt {Checkout}", checkout);
        }
    }

    /// <summary>Only prompts this recent are announced; older ones (e.g. from before this rule existed) are marked quietly.</summary>
    private static readonly TimeSpan AnnounceWithin = TimeSpan.FromHours(1);

    /// <summary>
    /// A prompt that expired with no answer from M-Pesa no longer blocks a new one (AttemptStatuses.BlocksNewPrompt), once
    /// M-Pesa has really said it has nothing (or never answered within AttemptStatuses.UnansweredCap). The payer
    /// may have left the screen after being told "we will notify you", so they (and the staff member who sent it) are told once
    /// that it was not confirmed and they can pay again. The attempt is marked in the same conditional update that claims the
    /// notice, so it is sent once even across restarts, and never over a callback or a "paid" answer landing at the same moment.
    /// It stays open and is still asked about in the background until M-Pesa answers.
    /// </summary>
    private async Task TellExpiredUnansweredAsync(CancellationToken ct)
    {
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<ShmsDbContext>();
        var now = DateTime.UtcNow;
        var (openSince, liveSince, _) = AttemptStatuses.BlocksNewPromptSql(now);
        var announceSince = now - AnnounceWithin;
        const string held = CallbackLogMarks.Held, marked = CallbackLogMarks.NoAnswer;
        string unconfirmed = AttemptStatuses.Unconfirmed, processing = AttemptStatuses.Processing;

        // Rent
        var rent = await db.PaymentCheckoutAttempts.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.ProcessedAt == null && a.CreatedAt > openSince && a.CreatedAt <= liveSince
                        && (a.AttemptStatus == processing || a.AttemptStatus == unconfirmed)
                        && (a.ResultDesc == null || (a.ResultDesc != held && a.ResultDesc != marked)))
            .OrderBy(a => a.CreatedAt).Select(a => new { a.CheckoutRequestId, a.CreatedAt, a.Payment!.TenantId }).Take(50).ToListAsync(ct);
        foreach (var a in rent)
        {
            if (!PromptCheckPlan.MayCallUnanswered(_realNoAnswerAfterLife.Contains(a.CheckoutRequestId), now - a.CreatedAt)) continue;
            var n = await db.PaymentCheckoutAttempts.IgnoreQueryFilters()
                .Where(x => x.CheckoutRequestId == a.CheckoutRequestId && x.ProcessedAt == null
                            && (x.AttemptStatus == processing || x.AttemptStatus == unconfirmed)
                            && (x.ResultDesc == null || (x.ResultDesc != held && x.ResultDesc != marked)))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.AttemptStatus, unconfirmed).SetProperty(x => x.ResultDesc, marked), ct);
            if (n == 0 || a.CreatedAt < announceSince) continue;
            // Not if the tenant has already sent a newer prompt: they have moved on.
            if (await db.PaymentCheckoutAttempts.IgnoreQueryFilters().AnyAsync(x => x.Payment!.TenantId == a.TenantId && x.CreatedAt > a.CreatedAt, ct)) continue;
            _log.LogInformation("Prompt {Checkout} expired with no answer from M-Pesa; the payer was told they can pay again", a.CheckoutRequestId);
            await TellRentPayerAsync(sp, db, a.CheckoutRequestId, ct);
        }

        var notifier = new PaymentOutcomeNotifier(db, sp.GetRequiredService<INotificationService>(), sp.GetRequiredService<IEmailService>(), _log);

        // Complaint charges
        var cmp = await db.ComplaintCheckoutAttempts.AsNoTracking()
            .Where(a => a.ProcessedAt == null && a.CreatedAt > openSince && a.CreatedAt <= liveSince
                        && (a.AttemptStatus == processing || a.AttemptStatus == unconfirmed)
                        && (a.ResultDesc == null || (a.ResultDesc != held && a.ResultDesc != marked)))
            .OrderBy(a => a.CreatedAt).Select(a => new { a.CheckoutRequestId, a.CreatedAt, a.ComplaintId, a.Amount, a.PaidBy, a.InitiatedByAdminId }).Take(50).ToListAsync(ct);
        foreach (var a in cmp)
        {
            if (!PromptCheckPlan.MayCallUnanswered(_realNoAnswerAfterLife.Contains(a.CheckoutRequestId), now - a.CreatedAt)) continue;
            var n = await db.ComplaintCheckoutAttempts
                .Where(x => x.CheckoutRequestId == a.CheckoutRequestId && x.ProcessedAt == null
                            && (x.AttemptStatus == processing || x.AttemptStatus == unconfirmed)
                            && (x.ResultDesc == null || (x.ResultDesc != held && x.ResultDesc != marked)))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.AttemptStatus, unconfirmed).SetProperty(x => x.ResultDesc, marked), ct);
            if (n == 0 || a.CreatedAt < announceSince) continue;
            var c = await db.Complaints.AsNoTracking().Where(x => x.Id == a.ComplaintId)
                .Select(x => new { x.TenantId, x.TicketNumber, x.TenantChargePaidAt }).FirstOrDefaultAsync(ct);
            if (c == null || c.TenantChargePaidAt != null) continue;
            var ct2 = await db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == c.TenantId).Select(x => new { x.FirstName, x.LastName }).FirstOrDefaultAsync(ct);
            if (await db.ComplaintCheckoutAttempts.AnyAsync(x => x.ComplaintId == a.ComplaintId && x.CreatedAt > a.CreatedAt, ct)) continue;
            var outcome = PaymentAttemptOutcome.Describe(unconfirmed, null, a.CreatedAt, DateTime.UtcNow, null, marked);
            var notice = PaymentNoticeText.Build(outcome, a.Amount, $"Complaint {c.TicketNumber}", NameOf(ct2?.FirstName, ct2?.LastName));
            if (notice == null) continue;
            _log.LogInformation("Complaint prompt {Checkout} expired with no answer from M-Pesa; the payer was told they can pay again", a.CheckoutRequestId);
            await notifier.NotifyAsync(c.TenantId, a.PaidBy == "Management" ? a.InitiatedByAdminId : null, notice, "Complaint", a.ComplaintId);
        }

        // Vacate settlements
        var vac = await db.VacateCheckoutAttempts.AsNoTracking()
            .Where(a => a.ProcessedAt == null && a.CreatedAt > openSince && a.CreatedAt <= liveSince
                        && (a.AttemptStatus == processing || a.AttemptStatus == unconfirmed)
                        && (a.ResultDesc == null || (a.ResultDesc != held && a.ResultDesc != marked)))
            .OrderBy(a => a.CreatedAt).Select(a => new { a.CheckoutRequestId, a.CreatedAt, a.VacateSettlementId, a.InitiatedByUserId }).Take(50).ToListAsync(ct);
        foreach (var a in vac)
        {
            if (!PromptCheckPlan.MayCallUnanswered(_realNoAnswerAfterLife.Contains(a.CheckoutRequestId), now - a.CreatedAt)) continue;
            var n = await db.VacateCheckoutAttempts
                .Where(x => x.CheckoutRequestId == a.CheckoutRequestId && x.ProcessedAt == null
                            && (x.AttemptStatus == processing || x.AttemptStatus == unconfirmed)
                            && (x.ResultDesc == null || (x.ResultDesc != held && x.ResultDesc != marked)))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.AttemptStatus, unconfirmed).SetProperty(x => x.ResultDesc, marked), ct);
            if (n == 0 || a.CreatedAt < announceSince) continue;
            var st = await db.VacateSettlements.AsNoTracking().Where(x => x.Id == a.VacateSettlementId)
                .Select(x => new { x.TenantId, x.HouseId, x.Amount, x.PaidAt, x.IsVoided }).FirstOrDefaultAsync(ct);
            if (st == null || st.PaidAt != null || st.IsVoided) continue;
            if (await db.VacateCheckoutAttempts.AnyAsync(x => x.VacateSettlementId == a.VacateSettlementId && x.CreatedAt > a.CreatedAt, ct)) continue;
            var house = await db.Houses.IgnoreQueryFilters().AsNoTracking().Where(h => h.Id == st.HouseId).Select(h => h.HouseNumber).FirstOrDefaultAsync(ct);
            var t = await db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == st.TenantId).Select(x => new { x.FirstName, x.LastName }).FirstOrDefaultAsync(ct);
            var outcome = PaymentAttemptOutcome.Describe(unconfirmed, null, a.CreatedAt, DateTime.UtcNow, null, marked);
            var notice = PaymentNoticeText.Build(outcome, st.Amount, $"House {house} vacate settlement", NameOf(t?.FirstName, t?.LastName));
            if (notice == null) continue;
            _log.LogInformation("Vacate prompt {Checkout} expired with no answer from M-Pesa; the payer was told they can pay again", a.CheckoutRequestId);
            await notifier.NotifyAsync(st.TenantId, a.InitiatedByUserId, notice, null, null);
        }
    }

    private static string NameOf(string? first, string? last)
    {
        var name = $"{first} {last}".Trim();
        return name.Length == 0 ? "the tenant" : name;
    }

    /// <summary>Only attempts that are still open are touched, in one conditional update, so a callback that lands at the same moment is never overwritten.</summary>
    private static async Task<bool> MarkPaidAtMpesaAsync(ShmsDbContext db, string checkout, CancellationToken ct)
    {
        const string desc = "M-Pesa confirms this payment was made; the receipt has not reached the app yet";
        var n = await db.PaymentCheckoutAttempts.IgnoreQueryFilters()
            .Where(a => a.CheckoutRequestId == checkout && a.ProcessedAt == null && (a.AttemptStatus == AttemptStatuses.Processing || a.AttemptStatus == AttemptStatuses.Unconfirmed))
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AttemptStatus, AttemptStatuses.PaidAtMpesa).SetProperty(a => a.ResultDesc, desc), ct);
        n += await db.ComplaintCheckoutAttempts
            .Where(a => a.CheckoutRequestId == checkout && a.ProcessedAt == null && (a.AttemptStatus == AttemptStatuses.Processing || a.AttemptStatus == AttemptStatuses.Unconfirmed))
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AttemptStatus, AttemptStatuses.PaidAtMpesa).SetProperty(a => a.ResultDesc, desc), ct);
        n += await db.VacateCheckoutAttempts
            .Where(a => a.CheckoutRequestId == checkout && a.ProcessedAt == null && (a.AttemptStatus == AttemptStatuses.Processing || a.AttemptStatus == AttemptStatuses.Unconfirmed))
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AttemptStatus, AttemptStatuses.PaidAtMpesa).SetProperty(a => a.ResultDesc, desc), ct);
        return n > 0;
    }
}
