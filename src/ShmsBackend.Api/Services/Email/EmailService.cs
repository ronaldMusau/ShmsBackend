using ShmsBackend.Api.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShmsBackend.Api.Configuration;
using ShmsBackend.Api.Models.DTOs.Email;
using ShmsBackend.Api.Services.Common;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ShmsBackend.Api.Services.Email;

public class EmailService : IEmailService
{
    private readonly HttpClient _httpClient;
    private readonly ResendEmailOptions _emailOptions;
    private readonly ILogger<EmailService> _logger;
    private readonly IFrontendUrlService _frontendUrlService;
    private readonly INotificationPreferenceService _notificationPreferenceService;
    private readonly ShmsDbContext _context;

    // ── Theme colours (default: gold-dark/dark — mirrors gold-theme.css's :root variables).
    // Instance fields, not const: SetPalette reassigns these per-send once a caller resolves a
    // per-user theme/mode. Any send method that never calls SetPalette keeps these exact defaults,
    // so this is additive — nothing changes for methods not yet wired up.
    private string ColourBg = "#080808";
    private string ColourCard = "#161616";
    private string ColourElevated = "#1e1e1e";
    private string ColourGold = "#D4AF37";
    private string ColourGoldDark = "#AA8C2F";
    private string ColourGoldGlow = "rgba(212,175,55,0.15)";
    private string ColourBorderGold = "rgba(212,175,55,0.25)";
    private string ColourTextPrime = "#FFFFFF";
    private string ColourTextSec = "rgba(255,255,255,0.7)";
    private string ColourTextMuted = "rgba(255,255,255,0.45)";
    private string ColourSuccess = "#10B981";
    private string ColourError = "#EF4444";
    private string ColourTextOnAccent = "#000000";

    // Set once per send, alongside SetPalette — null means "never resolved for this send," which
    // HeaderContent/FooterContent both treat as "render exactly today's hardcoded text."
    private CompanySettings? _company;
    private string? _companyLogoUrl;

    public EmailService(
        IOptions<ResendEmailOptions> emailOptions,
        ILogger<EmailService> logger,
        IHttpClientFactory httpClientFactory,
        IFrontendUrlService frontendUrlService,
        INotificationPreferenceService notificationPreferenceService,
        ShmsDbContext context)
    {
        _emailOptions = emailOptions.Value;
        _logger = logger;
        _frontendUrlService = frontendUrlService;
        _notificationPreferenceService = notificationPreferenceService;
        _context = context;

        _httpClient = httpClientFactory.CreateClient();
        _httpClient.BaseAddress = new Uri("https://api.resend.com");
        _httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _emailOptions.ApiKey);

        _logger.LogDebug("EmailService initialized with FromEmail: {FromEmail}, FromName: {FromName}",
            _emailOptions.FromEmail, _emailOptions.FromName);
    }

    // Looks up the caller's PortalUser.Theme/Mode and resolves the fixed reference palette for it.
    // Admin-side callers (isPortalUser: false) have no Theme/Mode column at all (added to PortalUser
    // only) — they get the default palette immediately, same as an unresolved/never-synced user.
    private async Task<EmailThemePalette> ResolveEmailPaletteAsync(string? userId, bool isPortalUser)
    {
        if (!isPortalUser || string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out var uid))
            return EmailThemeCatalog.Resolve(null, null);

        var user = await _context.PortalUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == uid);
        return EmailThemeCatalog.Resolve(user?.Theme, user?.Mode);
    }

    private void SetPalette(EmailThemePalette palette)
    {
        ColourBg = palette.BgBase;
        ColourCard = palette.BgCard;
        ColourElevated = palette.BgElevated;
        ColourGold = palette.AccentPrimary;
        ColourGoldDark = palette.AccentSecondary;
        ColourTextPrime = palette.TextPrimary;
        ColourTextSec = palette.TextSecondary;
        ColourTextMuted = palette.TextMuted;
        ColourSuccess = palette.Success;
        ColourError = palette.Error;
        ColourTextOnAccent = palette.TextOnAccent;
        ColourGoldGlow = palette.AccentGlow;
        ColourBorderGold = palette.AccentBorder;
    }

    // Mirrors ReportsController.GetOrCreateCompanySettingsAsync's exact query/create-if-missing
    // pattern — same singleton-row logic, not reinvented.
    private async Task<CompanySettings> GetOrCreateCompanySettingsAsync()
    {
        var settings = await _context.CompanySettings.FirstOrDefaultAsync();
        if (settings == null)
        {
            settings = new CompanySettings { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow };
            _context.CompanySettings.Add(settings);
            await _context.SaveChangesAsync();
        }
        return settings;
    }

    private void SetCompanyContext(CompanySettings company)
    {
        _company = company;
        _companyLogoUrl = _frontendUrlService.GetCompanyLogoUrl();
    }

    // ── Public send methods ──────────────────────────────────────────────────

    public async Task<bool> SendOtpEmailAsync(EmailTemplateDto emailData)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending OTP email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(emailData.To));
        return await SendEmail(
            emailData.To,
            emailData.Subject,
            GetOtpEmailTemplate(emailData));
    }

    public async Task<bool> SendWelcomeEmailAsync(string toEmail, string firstName, string temporaryPassword)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending welcome email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Welcome to Romah Estates — Your Account Details",
            GetWelcomeEmailTemplate(firstName, temporaryPassword));
    }

    public async Task<bool> SendPasswordResetEmailAsync(string toEmail, string firstName, string resetLink)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending password reset email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Password Reset Request — Romah Estates",
            GetPasswordResetEmailTemplate(firstName, resetLink));
    }

    public async Task<bool> SendPasswordResetOtpEmailAsync(string toEmail, string firstName, string otp)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending password reset OTP email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Password Reset Code — Romah Estates",
            GetPasswordResetOtpEmailTemplate(firstName, otp));
    }

    public async Task<bool> SendEmailVerificationEmailAsync(string toEmail, string firstName, string verificationLink)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending email verification to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Romah Estates — Verify Your Email Address",
            GetEmailVerificationTemplate(firstName, verificationLink));
    }

    public async Task<bool> SendPortalVerifyWithPasswordEmailAsync(string toEmail, string firstName, string verificationLink, string temporaryPassword)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending portal verify+password email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Romah Estates — Verify Your Email & Get Started",
            GetPortalVerifyWithPasswordTemplate(firstName, verificationLink, temporaryPassword));
    }

    public async Task SendAccountReadyEmailAsync(string toEmail, string firstName, string? verificationLink, string? tempPassword, string? userId = null, bool isPortalUser = false)
    {
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending account-ready email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(
            toEmail,
            "Your Romah Estates Account & Next Steps",
            GetAccountReadyTemplate(firstName, verificationLink, tempPassword));
    }

    public async Task<bool> SendConfirmNewEmailAsync(string toEmail, string firstName, string confirmationLink)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending confirm-new-email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Confirm Your New Email Address — Romah Estates",
            GetConfirmNewEmailTemplate(firstName, confirmationLink));
    }

    public async Task<bool> SendExplorerWelcomeEmailAsync(string toEmail, string firstName, string loginUrl)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending explorer welcome email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Welcome to Romah Estates — You're All Set!",
            GetExplorerWelcomeTemplate(firstName, loginUrl));
    }

    public async Task<bool> SendAccountLockedEmailAsync(string toEmail, string firstName)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending account locked email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Security Alert: Your Account Has Been Locked",
            GetAccountLockedTemplate(firstName));
    }

    public async Task<bool> SendPasswordResetLinkEmailAsync(string toEmail, string firstName, string resetLink)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        // Never log the link: it works as a key until it is used or expires.
        _logger.LogInformation("Sending password reset link email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, "Reset your Romah Estates password", GetPasswordResetLinkTemplate(firstName, resetLink));
    }

    public async Task<bool> SendPasswordChangedEmailAsync(string toEmail, string firstName, PasswordChangedEmail details)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending password changed email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, "Your Romah Estates password was changed", GetPasswordChangedTemplate(firstName, details));
    }

    public async Task<bool> SendAccountsLockedByOwnerEmailAsync(string toEmail, string firstName, IReadOnlyList<string> accounts, string forgotPasswordUrl)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending accounts locked (not me) email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, "Your Romah Estates accounts are locked", GetAccountsLockedByOwnerTemplate(firstName, accounts, forgotPasswordUrl));
    }

    public async Task<bool> SendAppPinResetEmailAsync(string toEmail, string firstName, string? userId)
    {
        var palette = await ResolveEmailPaletteAsync(userId, true);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending app PIN reset email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, "Your Romah app PIN was reset", GetAppPinResetTemplate(firstName));
    }

    public async Task<bool> SendLoginCodeEmailAsync(string toEmail, string firstName, string code, int validMinutes)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        // Never log the code: only that a code email was sent.
        _logger.LogInformation("Sending sign-in code email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Your Romah Estates sign-in code",
            GetLoginCodeTemplate(firstName, code, validMinutes));
    }

    public async Task<bool> SendSecurityAlertEmailAsync(string toEmail, string firstName, SecurityAlertEmail alert)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending security alert email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        var (headline, _) = SecurityAlertText(alert.EventType);
        return await SendEmail(toEmail, $"Security alert: {headline}", GetSecurityAlertTemplate(firstName, alert));
    }

    public async Task<bool> SendWeeklyPasswordEmailAsync(string toEmail, string firstName, string password)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending weekly shared password email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Romah Estates — This Week's Shared Access Password",
            GetWeeklyPasswordTemplate(firstName, password));
    }

    public async Task<bool> SendWeeklyClientPasswordEmailAsync(string toEmail, string firstName, string password)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending weekly client portal support password email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Romah Estates — Client Portal Support Password (This Week)",
            GetWeeklyClientPasswordTemplate(firstName, password));
    }

    public async Task<bool> SendAgreementReadyToSignEmailAsync(string toEmail, string firstName, string roleLabel)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending agreement-ready-to-sign email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Romah Estates — Please Sign Your Agreement",
            GetAgreementReadyToSignTemplate(firstName, roleLabel));
    }

    public async Task<bool> SendAgreementVerifiedEmailAsync(string toEmail, string firstName, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Account")) return false;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending agreement-verified email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Romah Estates — Agreement Verified",
            GetAgreementVerifiedTemplate(firstName));
    }

    public async Task<bool> SendAgreementRejectedEmailAsync(string toEmail, string firstName, string reason, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Account")) return false;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending agreement-rejected email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Romah Estates — Signed Agreement Needs Attention",
            GetAgreementRejectedTemplate(firstName, reason));
    }

    public async Task<bool> SendAgreementReminderEmailAsync(string toEmail, string firstName, string roleLabel, string? userId = null, bool isPortalUser = false, string? attachmentFileName = null, byte[]? attachmentBytes = null)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Account")) return false;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending agreement-reminder email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        var hasAttachment = attachmentBytes != null && attachmentBytes.Length > 0;
        return await SendEmail(
            toEmail,
            "Romah Estates — Reminder: Sign Your Agreement",
            GetAgreementReminderTemplate(firstName, roleLabel, hasAttachment),
            attachmentFileName,
            attachmentBytes);
    }

    public async Task<bool> SendAccountDeactivatedEmailAsync(string toEmail, string firstName, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Account")) return false;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending account deactivation email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Romah Estates — Account Deactivated",
            GetAccountDeactivatedTemplate(firstName));
    }

    public async Task<bool> SendAccountReactivatedEmailAsync(string toEmail, string firstName, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Account")) return false;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending account reactivation email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "Romah Estates — Account Reactivated",
            GetAccountReactivatedTemplate(firstName));
    }

    public async Task<bool> SendPaymentReceiptEmailAsync(string toEmail, string firstName, string mpesaReceiptNumber, decimal amount, string houseNumber, string flatName, DateTime paidAt, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Rent")) return false;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending payment receipt email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, "Payment Receipt — Romah Estates",
            GetPaymentReceiptTemplate(firstName, mpesaReceiptNumber, amount, houseNumber, flatName, paidAt));
    }

    public async Task<bool> SendItemizedPaymentReceiptEmailAsync(string toEmail, string firstName, string mpesaReceiptNumber, decimal totalAmount, List<(int month, int year, decimal applied)> breakdown, string houseNumber, string flatName, DateTime paidAt, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Rent")) return false;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending itemized payment receipt email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, "Payment Receipt — Romah Estates",
            GetItemizedPaymentReceiptTemplate(firstName, mpesaReceiptNumber, totalAmount, breakdown, houseNumber, flatName, paidAt));
    }

    public async Task SendPaymentConfirmationEmailAsync(string toEmail, string firstName, string mpesaReceiptNumber, decimal totalAmount, List<(int month, int year, decimal applied)>? itemizedBreakdown, string houseNumber, string flatName, DateTime paidAt, decimal? pointsEarned, decimal? newPointsBalance, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Rent")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending payment confirmation email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, "Payment Receipt — Romah Estates",
            GetPaymentConfirmationTemplate(firstName, mpesaReceiptNumber, totalAmount, itemizedBreakdown, houseNumber, flatName, paidAt, pointsEarned, newPointsBalance));
    }

    public async Task<bool> SendPaymentReminderEmailAsync(string toEmail, string firstName, decimal amountDue, DateTime dueDate, string houseNumber, string flatName, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Rent")) return false;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending payment reminder email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, "Payment Reminder — Romah Estates",
            GetPaymentReminderTemplate(firstName, amountDue, dueDate, houseNumber, flatName));
    }

    public async Task<bool> SendPaymentRemindersGroupedEmailAsync(string toEmail, string firstName, List<(string HouseNumber, string FlatName, decimal AmountDue, DateTime DueDate)> items, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Rent")) return false;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending grouped payment reminder email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, "Payment Reminder — Romah Estates",
            GetPaymentRemindersGroupedTemplate(firstName, items));
    }

    public async Task<bool> SendPaymentOverdueEmailAsync(string toEmail, string firstName, List<(string MonthLabel, decimal Balance)> breakdown, decimal totalArrears, string houseNumber, string flatName, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Rent")) return false;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending payment overdue email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, "Payment Overdue — Romah Estates",
            GetPaymentOverdueTemplate(firstName, breakdown, totalArrears, houseNumber, flatName));
    }

    public async Task<bool> SendRentChangeNoticeAsync(string toEmail, string firstName, string houseNumber, decimal newRentFee, int effectiveMonth, int effectiveYear, string? userId = null, bool isPortalUser = false)
    {
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending rent change notice to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, "Upcoming Rent Change — Romah Estates",
            GetRentChangeNoticeTemplate(firstName, houseNumber, newRentFee, effectiveMonth, effectiveYear));
    }

    // Sent like SendRentChangeNoticeAsync (no preference check): it retracts that notice, so it has to reach
    // everyone the notice reached.
    public async Task SendRentChangeCancelledEmailAsync(string toEmail, string firstName, string houseNumber, decimal cancelledRentFee, int effectiveMonth, int effectiveYear, decimal currentRentFee, string? userId = null, bool isPortalUser = false)
    {
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending rent change cancelled email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, "Rent Change Cancelled — Romah Estates",
            GetRentChangeCancelledTemplate(firstName, houseNumber, cancelledRentFee, effectiveMonth, effectiveYear, currentRentFee));
    }

    public async Task SendRentNowEffectiveEmailAsync(string toEmail, string firstName, string houseNumber, decimal newRentFee, decimal newDepositFee, string? userId = null, bool isPortalUser = false)
    {
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending rent-now-effective email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, "Your Rent Has Changed — Romah Estates",
            GetRentNowEffectiveTemplate(firstName, houseNumber, newRentFee, newDepositFee));
    }

    public async Task SendPointsEarnedEmailAsync(string toEmail, string firstName, decimal pointsEarned, decimal newBalance, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Rewards")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending points-earned email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, "You Earned Reward Points — Romah Estates",
            GetPointsEarnedTemplate(firstName, pointsEarned, newBalance));
    }

    public async Task SendPointsRedeemedEmailAsync(string toEmail, string firstName, decimal pointsRedeemed, decimal kesAmount, string redemptionReference, decimal newBalance, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Rewards")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending points-redeemed email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, "Points Redeemed — Romah Estates",
            GetPointsRedeemedTemplate(firstName, pointsRedeemed, kesAmount, redemptionReference, newBalance));
    }

    // Always-on: an upcoming rent-change reminder must never be silently muted by a preference
    // toggle, so this skips ShouldSendEmailAsync entirely (same pattern as OTP/account-locked emails).
    public async Task<bool> SendRentChangeReminderEmailAsync(string toEmail, string firstName, string houseNumber, decimal newRentFee, int effectiveMonth, int effectiveYear)
    {
        var palette = await ResolveEmailPaletteAsync(null, false);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending rent change reminder email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, "Reminder: Upcoming Rent Change — Romah Estates",
            GetRentChangeReminderTemplate(firstName, houseNumber, newRentFee, effectiveMonth, effectiveYear));
    }

    public async Task<bool> SendFlatCreatedLandlordEmailAsync(string toEmail, string firstName, string flatName, int houseCount, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return false;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending flat created email to landlord: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, $"Your flat '{flatName}' has been created — Romah Estates",
            GetFlatCreatedLandlordTemplate(firstName, flatName, houseCount));
    }

    public async Task<bool> SendFlatAssignedAgentEmailAsync(string toEmail, string firstName, string flatName, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return false;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending flat assigned email to agent: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(toEmail, "New flat assigned to you — Romah Estates",
            GetFlatAssignedAgentTemplate(firstName, flatName));
    }

    public async Task SendComplaintConfirmationEmailAsync(string toEmail, string firstName, string ticketNumber, string complaintTypeName, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Complaints")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending complaint confirmation email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Complaint Received — {ticketNumber}",
            GetComplaintConfirmationTemplate(firstName, ticketNumber, complaintTypeName));
    }

    public async Task SendComplaintManagementAlertEmailAsync(string toEmail, string firstName, string ticketNumber, string complaintTypeName, string tenantName, string houseNumber, string flatName, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Complaints")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending complaint management alert email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"New Complaint Raised — {ticketNumber}",
            GetComplaintManagementAlertTemplate(firstName, ticketNumber, complaintTypeName, tenantName, houseNumber, flatName));
    }

    public async Task SendComplaintClosedEmailAsync(string toEmail, string firstName, string ticketNumber, string resolutionNotes, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Complaints")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending complaint closed email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Complaint Resolved — {ticketNumber}",
            GetComplaintClosedTemplate(firstName, ticketNumber, resolutionNotes));
    }

    /// <summary>Generic complaint lifecycle email (inspection requested/reported, tenant fix decision, charge paid…).</summary>
    public async Task SendComplaintUpdateEmailAsync(string toEmail, string firstName, string ticketNumber, string subject, string message, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Complaints")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending complaint update email '{Subject}' to: {Email}", subject, ShmsBackend.Api.Common.LogMask.Email(toEmail));
        var safeMessage = System.Net.WebUtility.HtmlEncode(message);
        var inner = $@"
{H2($"Hello {firstName},")}
{Para(safeMessage)}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>TICKET NUMBER</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {ticketNumber}
  </span>
