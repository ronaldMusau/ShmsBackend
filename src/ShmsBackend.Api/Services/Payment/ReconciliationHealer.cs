using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Controllers;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;

namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// Fixes the reconciliation findings that can be fixed safely, then records them as reconciled by "System (auto)".
///  1. A success callback was received and stored but never applied: it is applied again (the same path a live callback takes,
///     which ignores duplicates) ONLY after M-Pesa's own status check says the prompt was paid. If M-Pesa says it was not paid,
///     the stored callback is marked rejected and is never applied. A callback rejected when it arrived is never replayed.
///  2. A prompt is stuck or has no result, and M-Pesa says it was NOT paid: the prompt is closed as failed.
/// Never changes a payment on a guess: when M-Pesa says "paid" but no callback was stored there is no receipt or amount to apply,
/// so that stays open for the accountant. Only prompts younger than M-Pesa's 3-day lookup window are asked about.
/// </summary>
public class ReconciliationHealer
{
    private static readonly TimeSpan Window = TimeSpan.FromDays(3);

    private readonly ShmsDbContext _db;
    private readonly IMpesaService _mpesa;
    private readonly IPaymentService _payments;
    private readonly ILogger<ReconciliationHealer> _log;

    public ReconciliationHealer(ShmsDbContext db, IMpesaService mpesa, IPaymentService payments, ILogger<ReconciliationHealer> log)
    { _db = db; _mpesa = mpesa; _payments = payments; _log = log; }

    /// <summary>Findings where M-Pesa says the prompt was paid but the app has no callback to apply: a person must record them.</summary>
    public List<ReconciliationController.Issue> PaidAtMpesa { get; } = new();

