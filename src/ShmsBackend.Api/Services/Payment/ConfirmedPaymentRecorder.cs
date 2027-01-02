using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Controllers;
using ShmsBackend.Api.Services.Security;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;

namespace ShmsBackend.Api.Services.Payment;

/// <summary>Who recorded a payment: a staff member with the receipt, or the system after M-Pesa confirmed it twice.</summary>
public record RecordedBy(string? UserId, string Name, string? Role, bool Automatic)
{
    public static readonly RecordedBy Auto = new(null, "Automatic (M-Pesa confirmed)", null, true);
}

public record RecordResult(bool Ok, int Status, string Message, decimal? Amount = null, bool NeedsAmount = false);

/// <summary>
/// Records a payment M-Pesa took but whose callback never reached the app. Used by Reconciliation (a person gives the
/// receipt number) and by the automatic check (M-Pesa confirmed the prompt was paid on two separate checks; the receipt,
/// which M-Pesa's status check never gives, is attached later when it arrives). Either way M-Pesa is asked once more and
/// must confirm, the amount is the one that was prompted, and the payment is applied through the same code a live callback
/// uses. Each recording is listed under Reconciled.
/// </summary>
public class ConfirmedPaymentRecorder
{
    /// <summary>Written on the attempt, so the receipt check and the late-success warnings know the app recorded it.</summary>
    public const string AutoMarker = "Recorded automatically after M-Pesa confirmed it was paid; receipt to follow";
    public const string StaffMarker = "Recorded by staff after M-Pesa confirmed it was paid";

    public static bool IsRecordedByUs(string? resultDesc) =>
        resultDesc == AutoMarker || resultDesc == StaffMarker;

    private readonly ShmsDbContext _db;
    private readonly IMpesaService _mpesa;
    private readonly IPaymentService _payments;
    private readonly ISecurityEventService _events;

    public ConfirmedPaymentRecorder(ShmsDbContext db, IMpesaService mpesa, IPaymentService payments, ISecurityEventService events)
    { _db = db; _mpesa = mpesa; _payments = payments; _events = events; }

    private sealed record MpesaAnswer(string? ResultCode, string? ResultDesc);

    private async Task<MpesaAnswer> QueryAsync(string cid)
    {
        var r = await _mpesa.QuerySTKStatusAsync(cid);
        return new MpesaAnswer(r.ResultCode, r.ResultDesc);
    }

    private static string Cut(string? v, int max) => string.IsNullOrEmpty(v) ? "" : (v.Length <= max ? v : v[..max]);

