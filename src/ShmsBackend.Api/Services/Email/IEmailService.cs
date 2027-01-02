using ShmsBackend.Api.Models.DTOs.Email;

namespace ShmsBackend.Api.Services.Email;

public interface IEmailService
{
    // ── Always-on transactional / security emails (never preference-gated) ──
    Task<bool> SendOtpEmailAsync(EmailTemplateDto emailData);
    Task<bool> SendWelcomeEmailAsync(string toEmail, string firstName, string temporaryPassword);
    Task<bool> SendPasswordResetEmailAsync(string toEmail, string firstName, string resetLink);
    Task<bool> SendPasswordResetOtpEmailAsync(string toEmail, string firstName, string otp);
    Task<bool> SendEmailVerificationEmailAsync(string toEmail, string firstName, string verificationLink);
    Task<bool> SendPortalVerifyWithPasswordEmailAsync(string toEmail, string firstName, string verificationLink, string temporaryPassword);
    Task<bool> SendConfirmNewEmailAsync(string toEmail, string firstName, string confirmationLink);
    Task<bool> SendExplorerWelcomeEmailAsync(string toEmail, string firstName, string loginUrl);
    Task<bool> SendAccountLockedEmailAsync(string toEmail, string firstName);
    /// <summary>Always sent (security): the one-time link to reset the password of this email's accounts.</summary>
    Task<bool> SendPasswordResetLinkEmailAsync(string toEmail, string firstName, string resetLink);
    /// <summary>Always sent (security): a reset changed these accounts' password; carries the "This wasn't me" link.</summary>
    Task<bool> SendPasswordChangedEmailAsync(string toEmail, string firstName, PasswordChangedEmail details);
    /// <summary>Always sent (security): the person pressed "This wasn't me" and these accounts are now locked.</summary>
    Task<bool> SendAccountsLockedByOwnerEmailAsync(string toEmail, string firstName, IReadOnlyList<string> accounts, string forgotPasswordUrl);
    /// <summary>Always sent (security): staff reset this person's phone app PIN.</summary>
    Task<bool> SendAppPinResetEmailAsync(string toEmail, string firstName, string? userId);
    /// <summary>Always sent (security): a sign-in from a browser or phone this account has never used.</summary>
    Task<bool> SendNewDeviceSignInEmailAsync(string toEmail, string firstName, NewDeviceSignInEmail details, string? userId, bool isPortalUser);
    Task<bool> SendWeeklyPasswordEmailAsync(string toEmail, string firstName, string password);
    Task<bool> SendLoginCodeEmailAsync(string toEmail, string firstName, string code, int validMinutes);
    Task<bool> SendSecurityAlertEmailAsync(string toEmail, string firstName, SecurityAlertEmail alert);
    Task<bool> SendWeeklyClientPasswordEmailAsync(string toEmail, string firstName, string password);
    Task<bool> SendAgreementReadyToSignEmailAsync(string toEmail, string firstName, string roleLabel);
    // Combines SendPortalVerifyWithPasswordEmailAsync + SendAgreementReadyToSignEmailAsync into one
    // email for the tenant-onboarding flow (registration and initial-payment paths). userId/isPortalUser
    // are accepted for signature consistency but intentionally NOT preference-gated — like the two
    // emails it replaces, this carries account-setup credentials and is always-on.
    Task SendAccountReadyEmailAsync(string toEmail, string firstName, string? verificationLink, string? tempPassword, string? userId = null, bool isPortalUser = false);

