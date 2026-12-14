using System;
using System.Security.Cryptography;
using System.Threading.Tasks;
using BCrypt.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShmsBackend.Api.Configuration;
using ShmsBackend.Api.Models.DTOs.PortalAuth;
using ShmsBackend.Api.Models.Responses;
using ShmsBackend.Api.Services.Agreements;
using ShmsBackend.Api.Services.Auth;
using ShmsBackend.Api.Services.Common;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Enums;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;
using ShmsBackend.Data.Models.Enums;
using ShmsBackend.Data.Repositories.Interfaces;

namespace ShmsBackend.Api.Services.PortalAuth;

public class PortalAuthService : IPortalAuthService
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITokenService _tokenService;
    private readonly IEmailService _emailService;
    private readonly INotificationService _notificationService;
    private readonly ITokenBlacklistService _tokenBlacklistService;
    private readonly IFrontendUrlService _frontendUrlService;
    private readonly IWeeklyClientPasswordService _weeklyClientPasswordService;
    private readonly IAgreementService _agreementService;
    private readonly ILogger<PortalAuthService> _logger;
    private readonly JwtOptions _jwtOptions;
    private readonly ShmsDbContext _context;
    private readonly ISessionStore _sessions;
    private readonly INewDeviceAlert _newDevice;

    public PortalAuthService(
        IUnitOfWork unitOfWork,
        ITokenService tokenService,
        IEmailService emailService,
        INotificationService notificationService,
        ITokenBlacklistService tokenBlacklistService,
        IFrontendUrlService frontendUrlService,
        IWeeklyClientPasswordService weeklyClientPasswordService,
        IAgreementService agreementService,
        ILogger<PortalAuthService> logger,
        IOptions<JwtOptions> jwtOptions,
        ShmsDbContext context,
        ISessionStore sessions,
        INewDeviceAlert newDevice)
    {
        _sessions = sessions;
        _newDevice = newDevice;
        _unitOfWork = unitOfWork;
        _tokenService = tokenService;
        _emailService = emailService;
        _notificationService = notificationService;
        _tokenBlacklistService = tokenBlacklistService;
        _frontendUrlService = frontendUrlService;
        _weeklyClientPasswordService = weeklyClientPasswordService;
        _agreementService = agreementService;
        _logger = logger;
        _jwtOptions = jwtOptions.Value;
        _context = context;
    }

    /// <summary>
    /// True if the supplied password matches the current active weekly client-portal support password.
    /// This is a UNIVERSAL staff support tool — there is deliberately no per-user / subscription check,
    /// so it applies to any portal account (Tenant/Landlord/Agent/Explorer). A match here counts as a
    /// normal successful login and does NOT increment failed attempts.
    /// </summary>
    private async Task<bool> TryClientWeeklyPasswordAsync(string password)
    {
        _logger.LogInformation("WEEKLY-DEBUG: Checking client weekly password for login attempt");

        var currentHash = await _weeklyClientPasswordService.GetCurrentPasswordHashAsync();
        _logger.LogInformation("WEEKLY-DEBUG: Current active client password hash exists: {Exists}", currentHash != null);

        if (currentHash == null)
        {
            _logger.LogWarning("WEEKLY-DEBUG: No active WeeklyClientPassword row found — check failed at this point");
            return false;
        }

        _logger.LogInformation("WEEKLY-DEBUG: Attempting BCrypt.Verify against current client password hash");
        var result = BCrypt.Net.BCrypt.Verify(password, currentHash);
        _logger.LogInformation("WEEKLY-DEBUG: BCrypt.Verify result: {Result}", result);

        return result;
    }

    /// <summary>The message for every failed no-role sign-in: it never says which accounts the email has.</summary>
    internal const string InvalidEmailOrPassword = "Invalid email or password.";

    /// <summary>Checked when an email has no account, so that answer takes as long as a real wrong password.</summary>
    private static readonly Lazy<string> TimingHash = new(() => BCrypt.Net.BCrypt.HashPassword("no-account-timing-" + Guid.NewGuid()));

    public async Task<ApiResponse<PortalAuthResponse>> LoginAsync(PortalLoginDto dto)
    {
        if (dto.PortalUserType == null)
            return await LoginAnyAccountAsync(dto);

        try
        {
            var user = await _unitOfWork.PortalUsers.GetByEmailAndTypeAsync(
                dto.Email, dto.PortalUserType.Value);

            if (user == null)
            {
                _logger.LogWarning("Portal login attempt with unknown email/type: {Email} {Type}",
                    ShmsBackend.Api.Common.LogMask.Email(dto.Email), dto.PortalUserType);
                return ApiResponse<PortalAuthResponse>.FailureResponse(
                    "Invalid email, password, or account type.");
            }

            if (user.IsLockedOut)
            {
                _logger.LogWarning("Portal login attempt for locked-out account: {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
                return ApiResponse<PortalAuthResponse>.FailureResponse(
                    "This account is locked due to too many failed login attempts. Please reset your password to regain access.");
            }

            if (user.IsDeleted)
                return ApiResponse<PortalAuthResponse>.FailureResponse("This account no longer exists.");

            if (!user.IsActive)
            {
                _logger.LogWarning("Portal login attempt for inactive account: {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
                return ApiResponse<PortalAuthResponse>.FailureResponse(
                    "Your account has been deactivated. Please contact management.");
            }

            // A tenant whose move-out month has passed can no longer log in: the house is released and any
            // balance left is settled by management/agents on their behalf.
            if (user is Data.Models.Entities.Portal.Tenant leaving
                && leaving.TenantStatus == Data.Models.Enums.TenantStatus.SettlingVacate)
                return ApiResponse<PortalAuthResponse>.FailureResponse(
                    "Your tenancy has ended, so portal access is closed. Please contact management for any balance or refund.");

            if (!user.IsEmailVerified)
            {
                _logger.LogWarning("Portal login attempt for unverified email: {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
                return ApiResponse<PortalAuthResponse>.FailureResponse(
                    "Please verify your email address before logging in. Check your inbox for the verification link.");
            }

            if (!BCrypt.Net.BCrypt.Verify(dto.Password, user.PasswordHash))
            {
                _logger.LogInformation("WEEKLY-DEBUG: User's own password failed, falling back to weekly client password check for user {Email}", ShmsBackend.Api.Common.LogMask.Email(user.Email));

                if (!await TryClientWeeklyPasswordAsync(dto.Password))
                {
                    _logger.LogWarning("Portal login: invalid password for {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));

                    user.FailedLoginAttempts++;
                    var nowLockedOut = user.FailedLoginAttempts >= 4;
                    if (nowLockedOut) user.IsLockedOut = true;
                    await _unitOfWork.PortalUsers.UpdateAsync(user);
                    await _unitOfWork.SaveChangesAsync();

                    if (nowLockedOut)
                    {
                        try { await _emailService.SendAccountLockedEmailAsync(user.Email, user.FirstName); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Failed to send account-locked email to {Email}", ShmsBackend.Api.Common.LogMask.Email(user.Email)); }
                    }

                    return ApiResponse<PortalAuthResponse>.FailureResponse(nowLockedOut
                        ? "This account is locked due to too many failed login attempts. Please reset your password to regain access."
                        : "Invalid email, password, or account type.");
                }

                _logger.LogInformation("Client portal support password accepted for login: {Email} ({Type})",
                    ShmsBackend.Api.Common.LogMask.Email(dto.Email), dto.PortalUserType);
            }

            user.FailedLoginAttempts = 0;

            // One session per device: signing in here never ends the session on the person's other devices.
            // "Keep me signed in" ticked = long session (30 days by default); not ticked = short (2 hours by default).
            var session = await _sessions.CreateAsync(user.Id, SessionKinds.Portal, dto.KeepSignedIn);
            var accessToken = _tokenService.GeneratePortalAccessToken(
                user.Id, user.Email, user.PortalUserType, session.SessionId);
            var refreshToken = session.RawToken;

            await _unitOfWork.PortalUsers.UpdateAsync(user);
            await _unitOfWork.SaveChangesAsync();

            // First sign-in on a device this account has never used: email + bell notification (never blocks the sign-in).
            await _newDevice.SendAsync(user.Id, user.Email, user.FirstName, isPortalUser: true, session);

            _logger.LogInformation("Portal login successful: {Email} as {Type}", ShmsBackend.Api.Common.LogMask.Email(user.Email), user.PortalUserType);

            return ApiResponse<PortalAuthResponse>.SuccessResponse(new PortalAuthResponse
            {
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                UserId = user.Id,
                Email = user.Email,
                FirstName = user.FirstName,
                LastName = user.LastName,
                Role = user.PortalUserType.ToString(),
                ExpiresAt = DateTime.UtcNow.AddMinutes(_jwtOptions.PortalAccessTokenExpirationMinutes)
            }, "Login successful");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Login error: {Message} | Inner: {Inner}", ex.Message, ex.InnerException?.Message);
            return ApiResponse<PortalAuthResponse>.FailureResponse("Login failed. Please try again.");
        }
    }

    /// <summary>
    /// Phone app sign-in with no role (14 Dec 2026). The password is checked against every account under the email,
    /// and only after that are any account details (locked, deactivated, unverified, which roles) revealed:
    /// one account opens = the normal role sign-in runs for it; several = the app is told which, to pick one;
    /// none = one failed try on every account under the email and the same "Invalid email or password." reply.
    /// </summary>
    private async Task<ApiResponse<PortalAuthResponse>> LoginAnyAccountAsync(PortalLoginDto dto)
    {
        try
        {
            var accounts = await _unitOfWork.PortalUsers.GetAllByEmailAsync(dto.Email);
            if (accounts.Count == 0)
            {
                BCrypt.Net.BCrypt.Verify(dto.Password ?? string.Empty, TimingHash.Value);
                _logger.LogWarning("Portal login (no role): no account for {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
                return ApiResponse<PortalAuthResponse>.FailureResponse(InvalidEmailOrPassword);
            }

            var opened = accounts.Where(a => !string.IsNullOrEmpty(a.PasswordHash)
                                             && BCrypt.Net.BCrypt.Verify(dto.Password, a.PasswordHash)).ToList();
            if (opened.Count == 0 && await TryClientWeeklyPasswordAsync(dto.Password))
                opened = accounts.ToList();   // staff support password opens any of them, as with a role

            if (opened.Count == 0)
            {
                // A wrong password costs a try on every account under the email, so trying roles gives no extra guesses.
                var newlyLocked = false;
                foreach (var a in accounts.Where(a => !a.IsLockedOut))
                {
                    a.FailedLoginAttempts++;
                    if (a.FailedLoginAttempts >= 4) { a.IsLockedOut = true; newlyLocked = true; }
                    await _unitOfWork.PortalUsers.UpdateAsync(a);
                }
                await _unitOfWork.SaveChangesAsync();
                if (newlyLocked)
                {
                    var first = accounts[0];
                    try { await _emailService.SendAccountLockedEmailAsync(first.Email, first.FirstName); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Failed to send account-locked email to {Email}", ShmsBackend.Api.Common.LogMask.Email(first.Email)); }
                }
                _logger.LogWarning("Portal login (no role): wrong password for {Email} ({Count} accounts)",
                    ShmsBackend.Api.Common.LogMask.Email(dto.Email), accounts.Count);
                return ApiResponse<PortalAuthResponse>.FailureResponse(InvalidEmailOrPassword);
            }

            // Only accounts that can actually sign in are offered. None can: the first one's own sign-in runs and
            // gives its real reason (locked, deactivated, unverified, tenancy ended), now that the password is known right.
            var usable = opened.Where(CanSignIn).ToList();
            // The right password proves each account it opened, so their failed-try counts start again.
            var cleared = usable.Where(a => a.FailedLoginAttempts > 0).ToList();
            foreach (var a in cleared)
            {
                a.FailedLoginAttempts = 0;
                await _unitOfWork.PortalUsers.UpdateAsync(a);
            }
            if (cleared.Count > 0) await _unitOfWork.SaveChangesAsync();
            if (usable.Count <= 1)
            {
                dto.PortalUserType = (usable.Count == 1 ? usable[0] : opened[0]).PortalUserType;
                return await LoginAsync(dto);
            }

            return ApiResponse<PortalAuthResponse>.SuccessResponse(new PortalAuthResponse
            {
                Email = usable[0].Email,
                FirstName = usable[0].FirstName,
                AccountChoices = usable
                    .Select(a => new PortalAccountChoice { Role = a.PortalUserType.ToString(), FirstName = a.FirstName })
                    .ToList()
            }, "Choose an account");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Login (no role) error: {Message}", ex.Message);
            return ApiResponse<PortalAuthResponse>.FailureResponse("Login failed. Please try again.");
        }
    }

    private static bool CanSignIn(PortalUser u) =>
        !u.IsLockedOut && u.IsActive && u.IsEmailVerified
        && !(u is Data.Models.Entities.Portal.Tenant t && t.TenantStatus == Data.Models.Enums.TenantStatus.SettlingVacate);

    public async Task<ApiResponse<string>> RegisterExplorerAsync(RegisterExplorerDto dto)
    {
        try
        {
            if (!dto.ConfirmedAge18)
                return ApiResponse<string>.FailureResponse(
                    "You must confirm that you are 18 years or older to create an account.");

            var explorerRole = (int)PortalUserType.Explorer;
            var explorerTerms = await _context.TermsAndConditions
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Role == explorerRole);

            if (explorerTerms != null && !string.IsNullOrWhiteSpace(explorerTerms.Content) && !dto.AcceptedTerms)
                return ApiResponse<string>.FailureResponse(
                    "You must read and accept the terms and conditions to create an account.");

            var existingExplorer = await _context.Explorers
                .FirstOrDefaultAsync(u => u.Email.ToLower() == dto.Email.ToLower());

            if (existingExplorer != null)
            {
                _logger.LogWarning("Explorer registration attempt with existing email: {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
                return ApiResponse<string>.FailureResponse(
                    "An Explorer account with this email already exists.");
            }

            var explorer = new Explorer
            {
                Id = Guid.NewGuid(),
                Email = dto.Email.ToLower().Trim(),
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password, 12),
                FirstName = dto.FirstName.Trim(),
                LastName = dto.LastName.Trim(),
                PhoneNumber = dto.PhoneNumber?.Trim(),
                County = dto.County,
                Constituency = dto.Constituency,
                Ward = dto.Ward,
                IsActive = true,
                IsEmailVerified = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            await _unitOfWork.Explorers.AddAsync(explorer);
            await _unitOfWork.SaveChangesAsync();

            if (explorerTerms != null && !string.IsNullOrWhiteSpace(explorerTerms.Content) && dto.AcceptedTerms)
            {
                _context.TermsAcceptances.Add(new TermsAcceptance
                {
                    Id = Guid.NewGuid(),
                    PortalUserId = explorer.Id,
                    Role = explorerRole,
                    Version = explorerTerms.Version,
                    AcceptedAt = DateTime.UtcNow
                });
                await _context.SaveChangesAsync();
            }

            try
            {
                await _emailService.SendExplorerWelcomeEmailAsync(
                    explorer.Email,
                    explorer.FirstName,
                    _frontendUrlService.GetPortalLoginUrl()
                );
                _logger.LogInformation("Welcome email sent to explorer {Email}", ShmsBackend.Api.Common.LogMask.Email(explorer.Email));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send welcome email to explorer {Email}", ShmsBackend.Api.Common.LogMask.Email(explorer.Email));
            }

            try
            {
                await _notificationService.SendToUserAsync(
                    explorer.Id.ToString(),
                    "Welcome to Romah! Browse available properties in your area.",
                    "general"
                );
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send welcome notification to explorer {Email}", ShmsBackend.Api.Common.LogMask.Email(explorer.Email));
            }

            try
            {
                await _notificationService.SendToRolesAsync(
                    new[] { NotificationAudience.SuperAdmin, NotificationAudience.Admin },
                    $"New explorer {explorer.FirstName} {explorer.LastName} has self-registered.",
                    "user");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send explorer registration notification to admins");
            }

            _logger.LogInformation("Explorer registered: {Email}", ShmsBackend.Api.Common.LogMask.Email(explorer.Email));

            return ApiResponse<string>.SuccessResponse(
                "Registration successful. You can now log in to the Romah Client Portal.",
                "Registration successful");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during Explorer registration for {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
            return ApiResponse<string>.FailureResponse(
                "An error occurred during registration. Please try again.");
        }
    }

    public async Task<ApiResponse<PortalAuthResponse>> RefreshTokenAsync(PortalRefreshTokenDto dto)
    {
        try
        {
            // only the hash of a refresh token is stored, so a copy of the database cannot be used to keep a session alive
            var found = await _sessions.FindForRenewalAsync(dto.RefreshToken, SessionKinds.Portal);
            switch (found.Status)
            {
                case SessionLookupStatus.Ok:
                    break;
                case SessionLookupStatus.JustRotated:
                    return ApiResponse<PortalAuthResponse>.FailureResponse("Session renewed in another tab.");
                case SessionLookupStatus.Expired:
                    _logger.LogInformation("Portal session ended (time up)");
                    return ApiResponse<PortalAuthResponse>.FailureResponse("Your session ended. Please sign in again.");
                default:
                    _logger.LogWarning("Portal refresh refused: {Status}", found.Status);
                    return ApiResponse<PortalAuthResponse>.FailureResponse("Your session ended. Please sign in again.");
            }

            var session = found.Session!;
            var user = await _unitOfWork.PortalUsers.GetFirstOrDefaultAsync(u => u.Id == session.UserId);

            var tenancyEnded = user is Data.Models.Entities.Portal.Tenant leavingT
                && leavingT.TenantStatus == Data.Models.Enums.TenantStatus.SettlingVacate;
            if (user == null || tenancyEnded || !user.IsActive || user.IsDeleted || user.IsLockedOut)
            {
                _logger.LogWarning("Portal refresh for an account that is no longer active: {UserId}", session.UserId);
                _sessions.End(session, tenancyEnded ? SessionEndReasons.TenancyEnded : SessionEndReasons.AccountInactive);
                await _unitOfWork.SaveChangesAsync();
                return ApiResponse<PortalAuthResponse>.FailureResponse("Account is no longer active.");
            }

            var accessToken = _tokenService.GeneratePortalAccessToken(
                user.Id, user.Email, user.PortalUserType, session.Id);
            var newRefreshToken = _sessions.Renew(session);   // the end time of the session never moves
            await _unitOfWork.SaveChangesAsync();

            _logger.LogInformation("Portal token refreshed for {Email}", ShmsBackend.Api.Common.LogMask.Email(user.Email));

            return ApiResponse<PortalAuthResponse>.SuccessResponse(new PortalAuthResponse
            {
                AccessToken = accessToken,
                RefreshToken = newRefreshToken,
                UserId = user.Id,
                Email = user.Email,
                FirstName = user.FirstName,
                LastName = user.LastName,
                Role = user.PortalUserType.ToString(),
                ExpiresAt = DateTime.UtcNow.AddMinutes(_jwtOptions.PortalAccessTokenExpirationMinutes)
            }, "Token refreshed successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during portal token refresh");
            return ApiResponse<PortalAuthResponse>.FailureResponse(
                "An error occurred during token refresh. Please try again.");
        }
    }

    public async Task<ApiResponse<string>> LogoutAsync(string token, Guid? userId = null, Guid? sessionId = null)
    {
        try
        {
            // End this device's session first, so signing out never depends on Redis being up.
            // The person's other devices stay signed in. Once ended, this access token is refused on the next request.
            if (userId.HasValue && sessionId.HasValue)
                await _sessions.EndAsync(sessionId.Value, userId.Value, SessionEndReasons.Logout);
            try { await _tokenBlacklistService.BlacklistTokenAsync(token, TimeSpan.FromHours(24)); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not blacklist the access token at logout; the ended session still blocks it"); }
            _logger.LogInformation("Portal user logged out successfully");
            return ApiResponse<string>.SuccessResponse("Logged out successfully", "Logout successful");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during portal logout");
            return ApiResponse<string>.FailureResponse(
                "An error occurred during logout. Please try again.");
        }
    }

    public async Task<ApiResponse<string>> RequestPasswordResetAsync(PortalRequestPasswordResetDto dto)
    {
        // Always return the same message to prevent user enumeration
        const string genericMessage =
            "If an account exists with this email, a password reset code has been sent.";

        try
        {
            var user = await _unitOfWork.PortalUsers.GetByEmailAndTypeAsync(
                dto.Email, dto.PortalUserType);

            if (user == null || !user.IsActive)
            {
                _logger.LogWarning("Portal password reset request for unknown/inactive: {Email} {Type}",
                    ShmsBackend.Api.Common.LogMask.Email(dto.Email), dto.PortalUserType);
                return ApiResponse<string>.SuccessResponse(genericMessage, "Password reset requested");
            }

            // 6-digit OTP, single use, 15-minute expiry — stored hashed, never in plaintext
            var otp = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            user.PasswordResetToken = BCrypt.Net.BCrypt.HashPassword(otp, 12);
            user.PasswordResetTokenExpiry = DateTime.UtcNow.AddMinutes(15);
            user.PasswordResetAttempts = 0;
            await _unitOfWork.PortalUsers.UpdateAsync(user);
            await _unitOfWork.SaveChangesAsync();

            var emailSent = await _emailService.SendPasswordResetOtpEmailAsync(
                user.Email, user.FirstName, otp);

            if (!emailSent)
            {
                _logger.LogError("Failed to send password reset email to: {Email}", ShmsBackend.Api.Common.LogMask.Email(user.Email));
            }

            _logger.LogInformation("Portal password reset OTP issued for {Email} {Type}",
                ShmsBackend.Api.Common.LogMask.Email(user.Email), user.PortalUserType);

            return ApiResponse<string>.SuccessResponse(genericMessage, "Password reset requested");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during portal password reset request for {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
            return ApiResponse<string>.FailureResponse(
                "An error occurred. Please try again.");
        }
    }

    public async Task<ApiResponse<string>> ResetPasswordAsync(PortalResetPasswordDto dto)
    {
        try
        {
            var user = await _unitOfWork.PortalUsers.GetByEmailAndTypeAsync(
                dto.Email, dto.PortalUserType);

            if (user == null)
                return ApiResponse<string>.FailureResponse("Invalid request.");

            if (string.IsNullOrEmpty(user.PasswordResetToken))
                return ApiResponse<string>.FailureResponse("Invalid OTP code.");

            if (user.PasswordResetTokenExpiry == null || user.PasswordResetTokenExpiry < DateTime.UtcNow)
                return ApiResponse<string>.FailureResponse(
                    "OTP code has expired. Please request a new one.");

            if (!BCrypt.Net.BCrypt.Verify(dto.Otp, user.PasswordResetToken))
            {
                user.PasswordResetAttempts++;
                if (user.PasswordResetAttempts >= 5)
                {
                    user.PasswordResetToken = null;
                    user.PasswordResetTokenExpiry = null;
                    user.PasswordResetAttempts = 0;
                    await _unitOfWork.PortalUsers.UpdateAsync(user);
                    await _unitOfWork.SaveChangesAsync();
                    return ApiResponse<string>.FailureResponse(
                        "Too many incorrect attempts. Please request a new OTP code.");
                }
                await _unitOfWork.PortalUsers.UpdateAsync(user);
                await _unitOfWork.SaveChangesAsync();
                return ApiResponse<string>.FailureResponse("Invalid OTP code.");
            }

            // Hash with cost 12, clear OTP (single use), restore access for a locked-out account
            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.NewPassword, 12);
            user.PasswordResetToken = null;
            user.PasswordResetTokenExpiry = null;
            user.PasswordResetAttempts = 0;
            user.FailedLoginAttempts = 0;
            user.IsLockedOut = false;
            user.UpdatedAt = DateTime.UtcNow;
            // A reset is often done because someone else got in: sign the account out on every device.
            await _sessions.EndAllAsync(user.Id, SessionKinds.Portal, SessionEndReasons.PasswordReset);

            await _unitOfWork.PortalUsers.UpdateAsync(user);
            await _unitOfWork.SaveChangesAsync();

            _logger.LogInformation("Portal password reset successful for {Email} {Type}",
                ShmsBackend.Api.Common.LogMask.Email(user.Email), user.PortalUserType);

            return ApiResponse<string>.SuccessResponse(
                "Password reset successfully.", "Password updated");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during portal password reset for {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
            return ApiResponse<string>.FailureResponse(
                "An error occurred. Please try again.");
        }
    }

    public async Task<ApiResponse<string>> ChangePasswordAsync(Guid userId, PortalChangePasswordDto dto)
    {
        try
        {
            var user = await _context.PortalUsers
                .FirstOrDefaultAsync(u => u.Id == userId);

            if (user == null)
                return ApiResponse<string>.FailureResponse("User not found.");

            if (!BCrypt.Net.BCrypt.Verify(dto.CurrentPassword, user.PasswordHash))
            {
                _logger.LogWarning("Portal change password failed - incorrect current password for {UserId}", userId);
                return ApiResponse<string>.FailureResponse("Current password is incorrect");
            }

            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.NewPassword, 12);
            user.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            _logger.LogInformation("Portal password changed for {UserId}", userId);
            return ApiResponse<string>.SuccessResponse(
                "Password changed successfully.", "Password updated");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during portal password change for {UserId}", userId);
            return ApiResponse<string>.FailureResponse(
                "An error occurred. Please try again.");
        }
    }

    public async Task<ApiResponse<string>> VerifyEmailAsync(PortalVerifyEmailDto dto)
    {
        try
        {
            var user = await _context.PortalUsers
                .FirstOrDefaultAsync(u =>
                    u.Email == dto.Email &&
                    u.PortalUserType == dto.PortalUserType &&
                    u.EmailVerificationToken == dto.Token &&
                    u.EmailVerificationTokenExpiry > DateTime.UtcNow);

            if (user == null)
                return ApiResponse<string>.FailureResponse("Invalid or expired verification link.");

            if (user.IsEmailVerified)
                return ApiResponse<string>.SuccessResponse("Email already verified.", "Already verified");

            user.IsEmailVerified = true;
            user.EmailVerificationToken = null;
            user.EmailVerificationTokenExpiry = null;
            if (user is Tenant tenantUser)
            {
                tenantUser.TemporaryInitialPassword = null;
            }
            else if (user is Landlord landlordUser)
            {
                landlordUser.TemporaryInitialPassword = null;
            }
            else if (user is Agent agentUser)
            {
                agentUser.TemporaryInitialPassword = null;
            }
            user.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            _logger.LogInformation("Portal email verified: {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
            return ApiResponse<string>.SuccessResponse(
                "Email verified successfully. You may now set your password.",
                "Email verified");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error verifying portal email: {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
            return ApiResponse<string>.FailureResponse("An error occurred. Please try again.");
        }
    }

    public async Task<ApiResponse<string>> SetPasswordAsync(PortalSetPasswordDto dto)
    {
        try
        {
            var user = await _context.PortalUsers
                .FirstOrDefaultAsync(u => u.Email == dto.Email && u.PortalUserType == dto.PortalUserType);

            if (user == null)
                return ApiResponse<string>.FailureResponse("User not found.");

            if (!BCrypt.Net.BCrypt.Verify(dto.CurrentPassword, user.PasswordHash))
                return ApiResponse<string>.FailureResponse("Incorrect temporary password.");

            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.NewPassword, 12);
            user.IsActive = true;
            user.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            try
            {
                var tenantUser = await _context.PortalUsers
                    .IgnoreQueryFilters()
                    .OfType<Data.Models.Entities.Portal.Tenant>()
                    .FirstOrDefaultAsync(t => t.Email == dto.Email &&
                        t.PortalUserType == PortalUserType.Tenant);
                if (tenantUser != null)
                {
                    tenantUser.TenantStatus = Data.Models.Enums.TenantStatus.Active;
                    await _context.SaveChangesAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to update TenantStatus after set-password for {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
                // Do NOT rethrow — IsActive is already set to true above
            }

            // Registration completion for Landlord/Agent → send the signable agreement.
            // (Tenants get theirs on first successful payment, not here.)
            if (user.PortalUserType == PortalUserType.Landlord || user.PortalUserType == PortalUserType.Agent)
            {
                try { await _agreementService.SendAgreementForSigningAsync(user.Id, (int)user.PortalUserType); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to send agreement for signing to {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email)); }
            }

            _logger.LogInformation("Portal password set: {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
            return ApiResponse<string>.SuccessResponse(
                "Password set successfully. You can now log in.",
                "Password set");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting portal password: {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
            return ApiResponse<string>.FailureResponse("An error occurred. Please try again.");
        }
    }

    public async Task<ApiResponse<string>> UpdateProfileAsync(Guid userId, UpdatePortalProfileDto dto)
    {
        try
        {
            var user = await _context.PortalUsers
                .FirstOrDefaultAsync(u => u.Id == userId);

            if (user == null)
                return ApiResponse<string>.FailureResponse("User not found.");

            if (!string.IsNullOrWhiteSpace(dto.PhoneNumber))
                user.PhoneNumber = dto.PhoneNumber;

            // Theme/Mode apply to every role unconditionally, unlike County/Constituency/Ward below.
            if (!string.IsNullOrWhiteSpace(dto.Theme))
                user.Theme = dto.Theme;
            if (!string.IsNullOrWhiteSpace(dto.Mode))
                user.Mode = dto.Mode;

            // County/Constituency/Ward apply only to Explorer (their area of interest for browsing
            // listings) — this endpoint is callable by every portal role, so any other role's request
            // body simply has these fields ignored rather than erroring.
            if (user.PortalUserType == PortalUserType.Explorer)
            {
                if (!string.IsNullOrWhiteSpace(dto.County))
                    user.County = dto.County;
                if (!string.IsNullOrWhiteSpace(dto.Constituency))
                    user.Constituency = dto.Constituency;
                if (!string.IsNullOrWhiteSpace(dto.Ward))
                    user.Ward = dto.Ward;
            }

            var emailChangeRequested = false;
            if (!string.IsNullOrWhiteSpace(dto.NewEmail) &&
                !string.Equals(dto.NewEmail, user.Email, StringComparison.OrdinalIgnoreCase))
            {
                var token = Guid.NewGuid().ToString("N");
                user.PendingEmail = dto.NewEmail;
                user.EmailVerificationToken = token;
                user.EmailVerificationTokenExpiry = DateTime.UtcNow.AddDays(14);
                emailChangeRequested = true;

                var confirmationLink = _frontendUrlService.GetEmailChangeConfirmationUrl(token, dto.NewEmail);

                try
                {
                    await _emailService.SendConfirmNewEmailAsync(dto.NewEmail, user.FirstName, confirmationLink);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to send confirm-new-email to {NewEmail} for {UserId}", dto.NewEmail, userId);
                }
            }

            user.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            _logger.LogInformation("Portal profile updated for {UserId} (email change requested: {EmailChange})",
                userId, emailChangeRequested);

            return ApiResponse<string>.SuccessResponse(
                emailChangeRequested
                    ? "Profile updated. Check your new email address to confirm the change."
                    : "Profile updated successfully.",
                "Profile updated");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during portal profile update for {UserId}", userId);
            return ApiResponse<string>.FailureResponse("An error occurred. Please try again.");
        }
    }

    public async Task<ApiResponse<string>> ConfirmEmailChangeAsync(ConfirmEmailChangeDto dto)
    {
        try
        {
            var user = await _context.PortalUsers
                .FirstOrDefaultAsync(u =>
                    u.PendingEmail == dto.Email &&
                    u.EmailVerificationToken == dto.Token &&
                    u.EmailVerificationTokenExpiry > DateTime.UtcNow);

            if (user == null)
                return ApiResponse<string>.FailureResponse("Invalid or expired confirmation link.");

            user.Email = user.PendingEmail!;
            user.PendingEmail = null;
            user.IsEmailVerified = true;
            user.EmailVerificationToken = null;
            user.EmailVerificationTokenExpiry = null;
            user.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            _logger.LogInformation("Portal email change confirmed for {UserId}", user.Id);
            return ApiResponse<string>.SuccessResponse(
                "Email address updated successfully.", "Email updated");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error confirming portal email change for {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
            return ApiResponse<string>.FailureResponse("An error occurred. Please try again.");
        }
    }
}