    /// <param name="mpesaJustSaidPaid">
    /// True only when the caller asked M-Pesa about this prompt moments ago and got a clear "paid" (result 0), as the
    /// automatic check does. Asking again straight away is refused by M-Pesa (HTTP 500), which left paid prompts
    /// unrecorded (26 Dec 2026), so that fresh answer is used instead. Staff recording always asks M-Pesa here.
    /// </param>
    public async Task<RecordResult> RecordAsync(string checkoutRequestId, string? receiptNumber, decimal? amount, RecordedBy by, bool mpesaJustSaidPaid = false)
    {
        var cid = (checkoutRequestId ?? "").Trim();
        var receipt = string.IsNullOrWhiteSpace(receiptNumber) ? null : receiptNumber.Trim().ToUpperInvariant();
        var r = new { Amount = amount };
        if (string.IsNullOrEmpty(cid) || cid.Length > 100 || !cid.All(c => char.IsLetterOrDigit(c) || c is '_' or '-'))
            return new RecordResult(false, 400, "That request id is not valid.");
        if (receipt == null && !by.Automatic)
            return new RecordResult(false, 400, "The M-Pesa receipt number is 10 letters and digits, for example UKAQG1LYYX.");
        if (receipt != null && !System.Text.RegularExpressions.Regex.IsMatch(receipt, "^[A-Z0-9]{10}$"))
            return new RecordResult(false, 400, "The M-Pesa receipt number is 10 letters and digits, for example UKAQG1LYYX.");

        // what was actually prompted, and for which kind of payment
        decimal expected; string phone = "";
        PaymentCheckoutAttempt? rentAttempt = null;
        var rent = await _db.PaymentCheckoutAttempts.IgnoreQueryFilters().Include(a => a.Payment).FirstOrDefaultAsync(a => a.CheckoutRequestId == cid);
        if (rent != null)
        {
            if (rent.AttemptStatus == "Success" || rent.Payment == null) return new RecordResult(false, 400, "This prompt is already recorded as paid.");
            rentAttempt = rent;
            var p = rent.Payment;
            // the amount asked for in THIS prompt: stored on the attempt; older prompts did not store it, so the person recording must state it
            if (rent.RequestedAmount.HasValue) expected = rent.RequestedAmount.Value;
            else if (r.Amount.HasValue && r.Amount.Value > 0) expected = r.Amount.Value;
            else return new RecordResult(false, 400, "This prompt was sent before amounts were kept on it. Enter the amount that was prompted (the KES amount in the M-Pesa message).", NeedsAmount: true);
            phone = p.PhoneNumber ?? "";
        }
        else
        {
            var cmp = await _db.ComplaintCheckoutAttempts.FirstOrDefaultAsync(a => a.CheckoutRequestId == cid);
            if (cmp != null)
            {
                if (cmp.AttemptStatus == "Success") return new RecordResult(false, 400, "This prompt is already recorded as paid.");
                expected = cmp.Amount + (cmp.ServiceChargeAmount ?? 0m); phone = cmp.PhoneNumber;
            }
            else
            {
                var vac = await _db.VacateCheckoutAttempts.FirstOrDefaultAsync(a => a.CheckoutRequestId == cid);
                if (vac == null) return new RecordResult(false, 404, "No payment prompt with that id.");
                if (vac.AttemptStatus == "Success") return new RecordResult(false, 400, "This prompt is already recorded as paid.");
                var st = await _db.VacateSettlements.FirstOrDefaultAsync(s => s.Id == vac.VacateSettlementId);
                if (st == null) return new RecordResult(false, 400, "The settlement for this prompt was not found.");
                expected = st.Amount + (vac.ServiceChargeAmount ?? 0m);
            }
        }
        if (r.Amount.HasValue && Math.Abs(r.Amount.Value - expected) > 0.01m)
            return new RecordResult(false, 400, $"That amount does not match what was prompted (KES {expected:N2}).");

        // An automatic recording takes the receipt from M-Pesa's held success callback when one is kept, so the payment and
        // its notices carry the receipt instead of "receipt to follow" (never its amount: the amount is the one we prompted).
        Guid? heldLogUsed = null;
        if (receipt == null && by.Automatic)
        {
            var heldEarly = await HeldReceiptAsync(_db, cid, _mpesa);
            if (heldEarly != null) { receipt = heldEarly.Value.Receipt; heldLogUsed = heldEarly.Value.LogId; }
        }

        // the receipt must not already belong to another payment
        var used = receipt != null && ( await _db.PaymentApplications.AnyAsync(a => a.MpesaReceiptNumber == receipt)
                || await _db.Payments.IgnoreQueryFilters().AnyAsync(p => p.MpesaReceiptNumber == receipt)
                || await _db.ComplaintCheckoutAttempts.AnyAsync(a => a.MpesaReceiptNumber == receipt)
                || await _db.VacateCheckoutAttempts.AnyAsync(a => a.MpesaReceiptNumber == receipt));
        if (used && heldLogUsed != null) { receipt = null; heldLogUsed = null; used = false; }   // held copy already used elsewhere: record without it
        if (used) return new RecordResult(false, 400, "That receipt number is already recorded on another payment.");

        // M-Pesa itself must confirm the prompt was paid
        var q = mpesaJustSaidPaid && by.Automatic
            ? new MpesaAnswer("0", "Confirmed paid by M-Pesa in the automatic check")
            : await QueryAsync(cid);
        if (q.ResultCode != "0")
            return new RecordResult(false, 400, string.IsNullOrEmpty(q.ResultCode) ? "M-Pesa has no confirmed answer for this prompt, so it cannot be recorded yet." : $"M-Pesa says this prompt was not paid ({q.ResultDesc}).");

        var cb = new MpesaCallback
        {
            Body = new MpesaCallbackBody
            {
                stkCallback = new MpesaStkCallback
                {
                    CheckoutRequestID = cid, ResultCode = 0, ResultDesc = by.Automatic ? AutoMarker : StaffMarker,
                    CallbackMetadata = new MpesaCallbackMetadata
                    {
                        Item = new List<MpesaCallbackItem>
                        {
                            new() { Name = "Amount", Value = System.Text.Json.JsonSerializer.SerializeToElement(expected) },
                            new() { Name = "TransactionDate", Value = System.Text.Json.JsonSerializer.SerializeToElement(DateTime.UtcNow.AddHours(3).ToString("yyyyMMddHHmmss")) },
                            new() { Name = "PhoneNumber", Value = System.Text.Json.JsonSerializer.SerializeToElement(phone) }
                        }
                    }
                }
            }
        };
        // the receipt is left out when M-Pesa's status check (which never gives one) is all we have: it is attached when it arrives
        if (receipt != null)
            cb.Body.stkCallback.CallbackMetadata!.Item.Insert(1, new() { Name = "MpesaReceiptNumber", Value = System.Text.Json.JsonSerializer.SerializeToElement(receipt) });
        _db.MpesaCallbackLogs.Add(new MpesaCallbackLog
        {
            CheckoutRequestId = cid, ResultCode = 0, RawJson = System.Text.Json.JsonSerializer.Serialize(cb),
            Applied = false, Error = Cut(by.Automatic
                ? (receipt != null ? $"Recorded automatically after M-Pesa confirmed it was paid, receipt {receipt} from its callback" : "Recorded automatically after M-Pesa confirmed it was paid (receipt to follow)")
                : $"Recorded by {by.Name} with receipt {receipt}", 500)
        });
        await _db.SaveChangesAsync();

        // A rent row keeps only its newest prompt as "current". When recording an older prompt that was really paid, make it the
        // current one for the moment (with its own charge and amount) so the normal payment code applies it. Never do this while a
        // newer prompt on the same row is still waiting for its PIN.
        if (rentAttempt != null && rentAttempt.Payment != null && rentAttempt.Payment.CheckoutRequestId != cid)
        {
            var pay = rentAttempt.Payment;
            var waiting = await _db.PaymentCheckoutAttempts.IgnoreQueryFilters()
                .AnyAsync(a => a.PaymentId == pay.Id && a.CheckoutRequestId != cid && (a.AttemptStatus == "Processing" || a.AttemptStatus == "Unconfirmed") && a.CreatedAt > DateTime.UtcNow.AddMinutes(-5));
            if (waiting) return new RecordResult(false, 400, "A newer prompt on this payment is still waiting for a PIN. Try again in a few minutes.");
            var charge = rentAttempt.ServiceChargeAmount ?? 0m;
            pay.CheckoutRequestId = cid;
            pay.ServiceChargeAmount = charge;
            pay.RequestedDistributionAmount = expected - charge;
            await _db.SaveChangesAsync();
        }

        await _payments.ProcessCallbackAsync(cb);

        // success is only reported when the prompt really ended up recorded
        _db.ChangeTracker.Clear();
        var recorded = await _db.PaymentCheckoutAttempts.IgnoreQueryFilters().AnyAsync(a => a.CheckoutRequestId == cid && a.AttemptStatus == "Success")
                       || await _db.ComplaintCheckoutAttempts.AnyAsync(a => a.CheckoutRequestId == cid && a.AttemptStatus == "Success")
                       || await _db.VacateCheckoutAttempts.AnyAsync(a => a.CheckoutRequestId == cid && a.AttemptStatus == "Success");
        if (!recorded)
        {
            var failedLog = await _db.MpesaCallbackLogs.Where(l => l.CheckoutRequestId == cid && !l.Applied).OrderByDescending(l => l.ReceivedAt).FirstOrDefaultAsync();
            if (failedLog != null) { failedLog.Error = "Could not be recorded from Reconciliation"; await _db.SaveChangesAsync(); }
            return new RecordResult(false, 409, "The payment could not be recorded. Nothing was changed; check the notification that was sent.");
        }

        var log = await _db.MpesaCallbackLogs.Where(l => l.CheckoutRequestId == cid && !l.Applied).OrderByDescending(l => l.ReceivedAt).FirstOrDefaultAsync();
        if (log != null) { log.Applied = true; log.AppliedAt = DateTime.UtcNow; await _db.SaveChangesAsync(); }

        if (heldLogUsed != null)
        {
            var heldLogEarly = await _db.MpesaCallbackLogs.FirstAsync(l => l.Id == heldLogUsed.Value);
            heldLogEarly.Applied = true; heldLogEarly.AppliedAt = DateTime.UtcNow;
            heldLogEarly.Error = Cut("Receipt taken from this callback after M-Pesa confirmed the prompt was paid", 500);
            await _db.SaveChangesAsync();
        }

        await AddToReconciledAsync(cid, expected, receipt, by);

        // A callback that arrived while M-Pesa's check could not answer was held, not applied. M-Pesa has now confirmed the
        // prompt was paid, so its receipt number is attached (never its amount; the amount above is the one we prompted).
        if (receipt == null)
        {
            var held = await HeldReceiptAsync(_db, cid, _mpesa);
            if (held != null && await AttachLateReceiptAsync(_db, cid, held.Value.Receipt))
            {
                var heldLog = await _db.MpesaCallbackLogs.FirstAsync(l => l.Id == held.Value.LogId);
                heldLog.Applied = true; heldLog.AppliedAt = DateTime.UtcNow; heldLog.Error = Cut("Receipt attached after M-Pesa confirmed the prompt was paid", 500);
                await _db.SaveChangesAsync();
                receipt = held.Value.Receipt;
            }
        }
        await _events.RecordAsync("Payments", "ReconciliationApply", "Warning",
            by.Automatic
                ? $"Prompt {cid} (KES {expected:N2}) was recorded automatically after M-Pesa confirmed twice that it was paid; " + (receipt != null ? $"receipt {receipt} was taken from the held callback." : "the receipt is to follow.")
                : $"{by.Name} recorded M-Pesa receipt {receipt} (KES {expected:N2}) against prompt {cid} after M-Pesa confirmed it was paid.",
            by.UserId, by.Role);
        return new RecordResult(true, 200, receipt != null
            ? $"Payment of KES {expected:N2} recorded with receipt {receipt}."
            : $"Payment of KES {expected:N2} recorded; the M-Pesa receipt is to follow.", expected);
    }