    // ── Preference-gated emails (optional userId/isPortalUser threads the recipient identity) ──
    Task<bool> SendAccountDeactivatedEmailAsync(string toEmail, string firstName, string? userId = null, bool isPortalUser = false);
    Task<bool> SendAccountReactivatedEmailAsync(string toEmail, string firstName, string? userId = null, bool isPortalUser = false);
    Task<bool> SendAgreementVerifiedEmailAsync(string toEmail, string firstName, string? userId = null, bool isPortalUser = false);
    Task<bool> SendAgreementRejectedEmailAsync(string toEmail, string firstName, string reason, string? userId = null, bool isPortalUser = false);
    Task<bool> SendAgreementReminderEmailAsync(string toEmail, string firstName, string roleLabel, string? userId = null, bool isPortalUser = false, string? attachmentFileName = null, byte[]? attachmentBytes = null);
    Task<bool> SendPaymentReceiptEmailAsync(string toEmail, string firstName, string mpesaReceiptNumber, decimal amount, string houseNumber, string flatName, DateTime paidAt, string? userId = null, bool isPortalUser = false);
    Task<bool> SendItemizedPaymentReceiptEmailAsync(string toEmail, string firstName, string mpesaReceiptNumber, decimal totalAmount, List<(int month, int year, decimal applied)> breakdown, string houseNumber, string flatName, DateTime paidAt, string? userId = null, bool isPortalUser = false);
    Task<bool> SendPaymentReminderEmailAsync(string toEmail, string firstName, decimal amountDue, DateTime dueDate, string houseNumber, string flatName, string? userId = null, bool isPortalUser = false);
    Task<bool> SendPaymentRemindersGroupedEmailAsync(string toEmail, string firstName, List<(string HouseNumber, string FlatName, decimal AmountDue, DateTime DueDate)> items, string? userId = null, bool isPortalUser = false);
    Task<bool> SendPaymentOverdueEmailAsync(string toEmail, string firstName, List<(string MonthLabel, decimal Balance)> breakdown, decimal totalArrears, string houseNumber, string flatName, string? userId = null, bool isPortalUser = false);
    // Combines SendItemizedPaymentReceiptEmailAsync/SendPaymentReceiptEmailAsync with an optional
    // rewards section (only rendered when pointsEarned.HasValue && > 0) into one email.
    Task SendPaymentConfirmationEmailAsync(string toEmail, string firstName, string mpesaReceiptNumber, decimal totalAmount, List<(int month, int year, decimal applied)>? itemizedBreakdown, string houseNumber, string flatName, DateTime paidAt, decimal? pointsEarned, decimal? newPointsBalance, string? userId = null, bool isPortalUser = false);
    Task<bool> SendRentChangeNoticeAsync(string toEmail, string firstName, string houseNumber, decimal newRentFee, int effectiveMonth, int effectiveYear, string? userId = null, bool isPortalUser = false);
    Task SendRentChangeCancelledEmailAsync(string toEmail, string firstName, string houseNumber, decimal cancelledRentFee, int effectiveMonth, int effectiveYear, decimal currentRentFee, string? userId = null, bool isPortalUser = false);
    Task SendRentNowEffectiveEmailAsync(string toEmail, string firstName, string houseNumber, decimal newRentFee, decimal newDepositFee, string? userId = null, bool isPortalUser = false);
    Task<bool> SendRentChangeReminderEmailAsync(string toEmail, string firstName, string houseNumber, decimal newRentFee, int effectiveMonth, int effectiveYear);
    Task SendPointsEarnedEmailAsync(string toEmail, string firstName, decimal pointsEarned, decimal newBalance, string? userId = null, bool isPortalUser = false);
    Task SendPointsRedeemedEmailAsync(string toEmail, string firstName, decimal pointsRedeemed, decimal kesAmount, string redemptionReference, decimal newBalance, string? userId = null, bool isPortalUser = false);
    Task<bool> SendFlatCreatedLandlordEmailAsync(string toEmail, string firstName, string flatName, int houseCount, string? userId = null, bool isPortalUser = false);
    Task<bool> SendFlatAssignedAgentEmailAsync(string toEmail, string firstName, string flatName, string? userId = null, bool isPortalUser = false);
    Task SendComplaintConfirmationEmailAsync(string toEmail, string firstName, string ticketNumber, string complaintTypeName, string? userId = null, bool isPortalUser = false);
    Task SendComplaintManagementAlertEmailAsync(string toEmail, string firstName, string ticketNumber, string complaintTypeName, string tenantName, string houseNumber, string flatName, string? userId = null, bool isPortalUser = false);
    Task SendComplaintClosedEmailAsync(string toEmail, string firstName, string ticketNumber, string resolutionNotes, string? userId = null, bool isPortalUser = false);
    // Always-on: what happened to a payment attempt (received, confirmed by M-Pesa, failed). Never preference-gated.
    Task<bool> SendPaymentOutcomeEmailAsync(string toEmail, string firstName, string subject, string message);
    Task SendComplaintUpdateEmailAsync(string toEmail, string firstName, string ticketNumber, string subject, string message, string? userId = null, bool isPortalUser = false);
    Task SendComplaintEscalatedAgentEmailAsync(string toEmail, string firstName, string ticketNumber, string? userId = null, bool isPortalUser = false);
    Task SendApprovalStepEmailAsync(string toEmail, string firstName, string ticketNumber, int stepOrder, string? userId = null, bool isPortalUser = false);
    Task SendApprovalRejectedEmailAsync(string toEmail, string firstName, string ticketNumber, string rejectionReason, string? userId = null, bool isPortalUser = false);
    Task SendLandlordApprovalNeededEmailAsync(string toEmail, string firstName, string ticketNumber, string? userId = null, bool isPortalUser = false);
    Task SendFlatEditApprovalNeededEmailAsync(string toEmail, string firstName, string flatName, string? userId = null, bool isPortalUser = false);
    Task SendLandlordDecisionEmailAsync(string toEmail, string firstName, string ticketNumber, string decision, string? notes, decimal? amount, string? userId = null, bool isPortalUser = false);
    Task SendFlatEditSubmittedEmailAsync(string toEmail, string firstName, string flatName, string? userId = null, bool isPortalUser = false);
    Task SendDeductionCreatedEmailAsync(string toEmail, string firstName, string ticketNumber, decimal amount, string? description, string? userId = null, bool isPortalUser = false);
    Task SendComplaintOverdueManagementEmailAsync(string toEmail, string firstName, string ticketNumber, int daysOpen, string? userId = null, bool isPortalUser = false);
    Task SendComplaintOverdueAgentEmailAsync(string toEmail, string firstName, string ticketNumber, int daysOpen, string? userId = null, bool isPortalUser = false);
    Task SendComplaintOverdueLandlordEmailAsync(string toEmail, string firstName, string ticketNumber, int daysOpen, string? userId = null, bool isPortalUser = false);
    Task SendComplaintOverdueManagementGroupedEmailAsync(string toEmail, string firstName, List<(string TicketNumber, string TenantName, string HouseNumber, int DaysOpen)> items, string? userId = null, bool isPortalUser = false);
    Task SendComplaintOverdueAgentGroupedEmailAsync(string toEmail, string firstName, List<(string TicketNumber, string TenantName, string HouseNumber, int DaysOpen)> items, string? userId = null, bool isPortalUser = false);
    Task SendComplaintOverdueLandlordGroupedEmailAsync(string toEmail, string firstName, List<(string TicketNumber, string TenantName, string HouseNumber, int DaysOpen)> items, string? userId = null, bool isPortalUser = false);
    Task SendVacateAssignedAgentEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false);
    /// <summary>Moving-out month reminder (2 Jan 2027): <paramref name="monthEnd"/> false = the month has started,
    /// true = the month ends in 14 days and the inspection isn't submitted yet.</summary>
    Task SendMoveOutReminderEmailAsync(string toEmail, string firstName, string tenantName, string houseNumber, string flatName, string monthLabel, bool monthEnd, string? userId = null, bool isPortalUser = false);
    Task SendVacateCancelledAgentEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false);
    Task SendVacateArrearsBlockEmailAsync(string toEmail, string firstName, decimal arrearsAmount, string? userId = null, bool isPortalUser = false);
    Task SendVacateSettlementReversedEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false);
    Task SendVacateApprovedTenantEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false);
    Task SendComplaintRejectedManagementEmailAsync(string toEmail, string firstName, string ticketNumber, string? rejectionNotes, string? userId = null, bool isPortalUser = false);
    Task SendVacateRejectedManagementEmailAsync(string toEmail, string firstName, string houseNumber, string? rejectionNotes, string? userId = null, bool isPortalUser = false);
    Task SendVacateFinalRejectionTenantEmailAsync(string toEmail, string firstName, string houseNumber, string remarks, string? userId = null, bool isPortalUser = false);
    Task SendVacateAppealManagementEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false);
    Task SendVacateAppealDeniedTenantEmailAsync(string toEmail, string firstName, string houseNumber, string? response, string? userId = null, bool isPortalUser = false);
    Task SendVacateSettlementPaidTenantEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false);
    Task SendVacateRefundPaidTenantEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false);
    Task SendVacateSubmittedManagementEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false);
    Task SendVacateCancelledManagementEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false);
    Task SendVacateInspectionSubmittedManagementEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false);
    Task SendVacateClosedManagementEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false);
    Task SendFirstWarningToVacateEmailAsync(string toEmail, string firstName, decimal arrearsAmount, int overdueDays, string? userId = null, bool isPortalUser = false);
    Task SendFinalWarningToVacateEmailAsync(string toEmail, string firstName, decimal arrearsAmount, int overdueDays, string? userId = null, bool isPortalUser = false);
    Task SendForcedVacateNoticeEmailAsync(string toEmail, string firstName, string houseNumber, string reason, int vacateMonth, int vacateYear, string? userId = null, bool isPortalUser = false);
    Task SendSessionRequestAgentEmailAsync(string toEmail, string firstName, string houseNumber, DateTime scheduledAt, string? userId = null, bool isPortalUser = false);
    Task SendSessionConfirmedExplorerEmailAsync(string toEmail, string firstName, string houseNumber, string agentName, string agentPhone, DateTime scheduledAt, string? userId = null, bool isPortalUser = false);
    Task SendSessionDeclinedManagementEmailAsync(string toEmail, string firstName, string houseNumber, string agentName, string? userId = null, bool isPortalUser = false);
    Task SendSessionReassignedExplorerEmailAsync(string toEmail, string firstName, string houseNumber, string agentName, string agentPhone, DateTime scheduledAt, string? userId = null, bool isPortalUser = false);
    Task SendSessionFeedbackPromptEmailAsync(string toEmail, string firstName, string houseNumber, DateTime scheduledAt, string? userId = null, bool isPortalUser = false);
    Task SendSessionFeedbackPromptGroupedEmailAsync(string toEmail, string firstName, List<(string HouseNumber, DateTime ScheduledAt)> items, string? userId = null, bool isPortalUser = false);
    Task SendSessionCapacityAlertEmailAsync(string toEmail, string firstName, string agentName, string scheduledDate, string? userId = null, bool isPortalUser = false, int maxSessionsPerDay = 5);
    Task SendExplorerInterestAgentEmailAsync(string toEmail, string firstName, string houseNumber, string flatName, string availabilityText, string? userId = null, bool isPortalUser = false);
    Task SendExplorerInterestOriginalAgentFyiEmailAsync(string toEmail, string firstName, string houseNumber, string flatName, string currentAgentName, string? userId = null, bool isPortalUser = false);
}

/// <summary>What a security-alert email needs to explain an event in plain words.</summary>
public record SecurityAlertEmail(string EventType, string Severity, string Summary, string? Ip, DateTime WhenUtc);

/// <summary>What the new-device email shows: which device, when, from where, and where to change the password.</summary>
public record PasswordChangedEmail(IReadOnlyList<string> Accounts, DateTime WhenUtc, string DeviceName, string? Ip, string NotMeUrl);

public record NewDeviceSignInEmail(string DeviceName, DateTime WhenUtc, string? Ip, string ChangePasswordUrl);