")}
{Para("Open the Romah Estates portal to view the details and take any action needed.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";
        await SendEmail(toEmail, $"{subject} — {ticketNumber}", WrapInLayout($"{subject} — {ticketNumber}", inner));
    }

    public async Task<bool> SendPaymentOutcomeEmailAsync(string toEmail, string firstName, string subject, string message)
    {
        // Always sent: a payment outcome is never switched off by notification preferences.
        SetPalette(await ResolveEmailPaletteAsync(null, false));
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending payment outcome email '{Subject}' to: {Email}", subject, ShmsBackend.Api.Common.LogMask.Email(toEmail));
        var inner = $@"
{H2($"Hello {firstName},")}
{Para(System.Net.WebUtility.HtmlEncode(message))}
{Para("Open the Romah Estates portal to see the details.")}
{Divider()}
{SmallNote("This is an automated message from the Romah Estates Smart Housing Management System.")}";
        return await SendEmail(toEmail, $"Romah Estates - {subject}", WrapInLayout(subject, inner));
    }

    public async Task SendComplaintEscalatedAgentEmailAsync(string toEmail, string firstName, string ticketNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Complaints")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending complaint escalation email to agent: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Complaint Escalated to You — {ticketNumber}",
            GetComplaintEscalatedAgentTemplate(firstName, ticketNumber));
    }

    public async Task SendApprovalStepEmailAsync(string toEmail, string firstName, string ticketNumber, int stepOrder, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Approvals")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending approval-step email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Approval Needed — {ticketNumber}",
            GetApprovalStepTemplate(firstName, ticketNumber, stepOrder));
    }

    public async Task SendApprovalRejectedEmailAsync(string toEmail, string firstName, string ticketNumber, string rejectionReason, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Approvals")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending approval-rejected email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Complaint Sent Back for Revision — {ticketNumber}",
            GetApprovalRejectedTemplate(firstName, ticketNumber, rejectionReason));
    }

    public async Task SendLandlordApprovalNeededEmailAsync(string toEmail, string firstName, string ticketNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Approvals")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending landlord approval-needed email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Your Approval Needed — {ticketNumber}",
            GetLandlordApprovalNeededTemplate(firstName, ticketNumber));
    }

    public async Task SendFlatEditApprovalNeededEmailAsync(string toEmail, string firstName, string flatName, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Approvals")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending flat edit approval-needed email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Your Approval Needed — {flatName}",
            GetFlatEditApprovalNeededTemplate(firstName, flatName));
    }

    public async Task SendLandlordDecisionEmailAsync(string toEmail, string firstName, string ticketNumber, string decision, string? notes, decimal? amount, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Approvals")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending landlord-decision email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Landlord {decision} Complaint {ticketNumber}",
            GetLandlordDecisionTemplate(firstName, ticketNumber, decision, notes, amount));
    }

    public async Task SendFlatEditSubmittedEmailAsync(string toEmail, string firstName, string flatName, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Approvals")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending flat edit submitted email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Flat Edit Submitted — {flatName}",
            GetFlatEditSubmittedTemplate(firstName, flatName));
    }

    public async Task SendDeductionCreatedEmailAsync(string toEmail, string firstName, string ticketNumber, decimal amount, string? description, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Rent")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending deduction created email to landlord: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Deduction Created — {ticketNumber}",
            GetDeductionCreatedTemplate(firstName, ticketNumber, amount, description));
    }

    public async Task SendComplaintOverdueManagementEmailAsync(string toEmail, string firstName, string ticketNumber, int daysOpen, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Complaints")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending overdue complaint reminder email to management: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Overdue Complaint — {ticketNumber}",
            GetComplaintOverdueManagementTemplate(firstName, ticketNumber, daysOpen));
    }

    public async Task SendComplaintOverdueAgentEmailAsync(string toEmail, string firstName, string ticketNumber, int daysOpen, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Complaints")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending overdue complaint reminder email to agent: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Overdue Complaint — Action Required — {ticketNumber}",
            GetComplaintOverdueAgentTemplate(firstName, ticketNumber, daysOpen));
    }

    public async Task SendComplaintOverdueLandlordEmailAsync(string toEmail, string firstName, string ticketNumber, int daysOpen, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Complaints")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending overdue complaint reminder email to landlord: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Complaint Awaiting Your Decision — {ticketNumber}",
            GetComplaintOverdueLandlordTemplate(firstName, ticketNumber, daysOpen));
    }

    public async Task SendComplaintOverdueManagementGroupedEmailAsync(string toEmail, string firstName, List<(string TicketNumber, string TenantName, string HouseNumber, int DaysOpen)> items, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Complaints")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending grouped overdue complaint reminder email to management: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"{items.Count} Overdue Complaint(s) Requiring Attention",
            GetComplaintOverdueManagementGroupedTemplate(firstName, items));
    }

    public async Task SendComplaintOverdueAgentGroupedEmailAsync(string toEmail, string firstName, List<(string TicketNumber, string TenantName, string HouseNumber, int DaysOpen)> items, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Complaints")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending grouped overdue complaint reminder email to agent: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"{items.Count} Overdue Complaint(s) — Action Required",
            GetComplaintOverdueAgentGroupedTemplate(firstName, items));
    }

    public async Task SendComplaintOverdueLandlordGroupedEmailAsync(string toEmail, string firstName, List<(string TicketNumber, string TenantName, string HouseNumber, int DaysOpen)> items, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Complaints")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending grouped overdue complaint reminder email to landlord: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"{items.Count} Complaint(s) Awaiting Your Decision",
            GetComplaintOverdueLandlordGroupedTemplate(firstName, items));
    }

    // ── Preference gating ────────────────────────────────────────────────────

    /// <summary>
    /// Whether an email in <paramref name="group"/> should be sent to this user.
    /// If <paramref name="userId"/> is null/empty (identity not threaded through), always returns true —
    /// we never silently block an email whose recipient wasn't resolved. Otherwise loads the user's
    /// NotificationPreference (all-true when none exists, matching GetOrCreateAsync) and returns
    /// MasterEmailEnabled AND {group}EmailEnabled.
    /// </summary>
    private async Task<bool> ShouldSendEmailAsync(string? userId, bool isPortalUser, string group)
    {
        if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out var uid))
            return true;

        var pref = await _notificationPreferenceService.GetOrCreateAsync(uid, isPortalUser);

        bool Flag(string name) =>
            (bool?)typeof(NotificationPreference).GetProperty($"{name}EmailEnabled")?.GetValue(pref) ?? true;

        return Flag("Master") && Flag(group);
    }

    // ── Shared HTTP helper ───────────────────────────────────────────────────

    private async Task<bool> SendEmail(
        string toEmail,
        string subject,
        string htmlContent,
        string? attachmentFileName = null,
        byte[]? attachmentBytes = null)
    {
        try
        {
            object emailRequest = attachmentBytes != null && attachmentBytes.Length > 0
                ? new
                {
                    from = $"{_emailOptions.FromName} <{_emailOptions.FromEmail}>",
                    to = new[] { toEmail },
                    subject,
                    html = htmlContent,
                    attachments = new[]
                    {
                        new
                        {
                            filename = attachmentFileName ?? "attachment",
                            content = Convert.ToBase64String(attachmentBytes)
                        }
                    }
                }
                : new
                {
                    from = $"{_emailOptions.FromName} <{_emailOptions.FromEmail}>",
                    to = new[] { toEmail },
                    subject,
                    html = htmlContent
                };

            var json = JsonSerializer.Serialize(emailRequest);
            var content = new StringContent(json, Encoding.UTF8, "application/json");
            var response = await _httpClient.PostAsync("/emails", content);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Email sent successfully to {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
                return true;
            }

            var error = await response.Content.ReadAsStringAsync();
            _logger.LogError("Failed to send email to {Email}. Status: {Status}, Error: {Error}",
                ShmsBackend.Api.Common.LogMask.Email(toEmail), response.StatusCode, ShmsBackend.Api.Common.LogMask.Scrub(error));
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception sending email to {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
            return false;
        }
    }

    // ── Shared layout wrapper ────────────────────────────────────────────────

    /// <summary>
    /// Wraps inner HTML in the gold-themed email shell.
    /// All templates call this — one place to update the chrome.
    /// </summary>
    private string WrapInLayout(string title, string innerHtml) => $@"
<!DOCTYPE html>
<html lang='en'>
<head>
  <meta charset='utf-8'>
  <meta name='viewport' content='width=device-width, initial-scale=1.0'>
  <title>{title}</title>
</head>
<body style='margin:0;padding:0;background-color:{ColourBg};font-family:""DM Sans"",Arial,sans-serif;'>
  <table width='100%' cellpadding='0' cellspacing='0'
         style='background-color:{ColourBg};padding:32px 16px;'>
    <tr><td align='center'>

      <!-- Card -->
      <table width='600' cellpadding='0' cellspacing='0'
             style='max-width:600px;width:100%;background-color:{ColourCard};
                    border-radius:14px;overflow:hidden;
                    border:1px solid {ColourBorderGold};'>

        <!-- Header -->
        <tr>
          <td style='background:linear-gradient(135deg,{ColourGold},{ColourGoldDark});
                     padding:28px 32px;text-align:center;'>
            {HeaderContent()}
          </td>
        </tr>

        <!-- Body -->
        <tr>
          <td style='padding:36px 32px;'>
            {innerHtml}
          </td>
        </tr>

        <!-- Footer -->
        <tr>
          <td style='background-color:{ColourElevated};
                     border-top:1px solid {ColourBorderGold};
                     padding:20px 32px;text-align:center;'>
            <p style='color:{ColourTextMuted};margin:0;font-size:12px;line-height:1.6;'>
              {FooterContent()}
            </p>
          </td>
        </tr>

      </table>
    </td></tr>
  </table>
</body>
</html>";

    // Real logo + company name when SetCompanyContext was called for this send AND LogoPath is
    // set; falls back to exactly today's hardcoded emoji+text header otherwise — never a broken
    // <img> tag, and the identity text stays visible even if the recipient's client blocks images.
    private string HeaderContent()
    {
        if (string.IsNullOrWhiteSpace(_company?.LogoPath))
        {
            return $@"<span style='font-family:""Syne"",Arial,sans-serif;font-size:22px;
                         font-weight:700;color:{ColourTextOnAccent};letter-spacing:1px;'>
              🏢 ROMAH ESTATES
            </span>";
        }

        var companyName = string.IsNullOrWhiteSpace(_company!.CompanyName) ? "Romah Estates" : _company.CompanyName;
        return $@"<img src='{_companyLogoUrl}' alt='{companyName}' style='max-height:48px;display:block;margin:0 auto 10px;border:0;'>
            <span style='font-family:""Syne"",Arial,sans-serif;font-size:16px;
                         font-weight:700;color:{ColourTextOnAccent};letter-spacing:1px;'>
              {companyName}
            </span>";
    }

    // Real CompanySettings fields where set, with a per-field fallback so a partially-filled row
    // never leaves a visible gap or "null" text — an entirely unresolved _company reproduces
    // exactly today's generic copyright line.
    private string FooterContent()
    {
        var companyName = string.IsNullOrWhiteSpace(_company?.CompanyName)
            ? "Romah Estates Smart Housing Management System"
            : _company!.CompanyName;

        var detailParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(_company?.Address)) detailParts.Add(_company!.Address!);
        if (!string.IsNullOrWhiteSpace(_company?.Phone)) detailParts.Add(_company!.Phone!);
        if (!string.IsNullOrWhiteSpace(_company?.Email)) detailParts.Add(_company!.Email!);

        var detailsLine = detailParts.Count > 0 ? $"{string.Join(" · ", detailParts)}<br>" : "";

        return $@"© 2026 {companyName}.<br>
              {detailsLine}All rights reserved. This is an automated message — please do not reply.";
    }

    // ── Template helpers ─────────────────────────────────────────────────────

    private string H2(string text) =>
        $"<h2 style='font-family:\"Syne\",Arial,sans-serif;font-size:22px;font-weight:700;" +
        $"color:{ColourTextPrime};margin:0 0 16px 0;'>{text}</h2>";

    private string Para(string text) =>
        $"<p style='color:{ColourTextSec};font-size:15px;line-height:1.7;margin:0 0 16px 0;'>{text}</p>";

    private string GoldBox(string innerHtml) =>
        $"<div style='background-color:{ColourElevated};border:1px solid {ColourBorderGold};" +
        $"border-radius:10px;padding:24px;margin:24px 0;text-align:center;'>" +
        $"{innerHtml}</div>";

    private string GoldButton(string href, string label) =>
        $"<div style='text-align:center;margin:28px 0;'>" +
        $"<a href='{href}' style='background:linear-gradient(135deg,{ColourGold},{ColourGoldDark});" +
        $"color:{ColourTextOnAccent};font-family:\"Syne\",Arial,sans-serif;font-weight:700;font-size:14px;" +
        $"letter-spacing:1px;text-decoration:none;padding:14px 32px;border-radius:10px;" +
        $"display:inline-block;'>{label}</a></div>";

    private string Divider() =>
        $"<hr style='border:none;border-top:1px solid {ColourBorderGold};margin:24px 0;'>";

    private string SmallNote(string text) =>
        $"<p style='color:{ColourTextMuted};font-size:13px;line-height:1.6;margin:0 0 12px 0;'>{text}</p>";

    // ── OTP Template ─────────────────────────────────────────────────────────

    private string GetOtpEmailTemplate(EmailTemplateDto emailData)
    {
        var loginUrl = _frontendUrlService.GetLoginUrl();

        // Copy-button uses a mailto trick to avoid JS (email clients block JS).
        // Instead we show the OTP large + a "select all" affordance note.
        var inner = $@"
{H2($"Hello {emailData.RecipientName},")}
{Para("Use the verification code below to complete your login. This code is time-sensitive — do not share it with anyone.")}

{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;
            text-transform:uppercase;margin:0 0 12px 0;'>Your OTP Code</p>

  <span id='otp' style='display:inline-block;font-family:""Courier New"",monospace;
        font-size:42px;font-weight:700;color:{ColourGold};
        letter-spacing:12px;margin:0 0 16px 0;'>
    {emailData.OtpCode}
  </span>

  <!-- Copy hint — works without JS by using a mailto link that pre-fills the code -->
  <br>
  <a href='mailto:?body={emailData.OtpCode}'
     style='display:inline-block;background:rgba(212,175,55,0.12);
            border:1px solid {ColourBorderGold};border-radius:6px;
            color:{ColourGold};font-size:12px;font-weight:600;
            letter-spacing:0.5px;padding:6px 16px;text-decoration:none;
            margin-top:4px;'>
    📋 Copy Code
  </a>
")}

{Para($"This code will expire in <strong style='color:{ColourGold};'>{emailData.ExpiryMinutes} minutes</strong>.")}
{Divider()}
{SmallNote("If you didn't request this code, please ignore this email. Your account is safe.")}
{SmallNote($"<a href='{loginUrl}' style='color:{ColourGold};'>→ Go to Login</a>")}";

        return WrapInLayout("OTP Verification — Romah Estates", inner);
    }

    // ── Welcome Template ─────────────────────────────────────────────────────

    private string GetWelcomeEmailTemplate(string firstName, string temporaryPassword)
    {
        var loginUrl = _frontendUrlService.GetLoginUrl();

        var inner = $@"
{H2($"Welcome, {firstName}!")}
{Para("Your administrator account on the Romah Estates Smart Housing Management System has been created. Here are your login credentials:")}

{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;
            text-transform:uppercase;margin:0 0 8px 0;'>Temporary Password</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;
               font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {temporaryPassword}
  </span>
")}

{Para($"Please <strong style='color:{ColourGold};'>change your password</strong> immediately after your first login for security.")}
{GoldButton(loginUrl, "LOGIN TO YOUR ACCOUNT")}
{Divider()}
{SmallNote("If you did not expect this email, please contact your system administrator.")}";

        return WrapInLayout("Welcome to Romah Estates", inner);
    }

    // ── Password Reset Template ──────────────────────────────────────────────

    private string GetPasswordResetEmailTemplate(string firstName, string resetLink)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para("We received a request to reset your password for your Romah Estates account. Click the button below to set a new password:")}
{GoldButton(resetLink, "RESET MY PASSWORD")}
{Para($"This link will expire in <strong style='color:{ColourGold};'>1 hour</strong>.")}
{Divider()}
{SmallNote("If you didn't request a password reset, you can safely ignore this email. Your password will remain unchanged.")}";

        return WrapInLayout("Password Reset — Romah Estates", inner);
    }

    // ── Password Reset OTP Template ──────────────────────────────────────────

    private string GetPasswordResetOtpEmailTemplate(string firstName, string otp)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para("We received a request to reset your Romah Estates account password.")}
{Para("Your 6-digit password reset code is:")}
<div style='text-align:center; margin: 32px 0;'>
  <span style='font-size: 2.5rem; font-weight: 700; letter-spacing: 12px; color: {ColourGold};'>{otp}</span>