    /// <summary>Lists the recording under Reconciled, so staff can see what was settled, how and by whom.</summary>
    private async Task AddToReconciledAsync(string cid, decimal amount, string? receipt, RecordedBy by)
    {
        try
        {
            Guid? paymentId = null, tenantId = null; string? name = null, house = null; var source = "Rent payment"; var at = DateTime.UtcNow;
            var rent = await _db.PaymentCheckoutAttempts.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(a => a.CheckoutRequestId == cid);
            if (rent != null)
            {
                at = rent.CreatedAt; paymentId = rent.PaymentId;
                var p = await _db.Payments.IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == rent.PaymentId)
                    .Select(x => new { x.TenantId, F = x.Tenant != null ? x.Tenant.FirstName : "", L = x.Tenant != null ? x.Tenant.LastName : "", H = x.House != null ? x.House.HouseNumber : null })
                    .FirstOrDefaultAsync();
                if (p != null) { tenantId = p.TenantId; name = $"{p.F} {p.L}".Trim(); house = p.H; }
            }
            else
            {
                var cmp = await _db.ComplaintCheckoutAttempts.AsNoTracking().Include(a => a.Complaint).FirstOrDefaultAsync(a => a.CheckoutRequestId == cid);
                if (cmp != null) { source = "Complaint charge"; at = cmp.CreatedAt; tenantId = cmp.Complaint?.TenantId; }
                else
                {
                    var vac = await _db.VacateCheckoutAttempts.AsNoTracking().Include(a => a.VacateSettlement).FirstOrDefaultAsync(a => a.CheckoutRequestId == cid);
                    if (vac != null) { source = "Vacate settlement"; at = vac.CreatedAt; tenantId = vac.VacateSettlement?.TenantId; }
                }
                if (tenantId.HasValue)
                {
                    var t = await _db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == tenantId.Value)
                        .Select(x => new { x.FirstName, x.LastName, H = x.House != null ? x.House.HouseNumber : null }).FirstOrDefaultAsync();
                    if (t != null) { name = $"{t.FirstName} {t.LastName}".Trim(); house = t.H; }
                }
            }