    /// <summary>Returns the keys of the findings that were fixed and closed.</summary>
    public async Task<HashSet<string>> HealAsync(IEnumerable<ReconciliationController.Issue> open, int maxMpesaQueries = 10)
    {
        var healed = new HashSet<string>();
        var queries = 0;
        var now = DateTime.UtcNow;

        foreach (var i in open.Where(i => i.Type is "SuccessNotApplied" or "StuckPrompt" or "NoResult" && !string.IsNullOrEmpty(i.CheckoutRequestId)))
        {
            if (now - i.At > Window) continue;
            var cid = i.CheckoutRequestId!;
            try
            {
                // 1. replay a stored success callback that was never applied
                // a callback received in the last 2 minutes may still be mid-processing by the live callback; leave it alone
                var settled = now.AddMinutes(-2);
                var stored = await _db.MpesaCallbackLogs
                    .Where(l => l.CheckoutRequestId == cid && l.ResultCode == 0 && !l.Applied && l.ReceivedAt < settled
                                && (l.Error == null || !l.Error.StartsWith(CallbackLogMarks.RejectedPrefix)))
                    .OrderByDescending(l => l.ReceivedAt).FirstOrDefaultAsync();
                // A rent prompt that is no longer its row's newest one is refused by the payment code as a possible duplicate,
                // so it is never replayed here: a person records it from Reconciliation.
                var rentAtt = await _db.PaymentCheckoutAttempts.IgnoreQueryFilters().Include(x => x.Payment).FirstOrDefaultAsync(x => x.CheckoutRequestId == cid);
                var superseded = rentAtt?.Payment != null && rentAtt.Payment.CheckoutRequestId != cid;
                if (stored != null && !superseded)
                {
                    // A stored callback is only a claim. M-Pesa itself must say the prompt was paid before it is applied.
                    if (queries >= maxMpesaQueries) continue; // asked enough this run; the next run asks
                    queries++;
                    if (queries > 1) await Task.Delay(1500); // M-Pesa limits how fast it can be asked
                    var q = await _mpesa.QuerySTKStatusAsync(cid);
                    if (q.ResultDesc == "RATE_LIMITED") { _log.LogWarning("M-Pesa is rate limiting status checks; the rest wait for the next run"); queries = maxMpesaQueries; continue; }
                    var plan = CallbackLogMarks.ReplayPlanFor(q.ResultCode);
                    if (plan == ReplayPlan.Wait) continue; // no definite answer yet
                    if (plan == ReplayPlan.Reject)
                    {
                        stored.Error = CallbackLogMarks.Rejected;
                        await _db.SaveChangesAsync();
                        _log.LogWarning("Stored success callback for {Checkout} rejected: M-Pesa says the prompt was not paid ({Desc})", cid, q.ResultDesc);
                        if (await CloseAttemptAsync(cid, q.ResultCode, q.ResultDesc))
                        {
                            await RecordAsync(i, $"A stored callback said this prompt was paid, but M-Pesa says it was not ({q.ResultDesc}). The callback was rejected and the prompt closed as failed.", $"Not paid: {q.ResultDesc}");
                            healed.Add(i.Key);
                        }
                        continue;
                    }

                    var cb = JsonSerializer.Deserialize<MpesaCallback>(stored.RawJson);
                    if (cb != null)
                    {
                        await _payments.ProcessCallbackAsync(cb);
                        _db.ChangeTracker.Clear();
                        // only call it fixed when the prompt really ended up recorded
                        var done = await _db.PaymentCheckoutAttempts.IgnoreQueryFilters().AnyAsync(x => x.CheckoutRequestId == cid && x.AttemptStatus == "Success")
                                   || await _db.ComplaintCheckoutAttempts.AnyAsync(x => x.CheckoutRequestId == cid && x.AttemptStatus == "Success")
                                   || await _db.VacateCheckoutAttempts.AnyAsync(x => x.CheckoutRequestId == cid && x.AttemptStatus == "Success");
                        if (!done) { _log.LogWarning("Stored callback for {Checkout} could not be applied; left for a person.", cid); continue; }
                        stored = await _db.MpesaCallbackLogs.FirstAsync(l => l.Id == stored.Id);
                        var details = _mpesa.ExtractPaymentDetails(cb);
                        stored.Applied = true; stored.AppliedAt = DateTime.UtcNow; stored.Error = null;
                        await _db.SaveChangesAsync();
                        await RecordAsync(i, "Applied the stored M-Pesa callback again" + (string.IsNullOrEmpty(details.MpesaReceiptNumber) ? "." : $" (receipt {details.MpesaReceiptNumber})."), "Paid");
                        healed.Add(i.Key);
                        continue;
                    }
                }

                // 2. M-Pesa says the prompt was not paid: close it
                if (i.Type is "StuckPrompt" or "NoResult" && queries < maxMpesaQueries)
                {
                    queries++;
                    if (queries > 1) await Task.Delay(1500); // M-Pesa limits how fast it can be asked
                    var r = await _mpesa.QuerySTKStatusAsync(cid);
                    if (r.ResultDesc == "RATE_LIMITED") { _log.LogWarning("M-Pesa is rate limiting status checks; the rest wait for the next run"); queries = maxMpesaQueries; continue; }
                    // 4999 means M-Pesa is still processing it: that is no answer yet, never a failure
                    if (r.ResultCode == "0") PaidAtMpesa.Add(i);
                    if (!string.IsNullOrEmpty(r.ResultCode) && r.ResultCode != "0" && r.ResultCode != "4999")
                    {
                        var closed = await CloseAttemptAsync(cid, r.ResultCode, r.ResultDesc);
                        if (closed)
                        {
                            await RecordAsync(i, $"M-Pesa confirmed this prompt was not paid ({r.ResultDesc}); it was closed as failed.", $"Not paid: {r.ResultDesc}");
                            healed.Add(i.Key);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Auto-reconcile failed for {Checkout}", cid);
                _db.ChangeTracker.Clear();
            }
        }
        return healed;
    }

    /// <summary>
    /// Closes an attempt because M-Pesa itself said it did not go through. One conditional update per table, so an attempt that was
    /// settled (Success) or confirmed paid (PaidAtMpesa) a moment earlier is never overwritten.
    /// </summary>
    public async Task<bool> CloseAttemptAsync(string cid, string code, string desc)
    {
        var status = code == "1032" ? AttemptStatuses.Cancelled : AttemptStatuses.Failed;
        var now = DateTime.UtcNow;
        var n = await _db.PaymentCheckoutAttempts.IgnoreQueryFilters()
            .Where(a => a.CheckoutRequestId == cid && a.AttemptStatus != AttemptStatuses.Success && a.AttemptStatus != AttemptStatuses.PaidAtMpesa)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AttemptStatus, status).SetProperty(a => a.ResultCode, code).SetProperty(a => a.ResultDesc, desc).SetProperty(a => a.ProcessedAt, now));
        if (n > 0) return true;
        n = await _db.ComplaintCheckoutAttempts
            .Where(a => a.CheckoutRequestId == cid && a.AttemptStatus != AttemptStatuses.Success && a.AttemptStatus != AttemptStatuses.PaidAtMpesa)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AttemptStatus, status).SetProperty(a => a.ResultCode, code).SetProperty(a => a.ResultDesc, desc).SetProperty(a => a.ProcessedAt, now));
        if (n > 0) return true;
        n = await _db.VacateCheckoutAttempts
            .Where(a => a.CheckoutRequestId == cid && a.AttemptStatus != AttemptStatuses.Success && a.AttemptStatus != AttemptStatuses.PaidAtMpesa)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AttemptStatus, status).SetProperty(a => a.ResultCode, code).SetProperty(a => a.ResultDesc, desc).SetProperty(a => a.ProcessedAt, now));
        return n > 0;
    }

    private async Task RecordAsync(ReconciliationController.Issue i, string note, string mpesaAnswer)
    {
        if (await _db.ReconciliationReviews.AnyAsync(r => r.IssueKey == i.Key && r.Amount == i.Amount)) return;
        string Cut(string? v, int max) => string.IsNullOrEmpty(v) ? "" : (v.Length <= max ? v : v[..max]);
        _db.ReconciliationReviews.Add(new ReconciliationReview
        {
            IssueKey = Cut(i.Key, 200), IssueType = i.Type, Source = Cut(i.Source, 60), Reference = Cut(i.Reference, 200), Amount = i.Amount,
            Detail = Cut(i.Detail, 1000), IssueAt = i.At, PaymentId = i.PaymentId, TenantId = i.TenantId, TenantName = Cut(i.TenantName, 150) is { Length: > 0 } n ? n : null,
            House = Cut(i.House, 60) is { Length: > 0 } h ? h : null, CheckoutRequestId = Cut(i.CheckoutRequestId, 100) is { Length: > 0 } c ? c : null,
            Outcome = "Verified", Note = "Auto-reconciled: " + Cut(note, 960), MpesaAnswer = Cut(mpesaAnswer, 500),
            ReviewedByName = "System (auto)", ReviewedByRole = "System", ReviewedAt = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();
    }
}

/// <summary>What reconciliation does with a stored success callback, given M-Pesa's own status answer.</summary>
public enum ReplayPlan { Replay, Reject, Wait }

/// <summary>Marks on stored M-Pesa callbacks (MpesaCallbackLog.Error).</summary>
public static class CallbackLogMarks
{
    public const string RejectedPrefix = "Rejected:";
    /// <summary>M-Pesa's status check said the prompt was not paid: the callback is never applied, by anyone.</summary>
    public const string Rejected = "Rejected: M-Pesa's status check says this prompt was not paid. Never applied.";

    public static bool IsRejected(string? error) => error != null && error.StartsWith(RejectedPrefix, StringComparison.Ordinal);

    public const string HeldPrefix = "Held:";
    /// <summary>M-Pesa's status check gave no answer when the callback arrived: nothing was applied; it waits for M-Pesa to confirm.</summary>
    public const string Held = "Held: M-Pesa's status check gave no answer when this arrived. Applied only after M-Pesa confirms it was paid.";

    public static bool IsHeld(string? error) => error != null && error.StartsWith(HeldPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Set on an attempt whose prompt expired with no answer from M-Pesa, once the payer has been told they may pay again.
    /// It no longer blocks a new prompt; it is still asked about in the background until M-Pesa answers.
    /// </summary>
    public const string NoAnswer = "No answer: the prompt expired without an answer from M-Pesa. The payer was told they may pay again.";

    /// <summary>
    /// "0" = paid: replay. No answer, or 4999 (still processing): wait for the next run. Any other code = M-Pesa says not paid: reject.
    /// </summary>
    public static ReplayPlan ReplayPlanFor(string? statusCode) => statusCode switch
    {
        "0" => ReplayPlan.Replay,
        null or "" or "4999" => ReplayPlan.Wait,
        _ => ReplayPlan.Reject
    };
}
