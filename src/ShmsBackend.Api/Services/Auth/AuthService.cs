using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using BCrypt.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShmsBackend.Api.Configuration;
using ShmsBackend.Api.Models.DTOs.Auth;
using ShmsBackend.Api.Models.DTOs.Email;
using ShmsBackend.Api.Models.Responses;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Common;
using ShmsBackend.Data.Enums;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Repositories.Interfaces;

namespace ShmsBackend.Api.Services.Auth;

public class AuthService : IAuthService
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITokenService _tokenService;
    private readonly IEmailService _emailService;
    private readonly ITokenBlacklistService _tokenBlacklistService;
    private readonly ILogger<AuthService> _logger;
    private readonly IFrontendUrlService _frontendUrlService;
    private readonly IWeeklyPasswordService _weeklyPasswordService;
    private readonly JwtOptions _jwtOptions;
    private readonly ShmsBackend.Api.Services.Security.ISecurityEventService _events;
    private readonly ShmsBackend.Api.Services.Security.ILoginOtpService _otp;
    private readonly ISessionStore _sessions;
    private readonly INewDeviceAlert _newDevice;

    public AuthService(
        IUnitOfWork unitOfWork,
        ITokenService tokenService,
        IEmailService emailService,
        ITokenBlacklistService tokenBlacklistService,
        ILogger<AuthService> logger,
        IFrontendUrlService frontendUrlService,
        IWeeklyPasswordService weeklyPasswordService,
        IOptions<JwtOptions> jwtOptions,
        ShmsBackend.Api.Services.Security.ISecurityEventService events,
        ShmsBackend.Api.Services.Security.ILoginOtpService otp,
        ISessionStore sessions,
        INewDeviceAlert newDevice)
    {
        _sessions = sessions;
        _newDevice = newDevice;
        _events = events;
        _otp = otp;
        _unitOfWork = unitOfWork;
        _tokenService = tokenService;
        _emailService = emailService;
        _tokenBlacklistService = tokenBlacklistService;
        _logger = logger;
        _frontendUrlService = frontendUrlService;
        _weeklyPasswordService = weeklyPasswordService;
        _jwtOptions = jwtOptions.Value;
    }

    /// <summary>
    /// True if this admin is subscribed to the weekly shared password AND the supplied password
    /// matches the current active weekly password. Used as an alternate credential at login —
    /// a match here counts as a normal successful login and does NOT increment failed attempts.
    /// </summary>
    private async Task<bool> TryWeeklyPasswordAsync(Guid adminId, string password)
    {
        if (!await _weeklyPasswordService.IsSubscribedAsync(adminId))
            return false;

        var weeklyHash = await _weeklyPasswordService.GetCurrentPasswordHashAsync();
        return !string.IsNullOrEmpty(weeklyHash)
            && BCrypt.Net.BCrypt.Verify(password, weeklyHash);
    }

    /// <summary>Checked when an email has no staff account on that page, so the answer takes as long as a real wrong password.</summary>
    private static readonly Lazy<string> TimingHash = new(() => BCrypt.Net.BCrypt.HashPassword("no-account-timing-" + Guid.NewGuid()));

    private const string InvalidEmailOrPassword = "Invalid email or password.";

    /// <summary>The roles each sign-in page accepts: the separate staff page SuperAdmin and Admin, the public page the rest.</summary>
    internal static bool AllowedOnPage(UserType type, bool staffPortal) =>
        (type is UserType.SuperAdmin or UserType.Admin) == staffPortal;

    /// <summary>TEMPORARY switch (29 Dec 2026): true skips the staff second sign-in step. Never works outside Development.</summary>
    private static readonly bool SkipSecondStepTemporarily = true;

    private static bool IsDevelopmentMachine() =>
        string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"), "Development", StringComparison.OrdinalIgnoreCase);

    public async Task<ApiResponse<AuthResponse>> LoginAsync(LoginDto loginDto, string? ip = null)
    {
        if (loginDto.SelectedUserType == null)
            return await LoginAnyAccountAsync(loginDto, ip);

        try
        {
            var admin = await _unitOfWork.Admins.GetByEmailAndTypeAsync(
                loginDto.Email, loginDto.SelectedUserType.Value);

            if (admin == null)
            {
                _logger.LogWarning("Login attempt with non-existent email/type: {Email} - {UserType}",
                    ShmsBackend.Api.Common.LogMask.Email(loginDto.Email), loginDto.SelectedUserType);
                return ApiResponse<AuthResponse>.FailureResponse("Invalid email, password, or user type");
            }

            if (admin.IsLockedOut)
            {
                _logger.LogWarning("Login attempt for locked-out account: {Email}", ShmsBackend.Api.Common.LogMask.Email(loginDto.Email));
                return ApiResponse<AuthResponse>.FailureResponse(
                    "This account is locked due to too many failed login attempts. Please reset your password to regain access.");
            }

            if (admin.IsDeleted)
                return ApiResponse<AuthResponse>.FailureResponse("This account no longer exists.");

            if (!admin.IsActive)
            {
                _logger.LogWarning("Login attempt for inactive user: {Email}", ShmsBackend.Api.Common.LogMask.Email(loginDto.Email));
                return ApiResponse<AuthResponse>.FailureResponse("Account is inactive. Please contact support.");
            }

            if (!admin.IsEmailVerified)
            {
                _logger.LogWarning("Login attempt for unverified email: {Email}", ShmsBackend.Api.Common.LogMask.Email(loginDto.Email));
                return ApiResponse<AuthResponse>.FailureResponse(
                    "Email not verified. Please check your email for a verification link.");
            }

            if (!BCrypt.Net.BCrypt.Verify(loginDto.Password, admin.PasswordHash))
            {
                if (!await TryWeeklyPasswordAsync(admin.Id, loginDto.Password))
                {
                    _logger.LogWarning("Invalid password for: {Email}", ShmsBackend.Api.Common.LogMask.Email(loginDto.Email));

                    admin.FailedLoginAttempts++;
                    var nowLockedOut = admin.FailedLoginAttempts >= 4;
                    if (nowLockedOut) admin.IsLockedOut = true;
                    await _unitOfWork.Admins.UpdateAsync(admin);
                    await _unitOfWork.SaveChangesAsync();

                    if (nowLockedOut)
                    {
                        await _events.RecordAsync("Auth", "LoginLockout", admin is SuperAdmin ? "Critical" : "High",
                            $"{admin.UserType} account locked after repeated wrong passwords ({admin.Email}).",
                            admin.Id.ToString(), admin.UserType.ToString());
                        try { await _emailService.SendAccountLockedEmailAsync(admin.Email, admin.FirstName); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Failed to send account-locked email to {Email}", ShmsBackend.Api.Common.LogMask.Email(admin.Email)); }
                    }

                    return ApiResponse<AuthResponse>.FailureResponse(nowLockedOut
                        ? "This account is locked due to too many failed login attempts. Please reset your password to regain access."
                        : "Invalid email, password, or user type");
                }

                _logger.LogInformation("Weekly shared password accepted for login: {Email}", ShmsBackend.Api.Common.LogMask.Email(loginDto.Email));
            }

            admin.FailedLoginAttempts = 0;
            await _unitOfWork.Admins.UpdateAsync(admin);
            await _unitOfWork.SaveChangesAsync();

            // TEMPORARY (29 Dec 2026, Ronald lost his phone): the second step (authenticator or emailed code) is
            // switched off, on a developer machine only. Set SkipSecondStepTemporarily back to false to turn it on again.
            if (SkipSecondStepTemporarily && IsDevelopmentMachine())
            {
                _logger.LogWarning("Second sign-in step skipped (temporary, Development only) for {Email}", ShmsBackend.Api.Common.LogMask.Email(loginDto.Email));
                return await CompleteLoginAsync(admin);
            }

            // Email and password are correct for this role. No tokens are issued and nothing says who the user is
            // until the second step is done. An account that has its authenticator app asks for the app code only
            // (no email is sent). An account without one gets the emailed code once, then must set the app up.
            if (admin.TotpEnabledAt != null)
            {
                var cid = await _otp.IssueAuthenticatorAsync(admin, ip);
                return ApiResponse<AuthResponse>.SuccessResponse(new AuthResponse
                {
                    RequiresOtp = true, ChallengeId = cid, Method = "authenticator"
                }, "Enter the code from your authenticator app");
            }
            var issued = await _otp.IssueAsync(admin, ip);
            return ApiResponse<AuthResponse>.SuccessResponse(new AuthResponse
            {
                RequiresOtp = true,
                Method = "email",
                ChallengeId = issued.ChallengeId,
                ResendAfterSeconds = issued.ResendAfterSeconds,
                CodeValidMinutes = issued.ValidMinutes,
                MaskedEmail = issued.MaskedEmail
            }, "Enter the code we emailed you");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during login for email: {Email}", ShmsBackend.Api.Common.LogMask.Email(loginDto.Email));
            return ApiResponse<AuthResponse>.FailureResponse("An error occurred during login. Please try again.");
        }
    }

    /// <summary>
    /// Staff sign-in with no role (25 Dec 2026, same rules as the client portal). The password is checked against every staff
    /// account under the email that this page allows, and only after that is anything about them revealed:
    /// one account opens = the normal role sign-in runs for it (its code step follows); several = "Which account?";
    /// none = one failed try on each of those accounts and the same "Invalid email or password." reply.
    /// </summary>
    private async Task<ApiResponse<AuthResponse>> LoginAnyAccountAsync(LoginDto dto, string? ip)
    {
        try
        {
            var accounts = (await _unitOfWork.Admins.GetAllByEmailAsync(dto.Email))
                .Where(a => !a.IsDeleted && AllowedOnPage(a.UserType, dto.StaffPortal))
                .ToList();
            if (accounts.Count == 0)
            {
                BCrypt.Net.BCrypt.Verify(dto.Password ?? string.Empty, TimingHash.Value);
                _logger.LogWarning("Staff login (no role): no account on this page for {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
                return ApiResponse<AuthResponse>.FailureResponse(InvalidEmailOrPassword);
            }

            var opened = new List<Admin>();
            foreach (var a in accounts)
            {
                var ok = !string.IsNullOrEmpty(a.PasswordHash) && BCrypt.Net.BCrypt.Verify(dto.Password, a.PasswordHash);
                if (ok || await TryWeeklyPasswordAsync(a.Id, dto.Password)) opened.Add(a);
            }

            if (opened.Count == 0)
            {
                // A wrong password costs a try on every account it was checked against, so leaving the role out gives no extra guesses.
                var newlyLocked = new List<Admin>();
                foreach (var a in accounts.Where(a => !a.IsLockedOut))
                {
                    a.FailedLoginAttempts++;
                    if (a.FailedLoginAttempts >= 4) { a.IsLockedOut = true; newlyLocked.Add(a); }
                    await _unitOfWork.Admins.UpdateAsync(a);
                }
                await _unitOfWork.SaveChangesAsync();
                foreach (var a in newlyLocked)
                    await _events.RecordAsync("Auth", "LoginLockout", a is SuperAdmin ? "Critical" : "High",
                        $"{a.UserType} account locked after repeated wrong passwords ({a.Email}).",
                        a.Id.ToString(), a.UserType.ToString());
                if (newlyLocked.Count > 0)
                {
                    try { await _emailService.SendAccountLockedEmailAsync(newlyLocked[0].Email, newlyLocked[0].FirstName); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Failed to send account-locked email to {Email}", ShmsBackend.Api.Common.LogMask.Email(newlyLocked[0].Email)); }
                }
                _logger.LogWarning("Staff login (no role): wrong password for {Email} ({Count} accounts)",
                    ShmsBackend.Api.Common.LogMask.Email(dto.Email), accounts.Count);
                return ApiResponse<AuthResponse>.FailureResponse(newlyLocked.Count > 0
                    ? "This account is locked due to too many failed login attempts. Please reset your password to regain access."
                    : InvalidEmailOrPassword);
            }

            // Only accounts that can actually sign in are offered. None can: the first one's own sign-in runs and gives its
            // real reason (locked, deactivated, unverified), now that the password is known to be right.
            var usable = opened.Where(a => !a.IsLockedOut && a.IsActive && a.IsEmailVerified).ToList();
            if (usable.Count <= 1)
            {
                dto.SelectedUserType = (usable.Count == 1 ? usable[0] : opened[0]).UserType;
                return await LoginAsync(dto, ip);
            }

            return ApiResponse<AuthResponse>.SuccessResponse(new AuthResponse
            {
                AccountChoices = usable
                    .OrderBy(a => a.UserType)
                    .Select(a => new StaffAccountChoice { UserType = a.UserType, FirstName = a.FirstName })
                    .ToList()
            }, "Choose an account");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Staff login (no role) error: {Message}", ex.Message);
            return ApiResponse<AuthResponse>.FailureResponse("Login failed. Please try again.");
        }
    }

    private async Task<ApiResponse<AuthResponse>> CompleteLoginAsync(Admin admin, List<string>? recoveryCodes = null)
    {
        try
        {
            // One session per device: signing in here never ends the person's session on another device.
            // Staff always get the fixed staff length (Security Thresholds), no "keep me signed in".
            var session = await _sessions.CreateAsync(admin.Id, SessionKinds.Admin, keepSignedIn: false);
            var accessToken = _tokenService.GenerateAccessToken(admin.Id, admin.Email, admin.UserType, session.SessionId);
            var refreshToken = session.RawToken;

            admin.RecoveryRequestedAt = null;   // they got in, so an open recovery request is settled
            await _unitOfWork.Admins.UpdateAsync(admin);
            await _unitOfWork.SaveChangesAsync();

            // First sign-in on a device this account has never used: email + bell notification (never blocks the sign-in).
            await _newDevice.SendAsync(admin.Id, admin.Email, admin.FirstName, isPortalUser: false, session);

            var authResponse = new AuthResponse
            {
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                UserId = admin.Id,
                Email = admin.Email,
                FirstName = admin.FirstName,
                LastName = admin.LastName,
                UserType = admin.UserType,
                ExpiresAt = DateTime.UtcNow.AddMinutes(_jwtOptions.AdminAccessTokenExpirationMinutes),
                RecoveryCodes = recoveryCodes
            };

            _logger.LogInformation("User logged in successfully: {Email} as {UserType}",
                ShmsBackend.Api.Common.LogMask.Email(admin.Email), admin.UserType);

            return ApiResponse<AuthResponse>.SuccessResponse(authResponse, "Login successful");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error completing login for {UserId}", admin.Id);
            return ApiResponse<AuthResponse>.FailureResponse("An error occurred during login. Please try again.");
        }
    }

    public async Task<ApiResponse<AuthResponse>> VerifyLoginOtpAsync(VerifyLoginOtpDto dto, string? ip)
    {
        var r = await _otp.VerifyAsync(dto.ChallengeId, dto.Code, ip);
        switch (r.Result)
        {
            case ShmsBackend.Api.Services.Security.OtpResult.Ok:
                // The emailed code proves the mailbox, not the person's device: an account with no authenticator app yet
                // must now set one up. No tokens are issued until that is done.
                if (r.Kind == 0)
                {
                    var enrol = await _otp.IssueEnrolAsync(r.Admin!, ip);
                    return ApiResponse<AuthResponse>.SuccessResponse(new AuthResponse
                    { RequiresEnrolment = true, ChallengeId = enrol, Method = "enrol", FirstName = r.Admin!.FirstName },
                    "Set up your authenticator app to finish signing in");
                }
                return await CompleteLoginAsync(r.Admin!);
            case ShmsBackend.Api.Services.Security.OtpResult.Wrong:
                return ApiResponse<AuthResponse>.FailureResponse(
                    $"That code is not correct. {r.TriesLeft} {(r.TriesLeft == 1 ? "try" : "tries")} left.");
            case ShmsBackend.Api.Services.Security.OtpResult.TooManyTries:
                return ApiResponse<AuthResponse>.FailureResponse("Too many wrong codes. Please sign in again to get a new code.");
            case ShmsBackend.Api.Services.Security.OtpResult.AccountLocked:
                return ApiResponse<AuthResponse>.FailureResponse("This account is locked. Please reset your password to regain access.");
            case ShmsBackend.Api.Services.Security.OtpResult.Expired:
                return ApiResponse<AuthResponse>.FailureResponse("That code has expired. Please sign in again to get a new code.");
            default:
                return ApiResponse<AuthResponse>.FailureResponse("This code is no longer valid. Please sign in again.");
        }
    }

    public async Task<ApiResponse<EnrolSetupDto>> StartEnrolAsync(EnrolStartDto dto)
    {
        var r = await _otp.StartEnrolAsync(dto.ChallengeId);
        if (r.Result != ShmsBackend.Api.Services.Security.OtpResult.Ok)
            return ApiResponse<EnrolSetupDto>.FailureResponse("This set-up link has expired. Please sign in again.");
        return ApiResponse<EnrolSetupDto>.SuccessResponse(new EnrolSetupDto { Secret = r.Secret!, OtpAuthUri = r.Uri!, Account = r.Admin!.Email }, "Scan the QR code with your authenticator app");
    }

    public async Task<ApiResponse<AuthResponse>> ConfirmEnrolAsync(EnrolConfirmDto dto, string? ip)
    {
        var r = await _otp.ConfirmEnrolAsync(dto.ChallengeId, dto.Code, ip);
        switch (r.Result)
        {
            case ShmsBackend.Api.Services.Security.OtpResult.Ok:
                return await CompleteLoginAsync(r.Admin!, r.RecoveryCodes);
            case ShmsBackend.Api.Services.Security.OtpResult.Wrong:
                return ApiResponse<AuthResponse>.FailureResponse($"That code is not correct. {r.TriesLeft} {(r.TriesLeft == 1 ? "try" : "tries")} left. Check that your phone's clock is automatic.");
            case ShmsBackend.Api.Services.Security.OtpResult.TooManyTries:
                return ApiResponse<AuthResponse>.FailureResponse("Too many wrong codes. Please sign in again to restart the set-up.");
            default:
                return ApiResponse<AuthResponse>.FailureResponse("This set-up has expired. Please sign in again.");
        }
    }

    public async Task<ApiResponse<AuthResponse>> ResendLoginOtpAsync(ResendLoginOtpDto dto, string? ip)
    {
        var r = await _otp.ResendAsync(dto.ChallengeId, ip);
        switch (r.Result)
        {
            case ShmsBackend.Api.Services.Security.OtpResult.Ok:
                return ApiResponse<AuthResponse>.SuccessResponse(new AuthResponse
                {
                    RequiresOtp = true, ChallengeId = r.Issued!.ChallengeId, ResendAfterSeconds = r.Issued.ResendAfterSeconds,
                    CodeValidMinutes = r.Issued.ValidMinutes, MaskedEmail = r.Issued.MaskedEmail
                }, "A new code has been sent");
            case ShmsBackend.Api.Services.Security.OtpResult.TooSoon:
                return ApiResponse<AuthResponse>.FailureResponse($"Please wait {r.WaitSeconds} seconds before asking for another code.");
            case ShmsBackend.Api.Services.Security.OtpResult.ResendLimit:
                return ApiResponse<AuthResponse>.FailureResponse("You have asked for too many codes. Please sign in again.");
            default:
                return ApiResponse<AuthResponse>.FailureResponse("This code request is no longer valid. Please sign in again.");
        }
    }

    public async Task<ApiResponse<AuthResponse>> RefreshTokenAsync(RefreshTokenDto refreshTokenDto)
    {
        try
        {
            // only the hash of a refresh token is stored, so a copy of the database cannot be used to keep a session alive
            var found = await _sessions.FindForRenewalAsync(refreshTokenDto.RefreshToken, SessionKinds.Admin);
            switch (found.Status)
            {
                case SessionLookupStatus.Ok:
                    break;
                case SessionLookupStatus.JustRotated:
                    return ApiResponse<AuthResponse>.FailureResponse("Session renewed in another tab.");
                case SessionLookupStatus.Expired:
                    _logger.LogInformation("Staff session ended (time up)");
                    return ApiResponse<AuthResponse>.FailureResponse("Your session ended. Please sign in again.");
                default:
                    _logger.LogWarning("Staff refresh refused: {Status}", found.Status);
                    return ApiResponse<AuthResponse>.FailureResponse("Your session ended. Please sign in again.");
            }

            var session = found.Session!;
            var admin = await _unitOfWork.Admins.GetFirstOrDefaultAsync(a => a.Id == session.UserId);
            if (admin == null || !admin.IsActive || admin.IsDeleted || admin.IsLockedOut)
            {
                _logger.LogWarning("Staff refresh for an account that is no longer active: {UserId}", session.UserId);
                _sessions.End(session, SessionEndReasons.AccountInactive);
                await _unitOfWork.SaveChangesAsync();
                return ApiResponse<AuthResponse>.FailureResponse("Account is no longer active.");
            }

            var accessToken = _tokenService.GenerateAccessToken(admin.Id, admin.Email, admin.UserType, session.Id);
            var newRefreshToken = _sessions.Renew(session);   // the end time of the session never moves
            await _unitOfWork.SaveChangesAsync();

            var authResponse = new AuthResponse
            {
                AccessToken = accessToken,
                RefreshToken = newRefreshToken,
                UserId = admin.Id,
                Email = admin.Email,
                FirstName = admin.FirstName,
                LastName = admin.LastName,
                UserType = admin.UserType,
                ExpiresAt = DateTime.UtcNow.AddMinutes(_jwtOptions.AdminAccessTokenExpirationMinutes)
            };

            _logger.LogInformation("Token refreshed successfully for user: {Email}. New token expires in {ExpirationMinutes} minutes",
                ShmsBackend.Api.Common.LogMask.Email(admin.Email), _jwtOptions.AdminAccessTokenExpirationMinutes);

            return ApiResponse<AuthResponse>.SuccessResponse(authResponse, "Token refreshed successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during token refresh");
            return ApiResponse<AuthResponse>.FailureResponse(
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
            _logger.LogInformation("User logged out successfully");
            return ApiResponse<string>.SuccessResponse("Logged out successfully", "Logout successful");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during logout");
            return ApiResponse<string>.FailureResponse(
                "An error occurred during logout. Please try again.");
        }
    }

    public async Task<ApiResponse<string>> RequestPasswordResetAsync(RequestPasswordResetDto requestPasswordResetDto)
    {
        try
        {
            var admin = await _unitOfWork.Admins.GetByEmailAndTypeAsync(requestPasswordResetDto.Email, requestPasswordResetDto.UserType);

            if (admin == null || !admin.IsActive)
            {
                _logger.LogWarning("Password reset requested for non-existent/inactive email: {Email}",
                    ShmsBackend.Api.Common.LogMask.Email(requestPasswordResetDto.Email));
                return ApiResponse<string>.SuccessResponse(
                    "If an account exists with this email, a password reset link has been sent",
                    "Password reset email sent");
            }

            var otp = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            admin.PasswordResetToken = BCrypt.Net.BCrypt.HashPassword(otp, 12);
            admin.PasswordResetTokenExpiry = DateTime.UtcNow.AddMinutes(15);
            admin.PasswordResetAttempts = 0;
            await _unitOfWork.Admins.UpdateAsync(admin);
            await _unitOfWork.SaveChangesAsync();

            await _emailService.SendPasswordResetOtpEmailAsync(admin.Email, admin.FirstName, otp);

            _logger.LogInformation("Password reset OTP requested for: {Email}", ShmsBackend.Api.Common.LogMask.Email(admin.Email));
            return ApiResponse<string>.SuccessResponse(
                "If an account exists with this email, a password reset link has been sent",
                "Password reset email sent");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during password reset request for email: {Email}",
                ShmsBackend.Api.Common.LogMask.Email(requestPasswordResetDto.Email));
            return ApiResponse<string>.FailureResponse("An error occurred. Please try again.");
        }
    }

    public async Task<ApiResponse<string>> ResetPasswordAsync(ResetPasswordDto dto)
    {
        try
        {
            var admin = await _unitOfWork.Admins.GetByEmailAndTypeAsync(dto.Email, dto.UserType);
            if (admin == null)
                return ApiResponse<string>.FailureResponse("Invalid request.");

            if (string.IsNullOrEmpty(admin.PasswordResetToken))
                return ApiResponse<string>.FailureResponse("Invalid OTP code.");

            if (admin.PasswordResetTokenExpiry == null || admin.PasswordResetTokenExpiry < DateTime.UtcNow)
                return ApiResponse<string>.FailureResponse("OTP code has expired. Please request a new one.");

            if (!BCrypt.Net.BCrypt.Verify(dto.Otp, admin.PasswordResetToken))
            {
                admin.PasswordResetAttempts++;
                if (admin.PasswordResetAttempts >= 5)
                {
                    admin.PasswordResetToken = null;
                    admin.PasswordResetTokenExpiry = null;
                    admin.PasswordResetAttempts = 0;
                    await _unitOfWork.Admins.UpdateAsync(admin);
                    await _unitOfWork.SaveChangesAsync();
                    return ApiResponse<string>.FailureResponse(
                        "Too many incorrect attempts. Please request a new OTP code.");
                }
                await _unitOfWork.Admins.UpdateAsync(admin);
                await _unitOfWork.SaveChangesAsync();
                return ApiResponse<string>.FailureResponse("Invalid OTP code.");
            }

            admin.PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.NewPassword, 12);
            admin.PasswordResetToken = null;
            admin.PasswordResetTokenExpiry = null;
            admin.PasswordResetAttempts = 0;
            admin.FailedLoginAttempts = 0;
            admin.IsLockedOut = false;
            admin.UpdatedAt = DateTime.UtcNow;
            // A reset is often done because someone else got in: sign the account out on every device.
            await _sessions.EndAllAsync(admin.Id, SessionKinds.Admin, SessionEndReasons.PasswordReset);

            await _unitOfWork.Admins.UpdateAsync(admin);
            await _unitOfWork.SaveChangesAsync();

            _logger.LogInformation("Password reset successful for: {Email} type: {Type}", ShmsBackend.Api.Common.LogMask.Email(dto.Email), dto.UserType);
            return ApiResponse<string>.SuccessResponse("Password reset successfully.", "Password updated");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during password reset for: {Email}", ShmsBackend.Api.Common.LogMask.Email(dto.Email));
            return ApiResponse<string>.FailureResponse("An error occurred. Please try again.");
        }
    }

    public async Task<ApiResponse<string>> ChangePasswordAsync(Guid adminId, ChangePasswordDto dto, Guid? keepSessionId = null)
    {
        try
        {
            var admin = await _unitOfWork.Admins.GetByIdAsync(adminId);
            if (admin == null)
                return ApiResponse<string>.FailureResponse("Invalid request.");

            if (!BCrypt.Net.BCrypt.Verify(dto.CurrentPassword, admin.PasswordHash))
            {
                _logger.LogWarning("Change password failed - incorrect current password for admin: {AdminId}", adminId);
                return ApiResponse<string>.FailureResponse("Current password is incorrect");
            }

            admin.PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.NewPassword, 12);
            admin.UpdatedAt = DateTime.UtcNow;

            await _unitOfWork.Admins.UpdateAsync(admin);
            await _unitOfWork.SaveChangesAsync();

            // Every other device signed in as this staff member is signed out; this one stays signed in.
            if (keepSessionId != null)
                await _sessions.EndOthersAsync(admin.Id, SessionKinds.Admin, keepSessionId.Value, SessionEndReasons.PasswordChanged);
            else
            {
                await _sessions.EndAllAsync(admin.Id, SessionKinds.Admin, SessionEndReasons.PasswordChanged);
                await _unitOfWork.SaveChangesAsync();
            }

            _logger.LogInformation("Password changed successfully for admin: {AdminId}", adminId);
            return ApiResponse<string>.SuccessResponse("Password changed successfully.", "Password updated");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during password change for admin: {AdminId}", adminId);
            return ApiResponse<string>.FailureResponse("An error occurred. Please try again.");
        }
    }
}