            var key = ReconciliationController.KeyOf("Recorded", cid, paymentId, cid);
            if (await _db.ReconciliationReviews.AnyAsync(x => x.IssueKey == key)) return;
            _db.ReconciliationReviews.Add(new ReconciliationReview
            {
                IssueKey = key, IssueType = "PaidAtMpesa", Source = source, Reference = cid, Amount = amount,
                Detail = by.Automatic
                    ? "M-Pesa confirmed this prompt was paid but the callback with the receipt never arrived. It was recorded automatically after a second confirmation."
                    : "M-Pesa confirmed this prompt was paid but the callback with the receipt never arrived. It was recorded with the receipt from the M-Pesa message.",
                IssueAt = at, PaymentId = paymentId, CheckoutRequestId = cid, TenantId = tenantId, TenantName = Cut(name, 200), House = Cut(house, 60),
                Outcome = by.Automatic ? "AutoRecorded" : "Recorded",
                Note = receipt != null ? $"Receipt {receipt}" : "Receipt to follow",
                ReviewedByUserId = by.UserId, ReviewedByName = by.Name, ReviewedByRole = by.Role, ReviewedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
        }
        catch { /* the payment is recorded either way; the Reconciled entry is a convenience */ }
    }

    /// <summary>
    /// A real M-Pesa callback that arrives after the payment was already recorded only fills in the receipt where it is
    /// still missing. Money is never applied twice. Returns true when a receipt was attached.
    /// </summary>
    /// <summary>The receipt number from a held (not rejected, not applied) success callback for this prompt, if one was kept.</summary>
    public static async Task<(Guid LogId, string Receipt)?> HeldReceiptAsync(ShmsDbContext db, string cid, IMpesaService mpesa)
    {
        var logs = await db.MpesaCallbackLogs
            .Where(l => l.CheckoutRequestId == cid && l.ResultCode == 0 && !l.Applied && l.Error != null && l.Error.StartsWith(CallbackLogMarks.HeldPrefix))
            .OrderByDescending(l => l.ReceivedAt).ToListAsync();
        foreach (var l in logs)
        {
            try
            {
                var cb = System.Text.Json.JsonSerializer.Deserialize<MpesaCallback>(l.RawJson);
                var r = cb == null ? null : mpesa.ExtractPaymentDetails(cb).MpesaReceiptNumber?.Trim().ToUpperInvariant();
                if (r != null && System.Text.RegularExpressions.Regex.IsMatch(r, "^[A-Z0-9]{10}$")) return (l.Id, r);
            }
            catch (System.Text.Json.JsonException) { /* a malformed copy is skipped */ }
        }
        return null;
    }

