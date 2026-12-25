using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Services.Payment;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities.Portal;

namespace ShmsBackend.Api.Helpers;

/// <summary>
/// Shared rules + STK-push plumbing for the "tenant pays for a tenant-billed complaint" flow. Payments here are
/// platform-only: never exposed to the landlord and never distributed to one.
/// </summary>
public static class ComplaintChargeHelper
{
    /// <summary>The refusal given while an earlier prompt is still being confirmed. Screens show it without a Retry button.</summary>
    public const string StillConfirmingMessage =
        "A payment for this complaint is still being confirmed with M-Pesa. Do not send another prompt. Check Reconciliation if it stays unresolved.";

    public static bool IsTenantBilled(Complaint c) => c.IsBillable == true && c.BillableTarget == "Tenant";

    public static bool HasChargeAmount(Complaint c) => (c.BillableAmount ?? 0m) > 0m;

    /// <summary>The tenant has accepted and still owes a charge.</summary>
    public static bool IsChargeOutstanding(Complaint c) =>
        IsTenantBilled(c) && c.Status == "Approved" && c.TenantChargeDecision == "Accepted"
        && HasChargeAmount(c) && c.TenantChargePaidAt == null;

    /// <summary>True when escalation to an agent is allowed for a tenant-billed ticket.</summary>
    public static bool ChargeSettledForEscalation(Complaint c) =>
        !IsTenantBilled(c)
        || (c.TenantChargeDecision == "Accepted" && (!HasChargeAmount(c) || c.TenantChargePaidAt != null));

    public static async Task<(ComplaintCheckoutAttempt? Attempt, string? Error)> StartAsync(
        ShmsDbContext ctx, IMpesaService mpesa, Complaint complaint, string phone, string paidBy, Guid? adminId)
    {
        if (!IsChargeOutstanding(complaint))
            return (null, "There is no outstanding charge on this complaint.");
        if (string.IsNullOrWhiteSpace(phone))
            return (null, "A phone number is required.");

        // One prompt at a time per complaint. The lock makes the check and the new attempt one step, so a double click or a
        // second staff member cannot send two prompts. The charge is re-read inside the lock in case it was just paid.
        using var chargeLock = await TenantPaymentLock.AcquireAsync(complaint.Id);
        await ctx.Entry(complaint).ReloadAsync();
        if (!IsChargeOutstanding(complaint))
            return (null, "There is no outstanding charge on this complaint.");

        // A prompt that may still be paid, or that shows a sign of payment, blocks a new one: a second prompt could charge twice.
        // One with no answer stops blocking once M-Pesa has really said it has nothing (AttemptStatuses.BlocksNewPrompt).
        var (openSince, liveSince, askedSince) = AttemptStatuses.BlocksNewPromptSql(DateTime.UtcNow);
        var inFlight = await ctx.ComplaintCheckoutAttempts
            .AnyAsync(a => a.ComplaintId == complaint.Id && a.ProcessedAt == null && a.CreatedAt > openSince
                           && (a.AttemptStatus == AttemptStatuses.PaidAtMpesa
                               || (a.AttemptStatus == AttemptStatuses.Unconfirmed && a.ResultDesc == CallbackLogMarks.Held)
                               || ((a.AttemptStatus == AttemptStatuses.Processing || a.AttemptStatus == AttemptStatuses.Unconfirmed)
                                   && (a.CreatedAt > liveSince || (a.CreatedAt > askedSince && (a.ResultDesc == null || a.ResultDesc != CallbackLogMarks.NoAnswer))))));
        if (inFlight)
            return (null, StillConfirmingMessage);

        var amount = complaint.BillableAmount!.Value;
        var serviceCharge = await ServiceChargeLookup.ForRentAsync(ctx, amount);
        STKPushResponse stk;
        try
        {
            stk = await mpesa.InitiateSTKPushAsync(new STKPushRequest
            {
                PhoneNumber = phone,
                Amount = amount + serviceCharge,   // tenant pays the fix + platform service charge
                AccountReference = $"CMP-{complaint.TicketNumber}",
                TransactionDesc = "Complaint fix",
                TenantId = complaint.TenantId.ToString(),
                HouseId = complaint.HouseId.ToString()
            });
        }
        catch (Exception ex) { return (null, ex.Message); }

        var attempt = new ComplaintCheckoutAttempt
        {
            ComplaintId = complaint.Id,
            Amount = amount,
            ServiceChargeAmount = serviceCharge,
            PhoneNumber = phone,
            PaidBy = paidBy,
            InitiatedByAdminId = adminId,
            CheckoutRequestId = stk.CheckoutRequestID,
            AttemptStatus = "Processing"
        };
        ctx.ComplaintCheckoutAttempts.Add(attempt);
        await ctx.SaveChangesAsync();
        return (attempt, null);
    }
}