</div>
{Para($"This code expires in <strong style='color:{ColourGold};'>15 minutes</strong>.")}
{Divider()}
{SmallNote("If you didn't request a password reset, ignore this email. Your password will remain unchanged.")}";

        return WrapInLayout("Password Reset Code — Romah Estates", inner);
    }

    // ── Portal Verify + Password Template ───────────────────────────────────

    private string GetPortalVerifyWithPasswordTemplate(string firstName, string verificationLink, string temporaryPassword)
    {
        var inner = $@"
{H2($"Welcome to Romah Estates, {firstName}!")}
{Para("Your portal account has been created. Verify your email address using the button below and use the temporary password shown here to get started.")}

{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;
            text-transform:uppercase;margin:0 0 8px 0;'>Your Temporary Password</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;
               font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {temporaryPassword}
  </span>
")}

{Para("Click the button below to verify your email. You will be prompted to enter your temporary password and choose a new one.")}
{GoldButton(verificationLink, "VERIFY EMAIL & SET PASSWORD")}
{Para($"This link will expire in <strong style='color:{ColourGold};'>2 weeks</strong>.")}
{Divider()}
{SmallNote("If you did not expect this email, please contact your system administrator.")}";

        return WrapInLayout("Verify Your Email — Romah Estates", inner);
    }

    private string GetAccountReadyTemplate(string firstName, string? verificationLink, string? tempPassword)
    {
        var hasLoginDetails = !string.IsNullOrEmpty(verificationLink) && !string.IsNullOrEmpty(tempPassword);

        var loginSection = hasLoginDetails
            ? $@"
{H2($"Welcome to Romah Estates, {firstName}!")}
{Para("Your portal account has been created. Verify your email address using the button below and use the temporary password shown here to get started.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;
            text-transform:uppercase;margin:0 0 8px 0;'>Your Temporary Password</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;
               font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {tempPassword}
  </span>
")}
{Para("Click the button below to verify your email. You will be prompted to enter your temporary password and choose a new one.")}
{GoldButton(verificationLink!, "VERIFY EMAIL & SET PASSWORD")}
{Para($"This link will expire in <strong style='color:{ColourGold};'>2 weeks</strong>.")}
{Divider()}"
            : $"{H2($"Hello {firstName},")}";

        var inner = $@"
{loginSection}
{H2("Sign Your Tenancy Agreement")}
{Para("As part of your onboarding on Romah Estates, you need to sign your tenancy agreement document.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>WHAT TO DO</p>
  <p style='margin:0;font-size:15px;color:{ColourTextSec};'>Log in to your portal, download the agreement, sign it, and upload the signed copy for verification.</p>
")}
{Divider()}
{SmallNote("If you did not expect this email, please contact your system administrator.")}";

        return WrapInLayout("Your Romah Estates Account & Next Steps", inner);
    }

    // ── Explorer Welcome Template ────────────────────────────────────────────

    private string GetExplorerWelcomeTemplate(string firstName, string loginUrl)
    {
        var inner = $@"
{H2($"Welcome to Romah Estates, {firstName}!")}
{Para($"Your Explorer account has been created successfully on <strong style='color:{ColourGold};'>Romah Estates</strong>.")}
{Para("You can now log in and start exploring available properties.")} 
{GoldButton(loginUrl, "LOG IN TO ROMAH ESTATES")}
{Divider()}
{SmallNote("If you did not create this account, please ignore this email.")}";

        return WrapInLayout("Welcome to Romah Estates", inner);
    }

    // ── Weekly Shared Password Template ───────────────────────────────────

    /// <summary>Plain-words headline and the steps a person should take, per kind of event.</summary>
    private static (string Headline, string[] Steps) SecurityAlertText(string eventType) => eventType switch
    {
        "RecoveryRequested" => ("Someone asked for an authenticator reset",
            new[] { "Contact the person yourself (a phone call is best) and check it really is them.",
                    "If it is them, open the Authenticators tab and press Reset next to their name.",
                    "If it is not them, do nothing. Consider deactivating the account." }),
        "SuperAdminTargeted" => ("Someone is trying to sign in as SuperAdmin",
            new[] { "Check the sign-in activity for the address the attempts came from.",
                    "Block the address on the Blocked IPs tab if you do not recognise it.",
                    "The account is not locked, so you can still sign in normally." }),
        "OtpAccountLocked" or "LoginLockout" => ("A staff account was locked",
            new[] { "Find out whether the person simply forgot their details or someone else is guessing.",
                    "The person must reset their password to get back in." }),
        _ => ("Something needs your attention",
            new[] { "Open Security Alerts and read the full entry.",
                    "Block an address or deactivate an account if it looks like an attack." })
    };

    private string GetSecurityAlertTemplate(string firstName, SecurityAlertEmail alert)
    {
        var (headline, steps) = SecurityAlertText(alert.EventType);
        var urgent = alert.Severity == "Critical";
        var pill = urgent ? "Needs attention now" : "Please review";
        var pillColour = urgent ? "#c0392b" : "#d68910";
        var eat = Eat.From(alert.WhenUtc);
        // Mail apps turn bare email addresses into blue links that vanish on a dark background, so style them ourselves.
        var summary = System.Text.RegularExpressions.Regex.Replace(System.Net.WebUtility.HtmlEncode(alert.Summary),
            @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}",
            m => $"<a href='mailto:{m.Value}' style='color:{ColourGold};text-decoration:underline;'>{m.Value}</a>");
        var ip = string.IsNullOrWhiteSpace(alert.Ip) ? "not recorded" : System.Net.WebUtility.HtmlEncode(alert.Ip);

        string Row(string label, string value) =>
            $"<tr><td style='padding:8px 12px 8px 0;color:{ColourTextMuted};font-size:13px;white-space:nowrap;vertical-align:top;'>{label}</td>" +
            $"<td style='padding:8px 0;color:{ColourTextPrime};font-size:14px;'>{value}</td></tr>";

        var stepList = string.Concat(steps.Select((t, i) =>
            $"<tr><td style='padding:6px 12px 6px 0;color:{ColourGold};font-weight:700;vertical-align:top;'>{i + 1}.</td>" +
            $"<td style='padding:6px 0;color:{ColourTextSec};font-size:15px;line-height:1.6;'>{System.Net.WebUtility.HtmlEncode(t)}</td></tr>"));

        var inner = $@"
<p style='margin:0 0 16px 0;'><span style='display:inline-block;background:{pillColour};color:#ffffff;font-size:12px;font-weight:700;padding:4px 12px;border-radius:20px;'>{pill}</span></p>
{H2(System.Net.WebUtility.HtmlEncode(headline))}
{Para($"Hello {System.Net.WebUtility.HtmlEncode(firstName)}, here is what happened.")}
<div style='background-color:{ColourElevated};border:1px solid {ColourBorderGold};border-radius:10px;padding:16px 20px;margin:0 0 20px 0;'>
  <p style='color:{ColourTextPrime};font-size:15px;line-height:1.6;margin:0 0 12px 0;'>{summary}</p>
  <table role='presentation' cellpadding='0' cellspacing='0' style='border-top:1px solid {ColourBorderGold};width:100%;'>
    {Row("When", $"{eat:dd MMM yyyy, HH:mm} (East Africa Time)")}
    {Row("From address", ip)}
  </table>
</div>
<p style='color:{ColourTextPrime};font-size:15px;font-weight:700;margin:0 0 6px 0;'>What to do</p>
<table role='presentation' cellpadding='0' cellspacing='0'>{stepList}</table>
{GoldButton(_frontendUrlService.GetBaseUrl().TrimEnd('/') + "/staff-portal", "Sign in to Security Alerts")}
{Divider()}
{SmallNote("You receive this because you are a SuperAdmin or Admin. Critical and high security alerts are always sent and cannot be switched off.")}";
        return WrapInLayout("Security alert — Romah Estates", inner);
    }

    private string GetLoginCodeTemplate(string firstName, string code, int validMinutes)
    {
        // The whole code is ONE selectable element, so a double-click or a long-press selects all six digits
        // at once and it can be copied in one go. (Email clients do not run scripts, so a real copy button
        // cannot exist; one solid block of digits is the nearest thing and also lets phones offer autofill.)
        var boxes = $"<span style='display:inline-block;padding:10px 22px;font-family:\"Courier New\",monospace;font-size:34px;" +
                    $"font-weight:700;letter-spacing:10px;color:{ColourGold};background:rgba(255,255,255,0.06);" +
                    $"border:1px solid {ColourGold};border-radius:10px;-webkit-user-select:all;user-select:all;'>{code}</span>";

        var inner = $@"
{H2($"Hello {firstName},")}
{Para("Someone entered your email and password to sign in to the Romah Estates management portal. Enter this code to finish signing in.")}

{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 12px 0;'>Your sign-in code</p>
  <div style='white-space:nowrap;'>{boxes}</div>
  <p style='color:{ColourTextMuted};font-size:12px;margin:14px 0 0 0;'>Double-click (or press and hold) the code to select it, then copy.</p>
")}

{Para($"This code works once and expires in <strong style='color:{ColourGold};'>{validMinutes} minutes</strong>. Romah Estates staff will never ask you for it.")}
{Divider()}
{SmallNote("If this was not you, do not share the code. Someone knows your password, so sign in and change it straight away, or ask an administrator to lock the account.")}";

        return WrapInLayout("Your sign-in code — Romah Estates", inner);
    }

    private string GetWeeklyPasswordTemplate(string firstName, string password)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para("You are subscribed to the Romah Estates weekly shared access password. Use the password below to sign in to the management portal this week, alongside your own email address.")}

{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;
            text-transform:uppercase;margin:0 0 12px 0;'>This Week's Password</p>
  <span style='display:inline-block;font-family:""Courier New"",monospace;
        font-size:22px;font-weight:700;color:{ColourGold};
        letter-spacing:2px;word-break:break-all;'>
    {password}
  </span>
")}

{Para($"This password is valid for <strong style='color:{ColourGold};'>7 days</strong> and is replaced automatically. A new one will be emailed to you when it rotates.")}
{Divider()}
{SmallNote("Keep this password confidential. If you should no longer receive it, ask an administrator to remove you from the subscriber list.")}";

        return WrapInLayout("This Week's Shared Access Password — Romah Estates", inner);
    }

    // ── Weekly Client Portal Support Password Template ────────────────────

    private string GetWeeklyClientPasswordTemplate(string firstName, string password)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para("This is the Romah Estates <strong>Client Portal Support Password</strong> for this week. Support staff can use it — together with a client's email address and account type — to sign into any client portal account (Tenant, Landlord, Agent, or Explorer) to help troubleshoot an issue.")}
{Para($"<strong style='color:{ColourGold};'>This is not the management portal password.</strong> Use it only for assisting client accounts, and only when the client has asked for help.")}

{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;
            text-transform:uppercase;margin:0 0 12px 0;'>This Week's Client Portal Support Password</p>
  <span style='display:inline-block;font-family:""Courier New"",monospace;
        font-size:22px;font-weight:700;color:{ColourGold};
        letter-spacing:2px;word-break:break-all;'>
    {password}
  </span>
")}

{Para($"Valid for <strong style='color:{ColourGold};'>7 days</strong>, then replaced automatically. A new one is emailed to you on rotation.")}
{Divider()}
{SmallNote("Keep this password strictly confidential. To stop receiving it, ask an administrator to remove you from the client-support subscriber list.")}";

        return WrapInLayout("Client Portal Support Password — Romah Estates", inner);
    }

    // ── Agreement Templates ───────────────────────────────────────────────

    private string GetAgreementReadyToSignTemplate(string firstName, string roleLabel)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"As part of your onboarding as a <strong style='color:{ColourGold};'>{roleLabel}</strong> on Romah Estates, you need to sign your agreement document.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>WHAT TO DO</p>
  <p style='margin:0;font-size:15px;color:{ColourTextSec};'>Log in to your portal, download the agreement, sign it, and upload the signed copy for verification.</p>
")}
{Divider()}
{SmallNote("If you did not expect this email, please contact the Romah Estates management team.")}";

        return WrapInLayout("Please Sign Your Agreement — Romah Estates", inner);
    }

    private string GetAgreementVerifiedTemplate(string firstName)
    {
        var inner = $@"
{H2($"Agreement Verified, {firstName}")}
{Para($"Your signed agreement has been reviewed and <strong style='color:{ColourGold};'>verified</strong> by the Romah Estates management team. No further action is needed.")}
{Divider()}
{SmallNote("This is an automated notification from Romah Estates.")}";

        return WrapInLayout("Agreement Verified — Romah Estates", inner);
    }

    private string GetAgreementRejectedTemplate(string firstName, string reason)
    {
        var inner = $@"
{H2($"Action Needed, {firstName}")}
{Para("Your uploaded signed agreement could not be verified and needs to be re-submitted.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>REASON</p>
  <p style='margin:0;font-size:15px;color:{ColourTextSec};'>{reason}</p>
")}
{Para("Please log in to your portal, re-sign the agreement, and upload the corrected signed copy.")}
{Divider()}
{SmallNote("If you have questions, contact the Romah Estates management team.")}";

        return WrapInLayout("Signed Agreement Needs Attention — Romah Estates", inner);
    }

    private string GetAgreementReminderTemplate(string firstName, string roleLabel, bool hasAttachment = false)
    {
        var attachmentLine = hasAttachment
            ? Para("Your agreement is attached to this email for your convenience — sign it and upload the signed copy through your portal.")
            : "";
        var inner = $@"
{H2($"Reminder, {firstName}")}
{Para($"We still need your signed <strong style='color:{ColourGold};'>{roleLabel}</strong> agreement on file. Please log in to your portal, download the agreement, sign it, and upload the signed copy.")}
{attachmentLine}
{Divider()}
{SmallNote("If you have already uploaded it, no action is needed — this reminder may have crossed with your submission.")}";

        return WrapInLayout("Reminder: Sign Your Agreement — Romah Estates", inner);
    }

    // ── Account Locked Template ────────────────────────────────────────────

    public async Task<bool> SendNewDeviceSignInEmailAsync(string toEmail, string firstName, NewDeviceSignInEmail details, string? userId, bool isPortalUser)
    {
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending new-device sign-in email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        return await SendEmail(
            toEmail,
            "New sign-in to your Romah Estates account",
            GetNewDeviceSignInTemplate(firstName, details));
    }

    private string GetNewDeviceSignInTemplate(string firstName, NewDeviceSignInEmail d)
    {
        string Row(string label, string value) =>
            $"<tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>{label}</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>{System.Net.WebUtility.HtmlEncode(value)}</td></tr>";
        var inner = $@"
{H2("New sign-in to your account")}
{Para($"Hello {System.Net.WebUtility.HtmlEncode(firstName)}, your <strong style='color:{ColourGold};'>Romah Estates</strong> account was just signed in on a device it has not used before.")}
{GoldBox($@"
  <table style='width:100%;border-collapse:collapse;'>
    {Row("Device", d.DeviceName)}
    {Row("When", $"{Eat.From(d.WhenUtc):MMMM dd, yyyy HH:mm} (EAT)")}
    {Row("Network address", string.IsNullOrWhiteSpace(d.Ip) ? "not recorded" : d.Ip!)}
  </table>
")}
{Para("If this was you, there is nothing to do.")}
{Para("<strong>If this was not you</strong>, change your password now. Changing it signs your account out on every device.")}
{GoldButton(d.ChangePasswordUrl, "Change my password")}
{Divider()}
{SmallNote("You can see every device signed in to your account, and sign any of them out, in Settings > My Devices.")}";

        return WrapInLayout("New sign-in to your account", inner);
    }

    private string GetAccountLockedTemplate(string firstName)
    {
        var inner = $@"
{H2($"Account Locked, {firstName}")}
{Para($"For your security, your <strong style='color:{ColourGold};'>Romah Estates</strong> account has been locked after several unsuccessful sign-in attempts.")}
{Para("This is an automatic safeguard. If those attempts were not you, no further action is needed beyond resetting your password.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>HOW TO REGAIN ACCESS</p>
  <p style='margin:0;font-size:15px;color:{ColourTextSec};'>On the sign-in page, choose <strong>Forgot Password</strong> and complete a password reset. Once your password has been reset, your account will be unlocked automatically.</p>
")}
{Divider()}
{SmallNote("If you did not try to sign in, we recommend resetting your password as a precaution.")}";

        return WrapInLayout("Security Alert — Account Locked", inner);
    }

    // ── Password reset link (1 Jan 2027) ─────────────────────────────────────

    private string GetPasswordResetLinkTemplate(string firstName, string resetLink)
    {
        var inner = $@"
{H2($"Hello {System.Net.WebUtility.HtmlEncode(firstName)},")}
{Para("We received a request to reset the password of your Romah Estates account. Press the button to choose which accounts to reset and set a new password:")}
{GoldButton(resetLink, "RESET MY PASSWORD")}
{Para("The link works once. If it has expired, ask for a new one on the sign-in page.")}
{Divider()}
{SmallNote("If you did not ask for this, ignore this email. Your password stays the same.")}";
        return WrapInLayout("Password Reset — Romah Estates", inner);
    }

    private string GetPasswordChangedTemplate(string firstName, PasswordChangedEmail d)
    {
        var when = ShmsBackend.Api.Utilities.Eat.From(d.WhenUtc).ToString("d MMM yyyy, h:mm tt");
        var accounts = string.Join(", ", d.Accounts.Select(System.Net.WebUtility.HtmlEncode));
        var inner = $@"
{H2($"Password changed, {System.Net.WebUtility.HtmlEncode(firstName)}")}
{Para("The password of your Romah Estates account was reset, and every device signed in to it was signed out.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>DETAILS</p>
  <p style='margin:0 0 6px 0;font-size:15px;color:{ColourTextSec};'><strong>Accounts:</strong> {accounts}</p>
  <p style='margin:0 0 6px 0;font-size:15px;color:{ColourTextSec};'><strong>When:</strong> {when} (EAT)</p>
  <p style='margin:0;font-size:15px;color:{ColourTextSec};'><strong>Device:</strong> {System.Net.WebUtility.HtmlEncode(d.DeviceName)}</p>
")}
{Para("If this was you, there is nothing more to do.")}
{Para("<strong>If this was not you</strong>, press the button below. We lock these accounts and sign them out everywhere, then you reset your password to open them again.")}
{GoldButton(d.NotMeUrl, "THIS WASN'T ME")}
{Divider()}
{SmallNote("Never share your password or the links we email you with anyone, including Romah Estates staff.")}";
        return WrapInLayout("Password changed — Romah Estates", inner);
    }

    private string GetAccountsLockedByOwnerTemplate(string firstName, IReadOnlyList<string> accounts, string forgotPasswordUrl)
    {
        var list = string.Join(", ", accounts.Select(System.Net.WebUtility.HtmlEncode));
        var inner = $@"
{H2($"Accounts locked, {System.Net.WebUtility.HtmlEncode(firstName)}")}
{Para($"As you asked, these Romah Estates accounts are now locked and signed out on every device: <strong>{list}</strong>.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>TO OPEN THEM AGAIN</p>
  <p style='margin:0;font-size:15px;color:{ColourTextSec};'>Reset your password. Once it is reset, the accounts open again with the new password.</p>
")}
{GoldButton(forgotPasswordUrl, "RESET MY PASSWORD")}
{Divider()}
{SmallNote("If someone else can read your email, change your email password first.")}";
        return WrapInLayout("Accounts locked — Romah Estates", inner);
    }

    // ── App PIN Reset Template ──────────────────────────────────────────────

    private string GetAppPinResetTemplate(string firstName)
    {
        var inner = $@"
{H2($"App PIN reset, {firstName}")}
{Para($"The PIN for your <strong style='color:{ColourGold};'>Romah</strong> phone app was reset by Romah Estates management, and the app was signed out.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>WHAT TO DO</p>
  <p style='margin:0;font-size:15px;color:{ColourTextSec};'>Open the app, sign in with your email and password, then choose a new PIN.</p>
")}
{Divider()}
{SmallNote("If you did not ask for this, contact Romah Estates management and change your password.")}";

        return WrapInLayout("App PIN reset — Romah Estates", inner);
    }

    // ── Account Deactivated Template ────────────────────────────────────────

    private string GetAccountDeactivatedTemplate(string firstName)
    {
        var inner = $@"
{H2($"Account Deactivated, {firstName}")}
{Para($"Your account on <strong style='color:{ColourGold};'>Romah Estates</strong> has been <strong>deactivated</strong> by an administrator.")}
{Para("You will not be able to log in or access any portal features while your account is deactivated.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>NEED HELP?</p>
  <p style='margin:0;font-size:15px;color:{ColourTextSec};'>Please contact the Romah Estates management team to resolve this issue.</p>
")}
{Divider()}
{SmallNote("If you believe this was done in error, please contact your administrator immediately.")}";

        return WrapInLayout("Account Deactivated — Romah Estates", inner);
    }

    // ── Account Reactivated Template ─────────────────────────────────────────

    private string GetAccountReactivatedTemplate(string firstName)
    {
        var inner = $@"
{H2($"Account Reactivated, {firstName}")}
{Para($"Great news! Your account on <strong style='color:{ColourGold};'>Romah Estates</strong> has been <strong>reactivated</strong> by an administrator.")}
{Para("You can now log in and access all your portal features.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>NEXT STEPS</p>
  <p style='margin:0;font-size:15px;color:{ColourTextSec};'>Visit the Romah Estates portal to log in and access your account.</p>
")}
{Divider()}
{SmallNote("If you did not expect this email or have concerns, please contact your administrator.")}";

        return WrapInLayout("Account Reactivated — Romah Estates", inner);
    }

    // ── Email Verification Template ──────────────────────────────────────────

    private string GetEmailVerificationTemplate(string firstName, string verificationLink)
    {
        var loginUrl = _frontendUrlService.GetLoginUrl();

        var inner = $@"
{H2($"Hello {firstName},")}
{Para("An account has been created for you on the <strong style='color:{ColourGold};'>Romah Estates Smart Housing Management System</strong>.")}
{Para("To activate your account and set your password, click the button below:")}
{GoldButton(verificationLink, "VERIFY EMAIL & SET PASSWORD")}

{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:13px;margin:0 0 8px 0;'>What happens next?</p>
  <p style='color:{ColourTextSec};font-size:14px;line-height:1.7;margin:0;'>
    1. Click the button above<br>
    2. Enter your temporary password (sent separately) and choose a new secure password<br>
    3. Log in at <a href='{loginUrl}' style='color:{ColourGold};'>{loginUrl}</a>
  </p>
")}

{Para($"This link will expire in <strong style='color:{ColourGold};'>24 hours</strong>.")}
{Divider()}
{SmallNote("If you didn't expect this email, please ignore it or contact your system administrator.")}";

        return WrapInLayout("Verify Your Email — Romah Estates", inner);
    }

    // ── Confirm New Email Template ──────────────────────────────────────────

    private string GetConfirmNewEmailTemplate(string firstName, string confirmationLink)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"We received a request to change the email address on your <strong style='color:{ColourGold};'>Romah Estates</strong> account to this address.")}
{Para("To confirm this change and start using this email to sign in, click the button below:")}
{GoldButton(confirmationLink, "CONFIRM NEW EMAIL")}
{Para($"This link will expire in <strong style='color:{ColourGold};'>14 days</strong>.")}
{Divider()}
{SmallNote("If you didn't request this change, you can safely ignore this email — your account isn't affected until the new address is confirmed.")}";

        return WrapInLayout("Confirm Your New Email Address — Romah Estates", inner);
    }

    private string GetPaymentReceiptTemplate(string firstName, string mpesaReceiptNumber, decimal amount, string houseNumber, string flatName, DateTime paidAt)
    {
        var inner = $@"
{H2($"Payment Received, {firstName}!")}
{Para($"Your payment for <strong style='color:{ColourGold};'>House {houseNumber}</strong> in {flatName} has been received successfully.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>RECEIPT DETAILS</p>
  <table style='width:100%;border-collapse:collapse;'>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>M-Pesa Receipt</td><td style='color:{ColourGold};font-weight:700;font-size:14px;text-align:right;'>{mpesaReceiptNumber}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Amount Paid</td><td style='color:{ColourTextSec};font-weight:700;font-size:14px;text-align:right;'>KES {amount:N2}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Date</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>{Eat.From(paidAt):MMMM dd, yyyy HH:mm} (EAT)</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Property</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>House {houseNumber}, {flatName}</td></tr>
  </table>
")}
{Divider()}
{SmallNote("Please keep this receipt for your records. If you have any questions, contact your property manager.")}";
        return WrapInLayout("Payment Receipt — Romah Estates", inner);
    }

    private string GetItemizedPaymentReceiptTemplate(string firstName, string mpesaReceiptNumber, decimal totalAmount, List<(int month, int year, decimal applied)> breakdown, string houseNumber, string flatName, DateTime paidAt)
    {
        var rows = string.Join("", breakdown.Select(b =>
            $"<tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>" +
            $"{new DateTime(b.year, b.month, 1):MMMM yyyy}</td>" +
            $"<td style='color:{ColourTextSec};font-weight:600;font-size:14px;text-align:right;'>KES {b.applied:N2}</td></tr>"));

        var inner = $@"
{H2($"Payment Received, {firstName}!")}
{Para($"Your payment for <strong style='color:{ColourGold};'>House {houseNumber}</strong> in {flatName} has been received and applied across the following months:")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 12px 0;'>PAYMENT BREAKDOWN</p>
  <table style='width:100%;border-collapse:collapse;'>
    {rows}
    <tr><td colspan='2'><hr style='border:none;border-top:1px solid {ColourBorderGold};margin:8px 0;'></td></tr>
    <tr>
      <td style='color:{ColourTextSec};font-size:14px;font-weight:700;padding:4px 0;'>Total Paid</td>
      <td style='color:{ColourGold};font-weight:700;font-size:16px;text-align:right;'>KES {totalAmount:N2}</td>
    </tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>M-Pesa Receipt</td><td style='color:{ColourGold};font-weight:700;font-size:14px;text-align:right;'>{mpesaReceiptNumber}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Date</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>{Eat.From(paidAt):MMMM dd, yyyy HH:mm} (EAT)</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Property</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>House {houseNumber}, {flatName}</td></tr>
  </table>
")}
{Divider()}
{SmallNote("Please keep this receipt for your records. If you have any questions, contact your property manager.")}";
        return WrapInLayout("Payment Receipt — Romah Estates", inner);
    }

    private string GetPaymentConfirmationTemplate(string firstName, string mpesaReceiptNumber, decimal totalAmount, List<(int month, int year, decimal applied)>? itemizedBreakdown, string houseNumber, string flatName, DateTime paidAt, decimal? pointsEarned, decimal? newPointsBalance)
    {
        string receiptSection;
        if (itemizedBreakdown != null && itemizedBreakdown.Count > 0)
        {
            var rows = string.Join("", itemizedBreakdown.Select(b =>
                $"<tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>" +
                $"{new DateTime(b.year, b.month, 1):MMMM yyyy}</td>" +
                $"<td style='color:{ColourTextSec};font-weight:600;font-size:14px;text-align:right;'>KES {b.applied:N2}</td></tr>"));

            receiptSection = $@"
{H2($"Payment Received, {firstName}!")}
{Para($"Your payment for <strong style='color:{ColourGold};'>House {houseNumber}</strong> in {flatName} has been received and applied across the following months:")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 12px 0;'>PAYMENT BREAKDOWN</p>
  <table style='width:100%;border-collapse:collapse;'>
    {rows}
    <tr><td colspan='2'><hr style='border:none;border-top:1px solid {ColourBorderGold};margin:8px 0;'></td></tr>
    <tr>
      <td style='color:{ColourTextSec};font-size:14px;font-weight:700;padding:4px 0;'>Total Paid</td>
      <td style='color:{ColourGold};font-weight:700;font-size:16px;text-align:right;'>KES {totalAmount:N2}</td>
    </tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>M-Pesa Receipt</td><td style='color:{ColourGold};font-weight:700;font-size:14px;text-align:right;'>{mpesaReceiptNumber}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Date</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>{Eat.From(paidAt):MMMM dd, yyyy HH:mm} (EAT)</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Property</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>House {houseNumber}, {flatName}</td></tr>
  </table>
")}";
        }
        else
        {
            receiptSection = $@"
{H2($"Payment Received, {firstName}!")}
{Para($"Your payment for <strong style='color:{ColourGold};'>House {houseNumber}</strong> in {flatName} has been received successfully.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>RECEIPT DETAILS</p>
  <table style='width:100%;border-collapse:collapse;'>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>M-Pesa Receipt</td><td style='color:{ColourGold};font-weight:700;font-size:14px;text-align:right;'>{mpesaReceiptNumber}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Amount Paid</td><td style='color:{ColourTextSec};font-weight:700;font-size:14px;text-align:right;'>KES {totalAmount:N2}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Date</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>{Eat.From(paidAt):MMMM dd, yyyy HH:mm} (EAT)</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Property</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>House {houseNumber}, {flatName}</td></tr>
  </table>
")}";
        }

        var rewardsSection = pointsEarned.HasValue && pointsEarned.Value > 0
            ? $@"
{Divider()}
{H2("Rewards")}
{Para($"You've earned <strong style='color:{ColourGold};'>reward points</strong> on this payment.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>POINTS EARNED</p>
  <p style='margin:0;font-size:22px;font-weight:700;color:{ColourGold};'>+{pointsEarned.Value:0.##}</p>
  <p style='margin:8px 0 0;color:{ColourTextMuted};font-size:13px;'>New balance: <strong style='color:{ColourTextSec};'>{(newPointsBalance ?? 0):0.##} points</strong></p>
")}
{Para("Log in to your tenant portal to view your points history or redeem your balance.")}"
            : "";

        var inner = $@"
{receiptSection}
{rewardsSection}
{Divider()}
{SmallNote("Please keep this receipt for your records. If you have any questions, contact your property manager.")}";

        return WrapInLayout("Payment Receipt — Romah Estates", inner);
    }

    private string GetPaymentReminderTemplate(string firstName, decimal amountDue, DateTime dueDate, string houseNumber, string flatName)
    {
        var inner = $@"
{H2($"Payment Reminder, {firstName}")}
{Para($"This is a friendly reminder that your rent payment for <strong style='color:{ColourGold};'>House {houseNumber}</strong> in {flatName} is due soon.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>PAYMENT DUE</p>
  <p style='margin:0;font-size:22px;font-weight:700;color:{ColourGold};'>KES {amountDue:N2}</p>
  <p style='margin:8px 0 0;color:{ColourTextMuted};font-size:13px;'>Due by: <strong style='color:{ColourTextSec};'>{dueDate:MMMM dd, yyyy}</strong></p>
")}
{Para("Please ensure your payment is made on time to avoid overdue charges.")}
{Divider()}
{SmallNote("Log in to the Romah Estates portal to make your payment.")}";
        return WrapInLayout("Payment Reminder — Romah Estates", inner);
    }

    private string GetPaymentRemindersGroupedTemplate(string firstName, List<(string HouseNumber, string FlatName, decimal AmountDue, DateTime DueDate)> items)
    {
        var rows = string.Join("", items.Select(i =>
            $"<tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 8px 4px 0;'>House {i.HouseNumber} — {i.FlatName}</td>" +
            $"<td style='color:{ColourTextMuted};font-size:13px;padding:4px 8px;text-align:right;'>{i.DueDate:MMMM dd, yyyy}</td>" +
            $"<td style='color:{ColourGold};font-weight:700;font-size:14px;text-align:right;padding:4px 0;'>KES {i.AmountDue:N2}</td></tr>"));

        var inner = $@"
{H2($"Payment Reminder, {firstName}")}
{Para($"This is a friendly reminder that the following rent payment{(items.Count == 1 ? " is" : "s are")} due soon.")}
{GoldBox($@"
  <table style='width:100%;border-collapse:collapse;'>
    {rows}
  </table>
")}
{Para("Please ensure your payment is made on time to avoid overdue charges.")}
{Divider()}
{SmallNote("Log in to the Romah Estates portal to make your payment.")}";
        return WrapInLayout("Payment Reminder — Romah Estates", inner);
    }

    private string GetPaymentOverdueTemplate(string firstName, List<(string MonthLabel, decimal Balance)> breakdown, decimal totalArrears, string houseNumber, string flatName)
    {
        var rows = string.Join("", breakdown.Select(b =>
            $"<tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>{b.MonthLabel}</td>" +
            $"<td style='color:#ef4444;font-weight:600;font-size:14px;text-align:right;'>KES {b.Balance:N2}</td></tr>"));

        var inner = $@"
{H2($"Payment Overdue, {firstName}")}
{Para($"Your rent for <strong style='color:{ColourGold};'>House {houseNumber}</strong> in {flatName} has the following overdue balance(s). Please make payment immediately to avoid further action.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 12px 0;'>OVERDUE BREAKDOWN</p>
  <table style='width:100%;border-collapse:collapse;'>
    {rows}
    <tr><td colspan='2'><hr style='border:none;border-top:1px solid {ColourBorderGold};margin:8px 0;'></td></tr>
    <tr>
      <td style='color:{ColourTextSec};font-size:14px;font-weight:700;padding:4px 0;'>Total Overdue</td>
      <td style='color:#ef4444;font-weight:700;font-size:16px;text-align:right;'>KES {totalArrears:N2}</td>
    </tr>
  </table>
")}
{Divider()}
{SmallNote("If you have already made this payment, please ignore this email or contact your property manager.")}";
        return WrapInLayout("Payment Overdue — Romah Estates", inner);
    }

    private string GetRentChangeNoticeTemplate(string firstName, string houseNumber, decimal newRentFee, int effectiveMonth, int effectiveYear)
    {
        var monthName = new DateTime(effectiveYear, effectiveMonth, 1).ToString("MMMM yyyy");
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Please be informed that the rent for <strong style='color:{ColourGold};'>House {houseNumber}</strong> will change to the amount shown below, effective <strong style='color:{ColourGold};'>{monthName}</strong>.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>NEW RENT AMOUNT</p>
  <p style='margin:0;font-size:22px;font-weight:700;color:{ColourGold};'>KES {newRentFee:N2}</p>
  <p style='margin:8px 0 0;color:{ColourTextMuted};font-size:13px;'>Effective from: <strong style='color:{ColourTextSec};'>{monthName}</strong></p>
")}
{Para("If you have any questions regarding this change, please contact your property manager.")}
{Divider()}
{SmallNote("This is an automated notification from Romah Estates Smart Housing Management System.")}";
        return WrapInLayout("Upcoming Rent Change — Romah Estates", inner);
    }

    private string GetRentChangeCancelledTemplate(string firstName, string houseNumber, decimal cancelledRentFee, int effectiveMonth, int effectiveYear, decimal currentRentFee)
    {
        var monthName = new DateTime(effectiveYear, effectiveMonth, 1).ToString("MMMM yyyy");
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"The rent change previously announced for <strong style='color:{ColourGold};'>House {houseNumber}</strong> — KES {cancelledRentFee:N2} from {monthName} — has been <strong style='color:{ColourGold};'>cancelled</strong>. Your rent stays at the amount shown below.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>YOUR RENT REMAINS</p>
  <p style='margin:0;font-size:22px;font-weight:700;color:{ColourGold};'>KES {currentRentFee:N2}</p>
")}
{Para("If you have any questions, please contact your property manager.")}
{Divider()}
{SmallNote("This is an automated notification from Romah Estates Smart Housing Management System.")}";
        return WrapInLayout("Rent Change Cancelled — Romah Estates", inner);
    }

    private string GetRentNowEffectiveTemplate(string firstName, string houseNumber, decimal newRentFee, decimal newDepositFee)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"As previously announced, the rent for <strong style='color:{ColourGold};'>House {houseNumber}</strong> has now taken effect this month.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>NEW RENT AMOUNT</p>
  <p style='margin:0;font-size:22px;font-weight:700;color:{ColourGold};'>KES {newRentFee:N2}</p>
  <p style='margin:12px 0 0;color:{ColourTextMuted};font-size:12px;letter-spacing:1px;'>NEW DEPOSIT AMOUNT</p>
  <p style='margin:0;font-size:18px;font-weight:700;color:{ColourGold};'>KES {newDepositFee:N2}</p>
")}
{Para("If you have any questions regarding this change, please contact your property manager.")}
{Divider()}
{SmallNote("This is an automated notification from Romah Estates Smart Housing Management System.")}";
        return WrapInLayout("Your Rent Has Changed — Romah Estates", inner);
    }

    private string GetRentChangeReminderTemplate(string firstName, string houseNumber, decimal newRentFee, int effectiveMonth, int effectiveYear)
    {
        var monthName = new DateTime(effectiveYear, effectiveMonth, 1).ToString("MMMM yyyy");
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Reminder: starting <strong style='color:{ColourGold};'>{monthName}</strong>, your rent for <strong style='color:{ColourGold};'>House {houseNumber}</strong> will change to the amount shown below.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>NEW RENT AMOUNT</p>
  <p style='margin:0;font-size:22px;font-weight:700;color:{ColourGold};'>KES {newRentFee:N2}</p>
  <p style='margin:8px 0 0;color:{ColourTextMuted};font-size:13px;'>Effective from: <strong style='color:{ColourTextSec};'>{monthName}</strong></p>
")}
{Para("If you have any questions regarding this change, please contact your property manager.")}
{Divider()}
{SmallNote("This is an automated notification from Romah Estates Smart Housing Management System.")}";
        return WrapInLayout("Reminder: Upcoming Rent Change — Romah Estates", inner);
    }

    private string GetPointsEarnedTemplate(string firstName, decimal pointsEarned, decimal newBalance)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"You've earned <strong style='color:{ColourGold};'>reward points</strong> on your recent payment.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>POINTS EARNED</p>
  <p style='margin:0;font-size:22px;font-weight:700;color:{ColourGold};'>+{pointsEarned:0.##}</p>
  <p style='margin:8px 0 0;color:{ColourTextMuted};font-size:13px;'>New balance: <strong style='color:{ColourTextSec};'>{newBalance:0.##} points</strong></p>
")}
{Para("Log in to your tenant portal to view your points history or redeem your balance.")}
{Divider()}
{SmallNote("This is an automated notification from Romah Estates Smart Housing Management System.")}";
        return WrapInLayout("You Earned Reward Points — Romah Estates", inner);
    }

    private string GetPointsRedeemedTemplate(string firstName, decimal pointsRedeemed, decimal kesAmount, string redemptionReference, decimal newBalance)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Your points redemption has been applied to your account.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;margin:0 0 8px 0;'>POINTS REDEEMED</p>
  <p style='margin:0;font-size:22px;font-weight:700;color:{ColourGold};'>-{pointsRedeemed:0.##}</p>
  <p style='margin:12px 0 0;color:{ColourTextMuted};font-size:12px;letter-spacing:1px;'>AMOUNT APPLIED</p>
  <p style='margin:0;font-size:18px;font-weight:700;color:{ColourGold};'>KES {kesAmount:N2}</p>
  <p style='margin:12px 0 0;color:{ColourTextMuted};font-size:12px;letter-spacing:1px;'>REFERENCE</p>
  <span style='font-family:""Courier New"",monospace;font-size:16px;font-weight:700;color:{ColourGold};letter-spacing:2px;'>{redemptionReference}</span>
  <p style='margin:8px 0 0;color:{ColourTextMuted};font-size:13px;'>New balance: <strong style='color:{ColourTextSec};'>{newBalance:0.##} points</strong></p>
")}
{Para("Log in to your tenant portal to view your full points history.")}
{Divider()}
{SmallNote("This is an automated notification from Romah Estates Smart Housing Management System.")}";
        return WrapInLayout("Points Redeemed — Romah Estates", inner);
    }

    private string GetFlatCreatedLandlordTemplate(string firstName, string flatName, int houseCount)
    {
        var houseText = houseCount > 0 ? $" with {houseCount} house{(houseCount == 1 ? "" : "s")}" : "";
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Your flat <strong style='color:{ColourGold};'>'{flatName}'</strong> has been successfully created{houseText} on the Romah Estates Smart Housing Management System.")}
{Para("You can now view and manage your flat and its units from the landlord portal.")}
{Divider()}
{SmallNote("If you have any questions, please contact the Romah Estates management team.")}";
        return WrapInLayout("Flat Created — Romah Estates", inner);
    }

    private string GetFlatAssignedAgentTemplate(string firstName, string flatName)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"A new flat <strong style='color:{ColourGold};'>'{flatName}'</strong> has been assigned to you on Romah Estates for management.")}
{Para("Please log in to your agent portal to view the flat details and begin managing it.")}
{Divider()}
{SmallNote("If you did not expect this assignment, please contact your administrator.")}";
        return WrapInLayout("New Flat Assigned — Romah Estates", inner);
    }

    private string GetComplaintConfirmationTemplate(string firstName, string ticketNumber, string complaintTypeName)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Your complaint has been received and logged on the <strong style='color:{ColourGold};'>Romah Estates</strong> system.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>TICKET NUMBER</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {ticketNumber}
  </span>
  <p style='margin:12px 0 0;color:{ColourTextMuted};font-size:13px;'>Type: <strong style='color:{ColourTextSec};'>{complaintTypeName}</strong></p>
")}
{Para("Our team will review your complaint and update you on its progress. Please keep your ticket number for reference.")}
{Divider()}
{SmallNote("If you did not raise this complaint, please contact the Romah Estates management team immediately.")}";

        return WrapInLayout($"Complaint Received — {ticketNumber}", inner);
    }

    private string GetComplaintManagementAlertTemplate(string firstName, string ticketNumber, string complaintTypeName, string tenantName, string houseNumber, string flatName)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para("A new complaint has been raised and requires your attention.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 12px 0;'>COMPLAINT DETAILS</p>
  <table style='width:100%;border-collapse:collapse;'>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Ticket Number</td><td style='color:{ColourGold};font-weight:700;font-size:14px;text-align:right;'>{ticketNumber}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Type</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>{complaintTypeName}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Raised By</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>{tenantName}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>House</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>{houseNumber}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Flat</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>{flatName}</td></tr>
  </table>
")}
{Para("Please log in to the management portal to review this complaint.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"New Complaint — {ticketNumber}", inner);
    }

    private string GetComplaintClosedTemplate(string firstName, string ticketNumber, string resolutionNotes)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Your complaint <strong style='color:{ColourGold};'>{ticketNumber}</strong> has been reviewed and closed by the Romah Estates management team.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>TICKET NUMBER</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {ticketNumber}
  </span>
")}
<div style='background-color:{ColourElevated};border-left:4px solid {ColourGold};border-radius:6px;padding:16px 20px;margin:24px 0;'>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>RESOLUTION NOTES</p>
  <p style='color:{ColourTextSec};font-size:15px;line-height:1.7;margin:0;'>{resolutionNotes}</p>
</div>
{Para("Thank you for bringing this matter to our attention. We hope this resolution meets your satisfaction.")}
{Divider()}
{SmallNote("If you have further concerns, please do not hesitate to raise a new complaint through the Romah Estates portal.")}";

        return WrapInLayout($"Complaint Resolved — {ticketNumber}", inner);
    }

    private string GetComplaintEscalatedAgentTemplate(string firstName, string ticketNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"A complaint has been escalated to you for physical resolution on the <strong style='color:{ColourGold};'>Romah Estates</strong> system.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>TICKET NUMBER</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {ticketNumber}
  </span>
")}
{Para("Please review the complaint details, carry out the necessary work, and submit your completion notes and evidence through the Romah Estates agent portal.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Complaint Escalated to You — {ticketNumber}", inner);
    }

    private string GetFlatEditSubmittedTemplate(string firstName, string flatName)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"An edit has been submitted for your flat <strong style='color:{ColourGold};'>'{flatName}'</strong> on the Romah Estates system and is now going through internal approval.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>FLAT</p>
  <span style='font-family:""Syne"",Arial,sans-serif;font-size:20px;font-weight:700;color:{ColourGold};'>
    {flatName}
  </span>
")}
{Para("You will be notified when the edit has cleared internal review and requires your final approval.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Flat Edit Submitted — {flatName}", inner);
    }

    private string GetApprovalStepTemplate(string firstName, string ticketNumber, int stepOrder)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"A complaint requires your approval on the <strong style='color:{ColourGold};'>Romah Estates</strong> system.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>TICKET NUMBER</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {ticketNumber}
  </span>
  <p style='margin:12px 0 0;color:{ColourTextMuted};font-size:13px;'>Approval Step: <strong style='color:{ColourTextSec};'>{stepOrder}</strong></p>
")}
{Para("Please log in to the management portal to review and action this complaint.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Approval Needed — {ticketNumber}", inner);
    }

    private string GetApprovalRejectedTemplate(string firstName, string ticketNumber, string rejectionReason)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Complaint <strong style='color:{ColourGold};'>{ticketNumber}</strong> has been rejected at an approval step and sent back to you for revision.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>TICKET NUMBER</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {ticketNumber}
  </span>
")}
<div style='background-color:{ColourElevated};border-left:4px solid {ColourGold};border-radius:6px;padding:16px 20px;margin:24px 0;'>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>REJECTION REASON</p>
  <p style='color:{ColourTextSec};font-size:15px;line-height:1.7;margin:0;'>{rejectionReason}</p>
</div>
{Para("Please review the reason above and make the necessary revisions before resubmitting.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Complaint Sent Back for Revision — {ticketNumber}", inner);
    }

    private string GetLandlordApprovalNeededTemplate(string firstName, string ticketNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"A complaint on your property has cleared internal review and now requires <strong style='color:{ColourGold};'>your final approval</strong>.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>TICKET NUMBER</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {ticketNumber}
  </span>
")}
{Para("Please log in to your landlord portal to review the complaint details and make your final decision.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Your Approval Needed — {ticketNumber}", inner);
    }

    private string GetFlatEditApprovalNeededTemplate(string firstName, string flatName)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"An edit to your flat <strong style='color:{ColourGold};'>'{flatName}'</strong> has cleared internal review and now requires <strong style='color:{ColourGold};'>your final approval</strong>.")}
{Para("Please log in to your landlord portal to review the proposed changes and make your final decision.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Your Approval Needed — {flatName}", inner);
    }

    private string GetLandlordDecisionTemplate(string firstName, string ticketNumber, string decision, string? notes, decimal? amount)
    {
        var decisionColour = decision == "Approved" ? ColourSuccess : ColourError;
        var amountRow = amount.HasValue
            ? $"<tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Amount</td><td style='color:{ColourTextSec};font-weight:700;font-size:14px;text-align:right;'>KES {amount.Value:N2}</td></tr>"
            : "";
        var notesBlock = !string.IsNullOrWhiteSpace(notes)
            ? $@"<div style='background-color:{ColourElevated};border-left:4px solid {ColourGold};border-radius:6px;padding:16px 20px;margin:24px 0;'>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>LANDLORD NOTES</p>
  <p style='color:{ColourTextSec};font-size:15px;line-height:1.7;margin:0;'>{notes}</p>
</div>"
            : "";

        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"The landlord has made a final decision on complaint <strong style='color:{ColourGold};'>{ticketNumber}</strong>.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 12px 0;'>DECISION DETAILS</p>
  <table style='width:100%;border-collapse:collapse;'>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Ticket Number</td><td style='color:{ColourGold};font-weight:700;font-size:14px;text-align:right;'>{ticketNumber}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Decision</td><td style='color:{decisionColour};font-weight:700;font-size:14px;text-align:right;'>{decision}</td></tr>
    {amountRow}
  </table>
")}
{notesBlock}
{Para("Please log in to the management portal to review the full complaint details.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Landlord {decision} Complaint {ticketNumber}", inner);
    }

    private string GetDeductionCreatedTemplate(string firstName, string ticketNumber, decimal amount, string? description)
    {
        var descBlock = !string.IsNullOrWhiteSpace(description)
            ? $"<tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Description</td><td style='color:{ColourTextSec};font-size:13px;text-align:right;'>{description}</td></tr>"
            : "";

        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Following your approval of complaint <strong style='color:{ColourGold};'>{ticketNumber}</strong>, a deduction has been recorded against your account on the Romah Estates system.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 12px 0;'>DEDUCTION DETAILS</p>
  <table style='width:100%;border-collapse:collapse;'>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Ticket Number</td><td style='color:{ColourGold};font-weight:700;font-size:14px;text-align:right;'>{ticketNumber}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Amount Deducted</td><td style='color:{ColourTextSec};font-weight:700;font-size:14px;text-align:right;'>KES {amount:N2}</td></tr>
    {descBlock}
  </table>
")}
{Para("This deduction will be reflected in your account statement. Please log in to your landlord portal to view full deduction history.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Deduction Created — {ticketNumber}", inner);
    }

    private string GetComplaintOverdueManagementTemplate(string firstName, string ticketNumber, int daysOpen)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"The following complaint has exceeded its review period and requires your attention.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 12px 0;'>OVERDUE COMPLAINT</p>
  <table style='width:100%;border-collapse:collapse;'>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Ticket Number</td><td style='color:{ColourGold};font-weight:700;font-size:14px;text-align:right;'>{ticketNumber}</td></tr>
    <tr><td style='color:{ColourTextMuted};font-size:13px;padding:4px 0;'>Days Open</td><td style='color:#ef4444;font-weight:700;font-size:14px;text-align:right;'>{daysOpen} days</td></tr>
  </table>
")}
{Para("Please log in to the management portal to review and action this complaint.")}
{Divider()}
{SmallNote("This is an automated reminder from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Overdue Complaint — {ticketNumber}", inner);
    }

    private string GetComplaintOverdueAgentTemplate(string firstName, string ticketNumber, int daysOpen)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"A complaint assigned to you has been open for <strong style='color:#ef4444;'>{daysOpen} days</strong> and requires your prompt attention.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>TICKET NUMBER</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {ticketNumber}
  </span>
  <p style='margin:12px 0 0;color:#ef4444;font-size:13px;font-weight:600;'>{daysOpen} days open</p>
")}
{Para("Please complete your work on this complaint and submit your completion notes and evidence through the Romah Estates agent portal as soon as possible.")}
{Divider()}
{SmallNote("This is an automated reminder from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Overdue Complaint — {ticketNumber}", inner);
    }

    private string GetComplaintOverdueLandlordTemplate(string firstName, string ticketNumber, int daysOpen)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"A complaint on your property has been awaiting your decision for <strong style='color:#ef4444;'>{daysOpen} days</strong>.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>TICKET NUMBER</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {ticketNumber}
  </span>
  <p style='margin:12px 0 0;color:#ef4444;font-size:13px;font-weight:600;'>{daysOpen} days awaiting your decision</p>
")}
{Para("Please log in to your landlord portal to review the complaint details and submit your final decision at your earliest convenience.")}
{Divider()}
{SmallNote("This is an automated reminder from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Complaint Awaiting Your Decision — {ticketNumber}", inner);
    }

    private string ComplaintGroupedRows(List<(string TicketNumber, string TenantName, string HouseNumber, int DaysOpen)> items) =>
        string.Join("", items.Select(i =>
            $"<tr>" +
            $"<td style='color:{ColourGold};font-weight:700;font-size:13px;padding:4px 8px 4px 0;font-family:\"Courier New\",monospace;'>{i.TicketNumber}</td>" +
            $"<td style='color:{ColourTextMuted};font-size:13px;padding:4px 8px;'>{i.TenantName}</td>" +
            $"<td style='color:{ColourTextMuted};font-size:13px;padding:4px 8px;'>{i.HouseNumber}</td>" +
            $"<td style='color:#ef4444;font-weight:600;font-size:13px;padding:4px 0;text-align:right;'>{i.DaysOpen} days</td>" +
            $"</tr>"));

    private string ComplaintGroupedHeaderRow() => $@"
    <tr>
      <td style='color:{ColourTextMuted};font-size:11px;letter-spacing:1px;text-transform:uppercase;padding:0 8px 8px 0;'>Ticket</td>
      <td style='color:{ColourTextMuted};font-size:11px;letter-spacing:1px;text-transform:uppercase;padding:0 8px 8px;'>Tenant</td>
      <td style='color:{ColourTextMuted};font-size:11px;letter-spacing:1px;text-transform:uppercase;padding:0 8px 8px;'>Property</td>
      <td style='color:{ColourTextMuted};font-size:11px;letter-spacing:1px;text-transform:uppercase;padding:0 0 8px;text-align:right;'>Days Open</td>
    </tr>";

    private string GetComplaintOverdueManagementGroupedTemplate(string firstName, List<(string TicketNumber, string TenantName, string HouseNumber, int DaysOpen)> items)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"You have <strong style='color:{ColourGold};'>{items.Count}</strong> complaint{(items.Count == 1 ? "" : "s")} that {(items.Count == 1 ? "has" : "have")} exceeded {(items.Count == 1 ? "its" : "their")} review period and require your attention.")}
{GoldBox($@"
  <table style='width:100%;border-collapse:collapse;'>
    {ComplaintGroupedHeaderRow()}
    {ComplaintGroupedRows(items)}
  </table>
")}
{Para("Please log in to the management portal to review and action these complaints.")}
{Divider()}
{SmallNote("This is an automated reminder from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"{items.Count} Overdue Complaint(s) Requiring Attention", inner);
    }

    private string GetComplaintOverdueAgentGroupedTemplate(string firstName, List<(string TicketNumber, string TenantName, string HouseNumber, int DaysOpen)> items)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"You have <strong style='color:{ColourGold};'>{items.Count}</strong> complaint{(items.Count == 1 ? "" : "s")} assigned to you that {(items.Count == 1 ? "has" : "have")} been open past their review period and require your prompt attention.")}
{GoldBox($@"
  <table style='width:100%;border-collapse:collapse;'>
    {ComplaintGroupedHeaderRow()}
    {ComplaintGroupedRows(items)}
  </table>
")}
{Para("Please complete your work on these complaints and submit your completion notes and evidence through the Romah Estates agent portal as soon as possible.")}
{Divider()}
{SmallNote("This is an automated reminder from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"{items.Count} Overdue Complaint(s) — Action Required", inner);
    }

    private string GetComplaintOverdueLandlordGroupedTemplate(string firstName, List<(string TicketNumber, string TenantName, string HouseNumber, int DaysOpen)> items)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"You have <strong style='color:{ColourGold};'>{items.Count}</strong> complaint{(items.Count == 1 ? "" : "s")} on your propert{(items.Count == 1 ? "y" : "ies")} that {(items.Count == 1 ? "has" : "have")} been awaiting your decision.")}
{GoldBox($@"
  <table style='width:100%;border-collapse:collapse;'>
    {ComplaintGroupedHeaderRow()}
    {ComplaintGroupedRows(items)}
  </table>
")}
{Para("Please log in to your landlord portal to review these complaints and submit your final decision at your earliest convenience.")}
{Divider()}
{SmallNote("This is an automated reminder from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"{items.Count} Complaint(s) Awaiting Your Decision", inner);
    }

    public async Task SendVacateAssignedAgentEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate inspection assigned email to agent: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Inspection Assigned — {houseNumber}",
            GetVacateAssignedAgentTemplate(firstName, houseNumber));
    }

    private string GetVacateAssignedAgentTemplate(string firstName, string houseNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"A vacate inspection has been assigned to you on the <strong style='color:{ColourGold};'>Romah Estates</strong> system.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para("Please carry out the inspection, complete the inspection report, and submit your findings and evidence through the Romah Estates agent portal.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Inspection Assigned — {houseNumber}", inner);
    }

    public async Task SendMoveOutReminderEmailAsync(string toEmail, string firstName, string tenantName, string houseNumber, string flatName, string monthLabel, bool monthEnd, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending move-out reminder email: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        var subject = monthEnd ? $"Move-out inspection still to do — {houseNumber}" : $"Moving out this month — {houseNumber}";
        var body = monthEnd
            ? $"{System.Net.WebUtility.HtmlEncode(tenantName)} moves out at the end of {monthLabel}, in 14 days, and the moving-out inspection has not been submitted yet."
            : $"{System.Net.WebUtility.HtmlEncode(tenantName)} moves out at the end of {monthLabel}. The moving-out inspection is now open.";
        var inner = $@"
{H2($"Hello {firstName},")}
{Para(body)}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>{houseNumber}</span>
  <p style='color:{ColourTextMuted};font-size:13px;margin:8px 0 0 0;'>{System.Net.WebUtility.HtmlEncode(flatName)}</p>
")}
{Para("See Upcoming Move-outs in Romah Estates for every tenant moving out.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";
        await SendEmail(toEmail, subject, WrapInLayout(subject, inner));
    }

    public async Task SendVacateCancelledAgentEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate inspection cancelled email to agent: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Inspection Cancelled — {houseNumber}",
            GetVacateCancelledAgentTemplate(firstName, houseNumber));
    }

    private string GetVacateCancelledAgentTemplate(string firstName, string houseNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"A vacate inspection previously assigned to you on the <strong style='color:{ColourGold};'>Romah Estates</strong> system has been cancelled.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para("No further action is required from you for this inspection. If you have any questions, please contact management through the Romah Estates agent portal.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Inspection Cancelled — {houseNumber}", inner);
    }

    public async Task SendVacateArrearsBlockEmailAsync(string toEmail, string firstName, decimal arrearsAmount, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate arrears block email to tenant: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, "Vacate Request Blocked — Outstanding Arrears",
            GetVacateArrearsBlockTemplate(firstName, arrearsAmount));
    }

    private string GetVacateArrearsBlockTemplate(string firstName, decimal arrearsAmount)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Your vacate request on the <strong style='color:{ColourGold};'>Romah Estates</strong> system could not be processed because you have outstanding arrears that must be cleared first.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>OUTSTANDING ARREARS</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    KES {arrearsAmount:N2}
  </span>
")}
{Para("Please clear all outstanding arrears through the Romah Estates tenant portal and then re-submit your vacate request.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout("Vacate Request Blocked — Outstanding Arrears", inner);
    }

    public async Task SendVacateSettlementReversedEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate settlement reversed email to tenant: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Settlement Reversed — {houseNumber}",
            GetVacateSettlementReversedTemplate(firstName, houseNumber));
    }

    private string GetVacateSettlementReversedTemplate(string firstName, string houseNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Your vacate request for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system has been cancelled by management. Any forfeited deposit or advance credit amounts have been fully restored to your account.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para("If you have any questions about this reversal, please contact management through the Romah Estates tenant portal.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Settlement Reversed — {houseNumber}", inner);
    }

    public async Task SendVacateApprovedTenantEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate approved email to tenant: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Request Approved — {houseNumber}",
            GetVacateApprovedTenantTemplate(firstName, houseNumber));
    }

    private string GetVacateApprovedTenantTemplate(string firstName, string houseNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Your vacate request for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system has been reviewed and approved by management. Your settlement summary is now ready for review.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para("Please log in to the Romah Estates tenant portal to view your settlement details, including any amounts owed or refundable.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Request Approved — {houseNumber}", inner);
    }

    public async Task SendComplaintRejectedManagementEmailAsync(string toEmail, string firstName, string ticketNumber, string? rejectionNotes, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Complaints")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending complaint rejection management email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Complaint Rejected — {ticketNumber}",
            GetComplaintRejectedManagementTemplate(firstName, ticketNumber, rejectionNotes));
    }

    private string GetComplaintRejectedManagementTemplate(string firstName, string ticketNumber, string? rejectionNotes)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Complaint <strong style='color:{ColourGold};'>{ticketNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system was rejected at the internal approval step and has been sent back for resubmission.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>TICKET</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {ticketNumber}
  </span>
")}
{(string.IsNullOrWhiteSpace(rejectionNotes) ? "" : Para($"<strong>Reason:</strong> {rejectionNotes}"))}
{Para("Please review and resubmit the billable decision to restart the approval process.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Complaint Rejected — {ticketNumber}", inner);
    }

    public async Task SendVacateRejectedManagementEmailAsync(string toEmail, string firstName, string houseNumber, string? rejectionNotes, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Approvals")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate rejection management email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Request Rejected — {houseNumber}",
            GetVacateRejectedManagementTemplate(firstName, houseNumber, rejectionNotes));
    }

    private string GetVacateRejectedManagementTemplate(string firstName, string houseNumber, string? rejectionNotes)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"A vacate request for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system was rejected at the internal approval step.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{(string.IsNullOrWhiteSpace(rejectionNotes) ? "" : Para($"<strong>Reason:</strong> {rejectionNotes}"))}
{Para("Please review the rejection notes and take appropriate action through the Romah Estates management portal.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Request Rejected — {houseNumber}", inner);
    }

    public async Task SendVacateFinalRejectionTenantEmailAsync(string toEmail, string firstName, string houseNumber, string remarks, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate final rejection email to tenant: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Request Closed — {houseNumber}",
            GetVacateFinalRejectionTenantTemplate(firstName, houseNumber, remarks));
    }

    public async Task SendVacateAppealManagementEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Approvals")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate appeal alert email to management: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Settlement Appeal — {houseNumber}",
            GetVacateAppealManagementTemplate(firstName, houseNumber));
    }

    private string GetVacateAppealManagementTemplate(string firstName, string houseNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"A tenant has appealed the approved vacate settlement for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para("Please log in to the management portal to review the tenant's appeal, inspect the disputed inspection lines, and take appropriate action.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Settlement Appeal — {houseNumber}", inner);
    }

    public async Task SendVacateSubmittedManagementEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Approvals")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate submitted alert email to management: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"New Vacate Request — {houseNumber}",
            GetVacateSubmittedManagementTemplate(firstName, houseNumber));
    }

    private string GetVacateSubmittedManagementTemplate(string firstName, string houseNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"A new vacate request has been raised for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para("An agent has been assigned to carry out the inspection. Please log in to the management portal to track progress.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"New Vacate Request — {houseNumber}", inner);
    }

    public async Task SendVacateCancelledManagementEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Approvals")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate cancelled alert email to management: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Request Cancelled — {houseNumber}",
            GetVacateCancelledManagementTemplate(firstName, houseNumber));
    }

    private string GetVacateCancelledManagementTemplate(string firstName, string houseNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"The vacate request for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system has been cancelled.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para("No further action is required unless a new vacate request is raised for this tenancy.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Request Cancelled — {houseNumber}", inner);
    }

    public async Task SendVacateInspectionSubmittedManagementEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Approvals")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate inspection submitted alert email to management: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Inspection Submitted — {houseNumber}",
            GetVacateInspectionSubmittedManagementTemplate(firstName, houseNumber));
    }

    private string GetVacateInspectionSubmittedManagementTemplate(string firstName, string houseNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"The vacate inspection for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system has been submitted and is awaiting review.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para("Please log in to the management portal to review the inspection and take the next approval step.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Inspection Submitted — {houseNumber}", inner);
    }

    public async Task SendVacateClosedManagementEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Approvals")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate closed alert email to management: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Request Closed Out — {houseNumber}",
            GetVacateClosedManagementTemplate(firstName, houseNumber));
    }

    private string GetVacateClosedManagementTemplate(string firstName, string houseNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"The vacate request for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system has been fully closed out.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para("The tenancy has been formally cleared and the house is ready for the next steps.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Request Closed Out — {houseNumber}", inner);
    }

    public async Task SendVacateSettlementPaidTenantEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate settlement paid email to tenant: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Settlement Payment Received — {houseNumber}",
            GetVacateSettlementPaidTenantTemplate(firstName, houseNumber));
    }

    private string GetVacateSettlementPaidTenantTemplate(string firstName, string houseNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Your vacate settlement payment for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system has been received and recorded.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para("Your vacate process is now complete. If you have any questions, please contact the Romah Estates management team.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Settlement Payment Received — {houseNumber}", inner);
    }

    public async Task SendVacateRefundPaidTenantEmailAsync(string toEmail, string firstName, string houseNumber, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate refund paid email to tenant: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Refund Processed — {houseNumber}",
            GetVacateRefundPaidTenantTemplate(firstName, houseNumber));
    }

    private string GetVacateRefundPaidTenantTemplate(string firstName, string houseNumber)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Management has processed your vacate refund for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system. Your refund amount has been marked as paid.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para("If you have any questions about your refund, please contact the Romah Estates management team.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Refund Processed — {houseNumber}", inner);
    }

    public async Task SendFirstWarningToVacateEmailAsync(string toEmail, string firstName, decimal arrearsAmount, int overdueDays, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending first arrears warning email to tenant: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, "Payment Reminder — Outstanding Balance",
            GetFirstWarningToVacateTemplate(firstName, arrearsAmount, overdueDays));
    }

    private string GetFirstWarningToVacateTemplate(string firstName, decimal arrearsAmount, int overdueDays)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"This is a reminder from <strong style='color:{ColourGold};'>Romah Estates</strong> that your rent account currently has an outstanding balance that requires your attention.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>OUTSTANDING BALANCE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    KES {arrearsAmount:N2}
  </span>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:12px 0 0 0;'>DAYS OVERDUE</p>
  <span style='font-family:""Courier New"",monospace;font-size:18px;font-weight:700;color:{ColourGold};'>
    {overdueDays}
  </span>
")}
{Para("Please settle this balance at your earliest convenience through the Romah Estates tenant portal. If you have already made this payment, please disregard this notice.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout("Payment Reminder — Outstanding Balance", inner);
    }

    public async Task SendFinalWarningToVacateEmailAsync(string toEmail, string firstName, decimal arrearsAmount, int overdueDays, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending final arrears warning email to tenant: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, "Final Notice — Immediate Payment Required",
            GetFinalWarningToVacateTemplate(firstName, arrearsAmount, overdueDays));
    }

    private string GetFinalWarningToVacateTemplate(string firstName, decimal arrearsAmount, int overdueDays)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"This is a <strong style='color:{ColourGold};'>final notice</strong> from <strong style='color:{ColourGold};'>Romah Estates</strong> regarding the outstanding balance on your rent account. Despite our earlier reminder, this balance remains unpaid.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>OUTSTANDING BALANCE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    KES {arrearsAmount:N2}
  </span>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:12px 0 0 0;'>DAYS OVERDUE</p>
  <span style='font-family:""Courier New"",monospace;font-size:18px;font-weight:700;color:{ColourGold};'>
    {overdueDays}
  </span>
")}
{Para("<strong>Continued non-payment may result in your tenancy being terminated and the unit vacated by management.</strong> Please settle this balance immediately through the Romah Estates tenant portal to avoid further action.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout("Final Notice — Immediate Payment Required", inner);
    }

    public async Task SendForcedVacateNoticeEmailAsync(string toEmail, string firstName, string houseNumber, string reason, int vacateMonth, int vacateYear, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending forced vacate notice email to tenant: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Notice — {houseNumber}",
            GetForcedVacateNoticeTemplate(firstName, houseNumber, reason, vacateMonth, vacateYear));
    }

    private string GetForcedVacateNoticeTemplate(string firstName, string houseNumber, string reason, int vacateMonth, int vacateYear)
    {
        var vacateDeadline = new DateTime(vacateYear, vacateMonth, 1).ToString("MMMM yyyy");
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Due to continued non-payment of rent, management has initiated the vacate process for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system on your behalf.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para($"<strong>Reason:</strong> {reason}")}
{Para($"You are required to have vacated the unit by the end of <strong style='color:{ColourGold};'>{vacateDeadline}</strong>. Please log in to the Romah Estates tenant portal to review your settlement details.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Notice — {houseNumber}", inner);
    }

    public async Task SendVacateAppealDeniedTenantEmailAsync(string toEmail, string firstName, string houseNumber, string? response, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending vacate appeal denied email to tenant: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Vacate Appeal Reviewed — {houseNumber}",
            GetVacateAppealDeniedTenantTemplate(firstName, houseNumber, response));
    }

    private string GetVacateAppealDeniedTenantTemplate(string firstName, string houseNumber, string? response)
    {
        var responsePara = string.IsNullOrWhiteSpace(response) ? "" : Para($"<strong>Management Response:</strong> {response}");
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Your appeal on the vacate settlement for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system has been reviewed by management and denied. The original settlement stands.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{responsePara}
{Para("Please log in to the Romah Estates tenant portal to view your settlement details and complete any outstanding payment.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Appeal Reviewed — {houseNumber}", inner);
    }

    private string GetVacateFinalRejectionTenantTemplate(string firstName, string houseNumber, string remarks)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Your vacate request for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system has been reviewed by management and has been closed.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
")}
{Para($"<strong>Management Remarks:</strong> {remarks}")}
{Para("If you believe this decision was made in error or you have further questions, please contact management directly.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Vacate Request Closed — {houseNumber}", inner);
    }

    public async Task SendSessionRequestAgentEmailAsync(string toEmail, string firstName, string houseNumber, DateTime scheduledAt, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending viewing session request email to agent: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Viewing Session Requested — {houseNumber}",
            GetSessionRequestAgentTemplate(firstName, houseNumber, scheduledAt));
    }

    private string GetSessionRequestAgentTemplate(string firstName, string houseNumber, DateTime scheduledAt)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"A prospective tenant has requested a viewing session for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system and is awaiting your acceptance.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:16px 0 8px 0;'>REQUESTED DATE &amp; TIME</p>
  <span style='font-size:16px;font-weight:600;color:{ColourTextPrime};'>
    {Eat.From(scheduledAt):dddd, dd MMMM yyyy} at {Eat.From(scheduledAt):HH:mm} (East Africa Time)
  </span>
")}
{Para("Please log in to the Romah Estates agent portal to accept or decline this session request.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Viewing Session Requested — {houseNumber}", inner);
    }

    public async Task SendSessionConfirmedExplorerEmailAsync(string toEmail, string firstName, string houseNumber, string agentName, string agentPhone, DateTime scheduledAt, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending session confirmed email to explorer: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Viewing Session Confirmed — {houseNumber}",
            GetSessionConfirmedExplorerTemplate(firstName, houseNumber, agentName, agentPhone, scheduledAt));
    }

    private string GetSessionConfirmedExplorerTemplate(string firstName, string houseNumber, string agentName, string agentPhone, DateTime scheduledAt)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Great news! Your viewing session for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system has been confirmed by the assigned agent.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:16px 0 8px 0;'>DATE &amp; TIME</p>
  <span style='font-size:16px;font-weight:600;color:{ColourTextPrime};'>
    {Eat.From(scheduledAt):dddd, dd MMMM yyyy} at {Eat.From(scheduledAt):HH:mm} (East Africa Time)
  </span>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:16px 0 8px 0;'>AGENT</p>
  <span style='font-size:15px;font-weight:600;color:{ColourTextPrime};'>{agentName}</span>
  {(string.IsNullOrWhiteSpace(agentPhone) ? "" : $"<br/><span style='font-size:13px;color:{ColourTextSec};'>{agentPhone}</span>")}
")}
{Para("Please ensure you are available at the scheduled time. If you need to reschedule, contact the agent directly or reach out to management through the Romah Estates portal.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Viewing Session Confirmed — {houseNumber}", inner);
    }

    public async Task SendSessionDeclinedManagementEmailAsync(string toEmail, string firstName, string houseNumber, string agentName, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending session declined alert to management: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Viewing Session Declined — {houseNumber}",
            GetSessionDeclinedManagementTemplate(firstName, houseNumber, agentName));
    }

    private string GetSessionDeclinedManagementTemplate(string firstName, string houseNumber, string agentName)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"An agent has declined a viewing session request on the <strong style='color:{ColourGold};'>Romah Estates</strong> system. Reassignment may be required.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:16px 0 8px 0;'>AGENT</p>
  <span style='font-size:15px;font-weight:600;color:{ColourTextPrime};'>{agentName}</span>
")}
{Para("Please review this session in the management portal and reassign an agent or follow up with the prospective tenant as appropriate.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Viewing Session Declined — {houseNumber}", inner);
    }

    public async Task SendSessionReassignedExplorerEmailAsync(string toEmail, string firstName, string houseNumber, string agentName, string agentPhone, DateTime scheduledAt, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending session reassigned email to explorer: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Viewing Session Reassigned — {houseNumber}",
            GetSessionReassignedExplorerTemplate(firstName, houseNumber, agentName, agentPhone, scheduledAt));
    }

    private string GetSessionReassignedExplorerTemplate(string firstName, string houseNumber, string agentName, string agentPhone, DateTime scheduledAt)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Your viewing session for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system has been reassigned to a new agent. The new agent will need to accept the session before it is confirmed.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:16px 0 8px 0;'>SCHEDULED DATE &amp; TIME</p>
  <span style='font-size:16px;font-weight:600;color:{ColourTextPrime};'>
    {Eat.From(scheduledAt):dddd, dd MMMM yyyy} at {Eat.From(scheduledAt):HH:mm} (East Africa Time)
  </span>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:16px 0 8px 0;'>NEW AGENT</p>
  <span style='font-size:15px;font-weight:600;color:{ColourTextPrime};'>{agentName}</span>
  {(string.IsNullOrWhiteSpace(agentPhone) ? "" : $"<br/><span style='font-size:13px;color:{ColourTextSec};'>{agentPhone}</span>")}
")}
{Para("Your session is currently pending acceptance by the new agent. You will be notified once they confirm. If you have any questions, please contact management through the Romah Estates portal.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Viewing Session Reassigned — {houseNumber}", inner);
    }

    public async Task SendSessionFeedbackPromptEmailAsync(string toEmail, string firstName, string houseNumber, DateTime scheduledAt, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending session feedback prompt email to explorer: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"How Was Your Viewing? — {houseNumber}",
            GetSessionFeedbackPromptTemplate(firstName, houseNumber, scheduledAt));
    }

    public async Task SendSessionFeedbackPromptGroupedEmailAsync(string toEmail, string firstName, List<(string HouseNumber, DateTime ScheduledAt)> items, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending grouped session feedback prompt email to explorer: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, "How Was Your Viewing?",
            GetSessionFeedbackPromptGroupedTemplate(firstName, items));
    }

    private string GetSessionFeedbackPromptTemplate(string firstName, string houseNumber, DateTime scheduledAt)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"Your scheduled viewing session for house <strong style='color:{ColourGold};'>{houseNumber}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system was due on {Eat.From(scheduledAt):dddd, dd MMMM yyyy}. Did your viewing take place?")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:16px 0 8px 0;'>SCHEDULED DATE</p>
  <span style='font-size:16px;font-weight:600;color:{ColourTextPrime};'>
    {Eat.From(scheduledAt):dddd, dd MMMM yyyy} at {Eat.From(scheduledAt):HH:mm} (East Africa Time)
  </span>
")}
{Para("Please log in to the Romah Estates portal and <strong>close the session</strong> if your viewing took place, or <strong>reschedule</strong> if you need a new time. If no action is taken within 24 hours, the session will be automatically forfeited.")}
{Para("Loved the place? You can mark your interest from your Sessions page — this notifies the agent and management directly.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"How Was Your Viewing? — {houseNumber}", inner);
    }

    private string GetSessionFeedbackPromptGroupedTemplate(string firstName, List<(string HouseNumber, DateTime ScheduledAt)> items)
    {
        var rows = string.Join("", items.Select(i =>
            $"<tr><td style='color:{ColourGold};font-weight:700;font-size:13px;padding:4px 8px 4px 0;font-family:\"Courier New\",monospace;'>{i.HouseNumber}</td>" +
            $"<td style='color:{ColourTextSec};font-size:13px;padding:4px 0;text-align:right;'>{Eat.From(i.ScheduledAt):dddd, dd MMMM yyyy} at {Eat.From(i.ScheduledAt):HH:mm} (East Africa Time)</td></tr>"));

        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"You have <strong style='color:{ColourGold};'>{items.Count}</strong> scheduled viewing session{(items.Count == 1 ? "" : "s")} on the <strong style='color:{ColourGold};'>Romah Estates</strong> system that {(items.Count == 1 ? "was" : "were")} due. Did your viewing{(items.Count == 1 ? "" : "s")} take place?")}
{GoldBox($@"
  <table style='width:100%;border-collapse:collapse;'>
    {rows}
  </table>
")}
{Para("Please log in to the Romah Estates portal and <strong>close each session</strong> if your viewing took place, or <strong>reschedule</strong> if you need a new time. If no action is taken within 24 hours, a session will be automatically forfeited.")}
{Para("Loved one of these places? You can mark your interest from your Sessions page — this notifies the agent and management directly.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout("How Was Your Viewing?", inner);
    }

    public async Task SendExplorerInterestAgentEmailAsync(string toEmail, string firstName, string houseNumber, string flatName, string availabilityText, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending explorer interest email to agent: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Explorer Interested — {houseNumber}",
            GetExplorerInterestAgentTemplate(firstName, houseNumber, flatName, availabilityText));
    }

    private string GetExplorerInterestAgentTemplate(string firstName, string houseNumber, string flatName, string availabilityText)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"An explorer has expressed interest in house <strong style='color:{ColourGold};'>{houseNumber}</strong> at <strong style='color:{ColourGold};'>{flatName}</strong> on the <strong style='color:{ColourGold};'>Romah Estates</strong> system, available {availabilityText}.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>HOUSE</p>
  <span style='font-family:""Courier New"",monospace;font-size:22px;font-weight:700;color:{ColourGold};letter-spacing:4px;'>
    {houseNumber}
  </span>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:16px 0 8px 0;'>FLAT</p>
  <span style='font-size:16px;font-weight:600;color:{ColourTextPrime};'>
    {flatName}
  </span>
")}
{Para("Please log in to the Romah Estates portal to follow up with this explorer.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Explorer Interested — {houseNumber}", inner);
    }

    public async Task SendExplorerInterestOriginalAgentFyiEmailAsync(string toEmail, string firstName, string houseNumber, string flatName, string currentAgentName, string? userId = null, bool isPortalUser = false)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending explorer interest FYI email to original session agent: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"FYI — Explorer Interested in {houseNumber}",
            GetExplorerInterestOriginalAgentFyiTemplate(firstName, houseNumber, flatName, currentAgentName));
    }

    private string GetExplorerInterestOriginalAgentFyiTemplate(string firstName, string houseNumber, string flatName, string currentAgentName)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"An explorer you showed house <strong style='color:{ColourGold};'>{houseNumber}</strong> at <strong style='color:{ColourGold};'>{flatName}</strong> to has expressed interest on the <strong style='color:{ColourGold};'>Romah Estates</strong> system.")}
{Para($"This is for your information only — <strong style='color:{ColourGold};'>{currentAgentName}</strong> is now handling this flat and will proceed with onboarding. No action is needed from you.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"FYI — Explorer Interested in {houseNumber}", inner);
    }

    public async Task SendSessionCapacityAlertEmailAsync(string toEmail, string firstName, string agentName, string scheduledDate, string? userId = null, bool isPortalUser = false, int maxSessionsPerDay = 5)
    {
        if (!await ShouldSendEmailAsync(userId, isPortalUser, "Properties")) return;
        var palette = await ResolveEmailPaletteAsync(userId, isPortalUser);
        SetPalette(palette);
        SetCompanyContext(await GetOrCreateCompanySettingsAsync());
        _logger.LogInformation("Sending session capacity alert to management: {Email}", ShmsBackend.Api.Common.LogMask.Email(toEmail));
        await SendEmail(toEmail, $"Agent Capacity Alert — {scheduledDate}",
            GetSessionCapacityAlertTemplate(firstName, agentName, scheduledDate, maxSessionsPerDay));
    }

    private string GetSessionCapacityAlertTemplate(string firstName, string agentName, string scheduledDate, int maxSessionsPerDay)
    {
        var inner = $@"
{H2($"Hello {firstName},")}
{Para($"An agent on the <strong style='color:{ColourGold};'>Romah Estates</strong> system has reached {maxSessionsPerDay} or more live viewing sessions on a single day. Reassignment may be appropriate.")}
{GoldBox($@"
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:0 0 8px 0;'>AGENT</p>
  <span style='font-size:18px;font-weight:700;color:{ColourGold};'>
    {agentName}
  </span>
  <p style='color:{ColourTextMuted};font-size:12px;letter-spacing:1px;text-transform:uppercase;margin:16px 0 8px 0;'>DATE</p>
  <span style='font-size:16px;font-weight:600;color:{ColourTextPrime};'>{scheduledDate}</span>
")}
{Para("Please review this agent's session load in the management portal and consider reassigning some sessions to other available agents in the same ward.")}
{Divider()}
{SmallNote("This is an automated alert from the Romah Estates Smart Housing Management System.")}";

        return WrapInLayout($"Agent Capacity Alert — {scheduledDate}", inner);
    }
}