    public static async Task<bool> AttachLateReceiptAsync(ShmsDbContext db, string cid, string? receipt)
    {
        receipt = (receipt ?? "").Trim().ToUpperInvariant();
        if (receipt.Length == 0 || string.IsNullOrEmpty(cid)) return false;

        // never attach a receipt that already belongs to a different prompt
        var usedElsewhere = await db.PaymentApplications.AnyAsync(a => a.MpesaReceiptNumber == receipt && a.CheckoutRequestId != cid)
            || await db.ComplaintCheckoutAttempts.AnyAsync(a => a.MpesaReceiptNumber == receipt && a.CheckoutRequestId != cid)
            || await db.VacateCheckoutAttempts.AnyAsync(a => a.MpesaReceiptNumber == receipt && a.CheckoutRequestId != cid);
        if (usedElsewhere) return false;

        var changed = false;
        var apps = await db.PaymentApplications.Where(a => a.CheckoutRequestId == cid && a.MpesaReceiptNumber == "").ToListAsync();
        foreach (var a in apps) { a.MpesaReceiptNumber = receipt; changed = true; }
        var payIds = await db.PaymentApplications.Where(a => a.CheckoutRequestId == cid).Select(a => a.PaymentId).Distinct().ToListAsync();
        var pays = await db.Payments.IgnoreQueryFilters()
            .Where(p => (payIds.Contains(p.Id) || p.CheckoutRequestId == cid) && (p.MpesaReceiptNumber == null || p.MpesaReceiptNumber == ""))
            .ToListAsync();
        foreach (var p in pays) { p.MpesaReceiptNumber = receipt; changed = true; }

        var cmp = await db.ComplaintCheckoutAttempts.Include(a => a.Complaint).FirstOrDefaultAsync(a => a.CheckoutRequestId == cid);
        if (cmp != null)
        {
            if (string.IsNullOrEmpty(cmp.MpesaReceiptNumber)) { cmp.MpesaReceiptNumber = receipt; changed = true; }
            if (cmp.Complaint != null && string.IsNullOrEmpty(cmp.Complaint.TenantChargeReceipt)) { cmp.Complaint.TenantChargeReceipt = receipt; changed = true; }
        }
        var vac = await db.VacateCheckoutAttempts.FirstOrDefaultAsync(a => a.CheckoutRequestId == cid);
        if (vac != null && string.IsNullOrEmpty(vac.MpesaReceiptNumber)) { vac.MpesaReceiptNumber = receipt; changed = true; }

        if (!changed) return false;
        var review = await db.ReconciliationReviews.FirstOrDefaultAsync(r => r.CheckoutRequestId == cid && r.Outcome == "AutoRecorded");
        if (review != null) review.Note = $"Receipt {receipt} (arrived {DateTime.UtcNow.AddHours(3):dd MMM yyyy, HH:mm})";
        await db.SaveChangesAsync();
        return true;
    }
}
