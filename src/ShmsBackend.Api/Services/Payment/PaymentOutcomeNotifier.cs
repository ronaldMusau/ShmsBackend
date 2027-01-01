using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Data.Context;

namespace ShmsBackend.Api.Services.Payment;

/// <summary>What a person is told when an M-Pesa attempt reaches a point worth telling them about.</summary>
/// <param name="Subject">Email subject and a short title.</param>
/// <param name="TenantMessage">Written to the person who owns the payment.</param>
/// <param name="StaffMessage">Written to the staff member who started it for the tenant (pay on behalf). Contains the tenant's name.</param>
/// <param name="SendEmail">Email only for outcomes that matter (money received, M-Pesa confirmed but the receipt is missing, a double charge). A cancel or a failed attempt is in-app and push only.</param>
/// <param name="OpensRecord">True only when money arrived: tapping the notice opens that payment. A failed, cancelled, expired
/// or unanswered prompt paid nothing, so its notice opens nothing (Ronald, 1 Jan 2027).</param>
public record PaymentNotice(string Subject, string TenantMessage, string StaffMessage, bool SendEmail = true, bool OpensRecord = true);

/// <summary>
/// Turns an attempt outcome into the words people are sent. Only outcomes that need the person's attention produce a notice:
/// money received, M-Pesa confirming a payment whose receipt is still on its way, or M-Pesa itself saying the payment failed.
/// "Still waiting" and "we are confirming" produce nothing, because the screen already shows them and they are not an answer.
/// </summary>
public static class PaymentNoticeText
{
    public static PaymentNotice? Build(AttemptOutcome outcome, decimal? amount, string label, string tenantName)
    {
        var amountPart = amount is > 0 ? $" Amount: KES {amount.Value:N0}." : string.Empty;

        switch (outcome.Kind)
        {
            case AttemptOutcomeKind.Paid:
                return new PaymentNotice(
                    $"Payment received - {label}",
                    $"{outcome.Message}{amountPart} ({label})",
                    $"{tenantName}: {outcome.Message}{amountPart} ({label})",
                    SendEmail: true);

            case AttemptOutcomeKind.PaidAwaitingReceipt:
                return new PaymentNotice(
                    $"M-Pesa confirmed your payment - {label}",
                    $"{outcome.Message} ({label})",
                    $"M-Pesa confirms the payment for {tenantName} was made. The receipt has not reached the app yet; the accountants have been alerted. Do not send another prompt. ({label})",
                    SendEmail: true);

            case AttemptOutcomeKind.InsufficientFunds:
            case AttemptOutcomeKind.WrongPin:
            case AttemptOutcomeKind.Cancelled:
            case AttemptOutcomeKind.Expired:
            case AttemptOutcomeKind.Failed:
                return new PaymentNotice(
                    $"Payment did not go through - {label}",
                    $"{outcome.Message} ({label})",
                    // Staff get the real reason, worded about the tenant (the same words as their payment screen).
                    $"{tenantName}: {PaymentAttemptOutcome.ForStaff(outcome).Message} ({label})",
                    SendEmail: false, OpensRecord: false);

            case AttemptOutcomeKind.NoAnswer:
                // The prompt expired with no word from M-Pesa: the payer may have left the screen, so they are told they can pay
                // again. In-app and push only, like a failed attempt; it never says that no money was taken.
                return new PaymentNotice(
                    $"Payment not confirmed - {label}",
                    $"{outcome.Message}{amountPart} ({label})",
                    $"{tenantName}: {PaymentAttemptOutcome.ForStaff(outcome).Message}{amountPart} ({label})",
                    SendEmail: false, OpensRecord: false);

            default:
                return null;
        }
    }
}

public interface IPaymentOutcomeNotifier
{
    /// <summary>Sends the notice to the tenant and, when given, to the staff member who started the payment. Never throws.</summary>
    Task NotifyAsync(Guid tenantId, Guid? staffUserId, PaymentNotice notice, string? entityType, Guid? entityId);
}

/// <summary>
/// Delivers a notice by in-app message, push and email to the tenant, and to the staff member who started a pay-on-behalf.
/// It ignores notification preferences on purpose: a payment outcome is not something a person may switch off.
/// A failure to reach one person or one channel is logged and never stops the others, and never fails the payment flow that called it.
/// </summary>
public class PaymentOutcomeNotifier : IPaymentOutcomeNotifier
{
    private readonly ShmsDbContext _db;
    private readonly INotificationService _notify;
    private readonly IEmailService _email;
    private readonly ILogger _log;

    public PaymentOutcomeNotifier(ShmsDbContext db, INotificationService notify, IEmailService email, ILogger log)
    {
        _db = db;
        _notify = notify;
        _email = email;
        _log = log;
    }

    public async Task NotifyAsync(Guid tenantId, Guid? staffUserId, PaymentNotice notice, string? entityType, Guid? entityId)
    {
        try
        {
            var tenant = await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
                .Where(t => t.Id == tenantId)
                .Select(t => new { t.Email, t.FirstName })
                .FirstOrDefaultAsync();
            if (tenant != null)
                await DeliverAsync(tenantId.ToString(), tenant.Email, tenant.FirstName, notice, notice.TenantMessage, entityType, entityId);
            else
                _log.LogWarning("Payment notice not sent: tenant {TenantId} was not found", tenantId);

            if (staffUserId.HasValue && staffUserId.Value != tenantId)
            {
                // Office staff are in Admins; agents sign in as portal users.
                var staff = await _db.Admins.IgnoreQueryFilters().AsNoTracking()
                    .Where(a => a.Id == staffUserId.Value)
                    .Select(a => new { a.Email, a.FirstName })
                    .FirstOrDefaultAsync()
                    ?? await _db.PortalUsers.IgnoreQueryFilters().AsNoTracking()
                    .Where(a => a.Id == staffUserId.Value)
                    .Select(a => new { a.Email, a.FirstName })
                    .FirstOrDefaultAsync();
                if (staff != null)
                    await DeliverAsync(staffUserId.Value.ToString(), staff.Email, staff.FirstName, notice, notice.StaffMessage, entityType, entityId);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not send the payment notice for tenant {TenantId}", tenantId);
        }
    }

    private async Task DeliverAsync(string userId, string email, string firstName, PaymentNotice notice, string message, string? entityType, Guid? entityId)
    {
        // A rent prompt that paid nothing has no payment to open. A failed complaint charge or moving-out settlement still
        // opens its complaint or moving-out page, which is where the person pays again.
        var opens = notice.OpensRecord || !string.Equals(entityType, "Payment", StringComparison.OrdinalIgnoreCase);
        try
        {
            await _notify.SendForcedToUserAsync(userId, message, "payment",
                opens ? entityType : null, opens ? entityId?.ToString() : null);
        }
        catch (Exception ex) { _log.LogError(ex, "In-app/push payment notice to {UserId} failed", userId); }

        if (!notice.SendEmail || string.IsNullOrWhiteSpace(email)) return;
        try { await _email.SendPaymentOutcomeEmailAsync(email, firstName, notice.Subject, message); }
        catch (Exception ex) { _log.LogError(ex, "Email payment notice to {UserId} failed", userId); }
    }
}
