using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Common;
using ShmsBackend.Api.Models.DTOs.Auth;
using ShmsBackend.Api.Models.Responses;
using ShmsBackend.Api.Services.Common;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.Security;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Enums;
using ShmsBackend.Data.Models.Entities;
using ShmsBackend.Data.Models.Entities.Portal;

namespace ShmsBackend.Api.Services.Auth;

public static class ResetScopes
{
    public const string Client = "Client";                   // tenant, landlord, agent, explorer
    public const string Staff = "Staff";                     // manager, accountant, secretary (public staff page)
    public const string StaffPrivileged = "StaffPrivileged"; // SuperAdmin, Admin (separate staff page only)
}

public interface IPasswordResetService
{
    /// <summary>Starts the request in the background and returns at once, so the answer takes the same time whether or not the email has an account.</summary>
    void Queue(string email, string scope, string? ip, string? userAgent);
    /// <summary>The request itself: finds the accounts, writes a new link and emails it. Nothing it finds is ever returned.</summary>
    Task ProcessRequestAsync(string email, string scope, string? ip, string? userAgent);
    Task<ApiResponse<ResetLinkInfoDto>> OpenAsync(string token, bool privilegedIpAllowed);
    Task<ApiResponse<string>> CompleteAsync(CompleteResetDto dto, bool privilegedIpAllowed, string? ip, string? userAgent);
    Task<ApiResponse<NotMeInfoDto>> OpenNotMeAsync(string token);
    Task<ApiResponse<string>> ConfirmNotMeAsync(string token, string? ip);
}

/// <summary>
/// Password reset by emailed link (1 Jan 2027, #24). The person gives only an email; the reply never says whether it has an account.
/// The link carries a 256-bit random code; only its SHA-256 fingerprint is stored. It lasts 10 minutes, works once, and a newer
/// link cancels the older one. Opening it lists the email's accounts to tick; saving sets the new password on the ticked ones,
/// signs them out everywhere, and sends the notice (email + in-app) with a "This wasn't me" link that locks them until a new reset.
/// Staff accounts with an authenticator also need its code (skipped only while the temporary Development switch is on).
/// </summary>
public class PasswordResetService : IPasswordResetService
{
    public const string ExpiredMessage = "This link has expired or was already used. Ask for a new one.";
    private const int MaxLinksPerHour = 3;
    private const int MaxCodeTries = 5;

    private static readonly HashSet<string> CommonPasswords = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "password1", "password12", "password123", "passw0rd", "12345678", "123456789", "1234567890",
        "12341234", "87654321", "11111111", "00000000", "qwerty123", "qwertyuiop", "asdfghjkl", "iloveyou",
        "abc12345", "abcd1234", "admin123", "welcome1", "welcome123", "letmein1", "sunshine", "football",
        "princess", "monkey123", "baseball", "romah123", "romahestates", "changeme", "trustno1", "kenya123", "nairobi1"
    };

    private readonly ShmsDbContext _db;
    private readonly IEmailService _email;
    private readonly INotificationService _notifications;
    private readonly IFrontendUrlService _urls;
    private readonly ISessionStore _sessions;
    private readonly ISecurityEventService _events;
    private readonly IAuthenticatorService _totp;
    private readonly ISecretProtector _protector;
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _cfg;
    private readonly ILogger<PasswordResetService> _log;

    /// <summary>Test hook: the clock. Defaults to UtcNow.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
    /// <summary>Test hook: whether staff authenticator codes are skipped. Defaults to the temporary Development switch.</summary>
    public Func<bool> SkipStaffCodes { get; set; } = () => AuthService.SecondStepSkipped();

    public PasswordResetService(ShmsDbContext db, IEmailService email, INotificationService notifications, IFrontendUrlService urls,
        ISessionStore sessions, ISecurityEventService events, IAuthenticatorService totp, ISecretProtector protector,
        IServiceScopeFactory scopes, IConfiguration cfg, ILogger<PasswordResetService> log)
    {
        _db = db; _email = email; _notifications = notifications; _urls = urls; _sessions = sessions; _events = events;
        _totp = totp; _protector = protector; _scopes = scopes; _cfg = cfg; _log = log;
    }

    private int LinkMinutes => int.TryParse(_cfg["PasswordReset:LinkMinutes"], out var m) && m is > 0 and <= 60 ? m : 10;
    private int NotMeDays => int.TryParse(_cfg["PasswordReset:NotMeDays"], out var d) && d is > 0 and <= 30 ? d : 7;

    // ---------------- request ----------------

    public void Queue(string email, string scope, string? ip, string? userAgent)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var scopeSvc = _scopes.CreateScope();
                var svc = scopeSvc.ServiceProvider.GetRequiredService<IPasswordResetService>();
                await svc.ProcessRequestAsync(email, scope, ip, userAgent);
            }
            catch (Exception ex) { _log.LogError(ex, "Password reset request failed in the background"); }
        });
    }

    public async Task ProcessRequestAsync(string email, string scope, string? ip, string? userAgent)
    {
        var e = Normalise(email);
        if (e == null) return;
        var now = Clock();

        var accounts = await LoadAccountsAsync(e, scope);
        if (accounts.Count == 0)
        {
            _log.LogInformation("Password reset asked for an email with no {Scope} account: {Email}", scope, LogMask.Email(e));
            return;
        }

        var recent = await _db.PasswordResetLinks.CountAsync(l => l.Email == e && l.Scope == scope && l.Kind == "Reset" && l.CreatedAt > now.AddHours(-1));
        if (recent >= MaxLinksPerHour)
        {
            _log.LogWarning("Password reset links for {Email} ({Scope}) are over the hourly limit; none sent", LogMask.Email(e), scope);
            await _events.RecordAsync("Auth", "PasswordResetLimit", "Medium",
                $"Password reset asked too often for {LogMask.Email(e)} ({scope}); no link sent.", ip: ip);
            return;
        }

        var open = await _db.PasswordResetLinks
            .Where(l => l.Email == e && l.Scope == scope && l.Kind == "Reset" && l.UsedAt == null && l.CancelledAt == null)
            .ToListAsync();
        foreach (var old in open) old.CancelledAt = now;

        var token = NewToken();
        _db.PasswordResetLinks.Add(new PasswordResetLink
        {
            Kind = "Reset", Scope = scope, Email = e, TokenHash = Hash(token),
            CreatedAt = now, ExpiresAt = now.AddMinutes(LinkMinutes),
            IpAddress = Cut(ip, 45), UserAgent = Cut(userAgent, 256)
        });
        await _db.SaveChangesAsync();

        var sent = await _email.SendPasswordResetLinkEmailAsync(e, accounts[0].FirstName, LinkUrl(scope, "reset-password", token));
        if (!sent) _log.LogError("Password reset link email could not be sent to {Email}", LogMask.Email(e));
        await _events.RecordAsync("Auth", "PasswordResetRequested", scope == ResetScopes.StaffPrivileged ? "Medium" : "Low",
            $"Password reset link sent to {LogMask.Email(e)} ({scope}).", ip: ip);
    }

    // ---------------- open the link ----------------

    public async Task<ApiResponse<ResetLinkInfoDto>> OpenAsync(string token, bool privilegedIpAllowed)
    {
        var link = await FindLiveAsync(token, "Reset", privilegedIpAllowed);
        if (link == null) return ApiResponse<ResetLinkInfoDto>.FailureResponse(ExpiredMessage);
        var accounts = await LoadAccountsAsync(link.Email, link.Scope);
        if (accounts.Count == 0) return ApiResponse<ResetLinkInfoDto>.FailureResponse(ExpiredMessage);

        var skip = SkipStaffCodes();
        return ApiResponse<ResetLinkInfoDto>.SuccessResponse(new ResetLinkInfoDto
        {
            Email = link.Email,
            Accounts = accounts.Select(a => new ResetAccountDto
            {
                Role = a.Role, Label = a.Label, FirstName = a.FirstName, NeedsCode = a.NeedsCode && !skip
            }).ToList()
        }, "Choose the accounts to reset");
    }

    // ---------------- save the new password ----------------

    public async Task<ApiResponse<string>> CompleteAsync(CompleteResetDto dto, bool privilegedIpAllowed, string? ip, string? userAgent)
    {
        var link = await FindLiveAsync(dto.Token, "Reset", privilegedIpAllowed);
        if (link == null) return ApiResponse<string>.FailureResponse(ExpiredMessage);

        var accounts = await LoadAccountsAsync(link.Email, link.Scope);
        var wanted = (dto.Roles ?? new List<string>()).Select(r => r?.Trim() ?? "").Where(r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var chosen = accounts.Where(a => wanted.Contains(a.Role, StringComparer.OrdinalIgnoreCase)).ToList();
        if (chosen.Count == 0 || chosen.Count != wanted.Count)
            return ApiResponse<string>.FailureResponse("Choose at least one account to reset.");

        var pw = dto.NewPassword ?? "";
        if (pw.Length < 8) return ApiResponse<string>.FailureResponse("The password must be at least 8 characters.");
        if (pw.Length > 128) return ApiResponse<string>.FailureResponse("The password can be at most 128 characters.");
        if (CommonPasswords.Contains(pw) || pw.Distinct().Count() <= 2)
            return ApiResponse<string>.FailureResponse("This password is too easy to guess. Choose another one.");
        if (chosen.Any(a => !string.IsNullOrEmpty(a.PasswordHash) && BCrypt.Net.BCrypt.Verify(pw, a.PasswordHash)))
            return ApiResponse<string>.FailureResponse("Choose a new password, not the one you use now.");

        // Staff with an authenticator: its code for each ticked account. Wrong codes count against the link.
        if (!SkipStaffCodes())
        {
            foreach (var a in chosen.Where(a => a.NeedsCode))
            {
                var admin = (Admin)a.Entity;
                var code = dto.Codes != null && dto.Codes.TryGetValue(a.Role, out var c) ? c : null;
                var secret = _protector.Unprotect(admin.TotpSecretEnc);
                var step = secret != null && code != null ? _totp.VerifyCode(secret, code, admin.TotpLastStep) : null;
                if (step == null)
                {
                    link.Attempts++;
                    if (link.Attempts >= MaxCodeTries) link.CancelledAt = Clock();
                    await _db.SaveChangesAsync();
                    await _events.RecordAsync("Auth", "PasswordResetBadCode", link.Attempts >= MaxCodeTries ? "High" : "Medium",
                        $"Wrong authenticator code on a password reset for {LogMask.Email(link.Email)} ({a.Role}).", admin.Id.ToString(), a.Role, ip);
                    return ApiResponse<string>.FailureResponse(link.Attempts >= MaxCodeTries
                        ? ExpiredMessage
                        : $"The authenticator code for {a.Label} is not right.");
                }
                admin.TotpLastStep = step.Value;
            }
        }

        var now = Clock();
        var hash = BCrypt.Net.BCrypt.HashPassword(pw, 12);
        foreach (var a in chosen)
        {
            switch (a.Entity)
            {
                case PortalUser u:
                    u.PasswordHash = hash; u.FailedLoginAttempts = 0; u.IsLockedOut = false;
                    u.PasswordResetToken = null; u.PasswordResetTokenExpiry = null; u.PasswordResetAttempts = 0; u.UpdatedAt = now;
                    await _sessions.EndAllAsync(u.Id, SessionKinds.Portal, SessionEndReasons.PasswordReset);
                    break;
                case Admin s:
                    s.PasswordHash = hash; s.FailedLoginAttempts = 0; s.IsLockedOut = false;
                    s.PasswordResetToken = null; s.PasswordResetTokenExpiry = null; s.PasswordResetAttempts = 0; s.UpdatedAt = now;
                    await _sessions.EndAllAsync(s.Id, SessionKinds.Admin, SessionEndReasons.PasswordReset);
                    break;
            }
        }

        link.UsedAt = now;
        var notMeToken = NewToken();
        _db.PasswordResetLinks.Add(new PasswordResetLink
        {
            Kind = "NotMe", Scope = link.Scope, Email = link.Email, TokenHash = Hash(notMeToken),
            CreatedAt = now, ExpiresAt = now.AddDays(NotMeDays),
            AccountIds = string.Join(",", chosen.Select(a => a.Id)),
            IpAddress = Cut(ip, 45), UserAgent = Cut(userAgent, 256)
        });

        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException)
        {
            // Someone used the same link a moment earlier: nothing here was saved.
            return ApiResponse<string>.FailureResponse(ExpiredMessage);
        }

        var labels = chosen.Select(a => a.Label).ToList();
        var device = DeviceLabel.From(userAgent) ?? "Unknown device";
        try
        {
            await _email.SendPasswordChangedEmailAsync(link.Email, chosen[0].FirstName,
                new PasswordChangedEmail(labels, now, device, ip, LinkUrl(link.Scope, "not-me", notMeToken)));
        }
        catch (Exception ex) { _log.LogWarning(ex, "Password changed email could not be sent to {Email}", LogMask.Email(link.Email)); }

        var when = ShmsBackend.Api.Utilities.Eat.From(now).ToString("d MMM yyyy, h:mm tt");
        foreach (var a in chosen)
        {
            try
            {
                await _notifications.SendForcedToUserAsync(a.Id.ToString(),
                    $"Your password was changed on {when} (EAT). If this wasn't you, use \"This wasn't me\" in the email we sent you.",
                    "security");
            }
            catch (Exception ex) { _log.LogWarning(ex, "Password changed notification could not be sent to {UserId}", a.Id); }
        }

        await _events.RecordAsync("Auth", "PasswordReset", link.Scope == ResetScopes.StaffPrivileged ? "High" : "Low",
            $"Password reset for {LogMask.Email(link.Email)}: {string.Join(", ", labels)}.", chosen[0].Id.ToString(), chosen[0].Role, ip);

        return ApiResponse<string>.SuccessResponse("done", "Your password was changed. Sign in with your new password.");
    }

    // ---------------- "This wasn't me" ----------------

    public async Task<ApiResponse<NotMeInfoDto>> OpenNotMeAsync(string token)
    {
        var link = await FindLiveAsync(token, "NotMe", privilegedIpAllowed: true);
        if (link == null) return ApiResponse<NotMeInfoDto>.FailureResponse(ExpiredMessage);
        var accounts = await LoadLinkedAccountsAsync(link);
        if (accounts.Count == 0) return ApiResponse<NotMeInfoDto>.FailureResponse(ExpiredMessage);
        return ApiResponse<NotMeInfoDto>.SuccessResponse(new NotMeInfoDto
        {
            Email = link.Email,
            Accounts = accounts.Select(a => a.Label).ToList()
        }, "Lock these accounts?");
    }

    public async Task<ApiResponse<string>> ConfirmNotMeAsync(string token, string? ip)
    {
        var link = await FindLiveAsync(token, "NotMe", privilegedIpAllowed: true);
        if (link == null) return ApiResponse<string>.FailureResponse(ExpiredMessage);
        var accounts = await LoadLinkedAccountsAsync(link);
        if (accounts.Count == 0) return ApiResponse<string>.FailureResponse(ExpiredMessage);

        var now = Clock();
        foreach (var a in accounts)
        {
            switch (a.Entity)
            {
                case PortalUser u:
                    u.IsLockedOut = true; u.UpdatedAt = now;
                    await _sessions.EndAllAsync(u.Id, SessionKinds.Portal, SessionEndReasons.SecurityLock);
                    break;
                case Admin s:
                    s.IsLockedOut = true; s.UpdatedAt = now;
                    await _sessions.EndAllAsync(s.Id, SessionKinds.Admin, SessionEndReasons.SecurityLock);
                    break;
            }
        }
        link.UsedAt = now;
        // Any reset link still waiting for this email is cancelled too: whoever reset the password may have asked for another.
        var pending = await _db.PasswordResetLinks
            .Where(l => l.Email == link.Email && l.Scope == link.Scope && l.Kind == "Reset" && l.UsedAt == null && l.CancelledAt == null)
            .ToListAsync();
        foreach (var p in pending) p.CancelledAt = now;

        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { return ApiResponse<string>.FailureResponse(ExpiredMessage); }

        var labels = accounts.Select(a => a.Label).ToList();
        try
        {
            await _email.SendAccountsLockedByOwnerEmailAsync(link.Email, accounts[0].FirstName, labels, LinkUrl(link.Scope, "forgot-password", null));
        }
        catch (Exception ex) { _log.LogWarning(ex, "Accounts locked email could not be sent to {Email}", LogMask.Email(link.Email)); }

        await _events.RecordAsync("Auth", "PasswordResetNotMe", "High",
            $"The owner of {LogMask.Email(link.Email)} said a password reset was not them; locked: {string.Join(", ", labels)}.",
            accounts[0].Id.ToString(), accounts[0].Role, ip);

        return ApiResponse<string>.SuccessResponse("done", "The accounts are locked and signed out everywhere. Reset your password to open them again.");
    }

    // ---------------- helpers ----------------

    private sealed record Account(Guid Id, string Role, string Label, string FirstName, string PasswordHash, bool NeedsCode, object Entity);

    private async Task<List<Account>> LoadAccountsAsync(string email, string scope)
    {
        if (scope == ResetScopes.Client)
        {
            var users = await _db.PortalUsers
                .Where(u => u.Email.ToLower() == email && u.IsActive && u.IsEmailVerified)
                .OrderBy(u => u.PortalUserType)
                .ToListAsync();
            return users
                .Where(u => !(u is Tenant t && t.TenantStatus == Data.Models.Enums.TenantStatus.SettlingVacate))
                .Select(u => new Account(u.Id, u.PortalUserType.ToString(), Label(u.PortalUserType.ToString()), u.FirstName, u.PasswordHash, false, u))
                .ToList();
        }

        var privileged = scope == ResetScopes.StaffPrivileged;
        if (scope != ResetScopes.Staff && !privileged) return new List<Account>();
        var staff = await _db.Admins
            .Where(a => a.Email.ToLower() == email && a.IsActive && a.IsEmailVerified)
            .OrderBy(a => a.UserType)
            .ToListAsync();
        return staff
            .Where(a => AuthService.AllowedOnPage(a.UserType, privileged))
            .Select(a => new Account(a.Id, a.UserType.ToString(), Label(a.UserType.ToString()), a.FirstName, a.PasswordHash,
                a.TotpEnabledAt != null && !string.IsNullOrEmpty(a.TotpSecretEnc), a))
            .ToList();
    }

    private async Task<List<Account>> LoadLinkedAccountsAsync(PasswordResetLink link)
    {
        var ids = (link.AccountIds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToHashSet();
        if (ids.Count == 0) return new List<Account>();
        if (link.Scope == ResetScopes.Client)
        {
            var users = await _db.PortalUsers.Where(u => ids.Contains(u.Id)).OrderBy(u => u.PortalUserType).ToListAsync();
            return users.Select(u => new Account(u.Id, u.PortalUserType.ToString(), Label(u.PortalUserType.ToString()), u.FirstName, u.PasswordHash, false, u)).ToList();
        }
        var staff = await _db.Admins.Where(a => ids.Contains(a.Id)).OrderBy(a => a.UserType).ToListAsync();
        return staff.Select(a => new Account(a.Id, a.UserType.ToString(), Label(a.UserType.ToString()), a.FirstName, a.PasswordHash, false, a)).ToList();
    }

    private async Task<PasswordResetLink?> FindLiveAsync(string? token, string kind, bool privilegedIpAllowed)
    {
        if (!LooksLikeToken(token)) return null;
        var h = Hash(token!);
        var link = await _db.PasswordResetLinks.FirstOrDefaultAsync(l => l.TokenHash == h && l.Kind == kind);
        if (link == null || link.UsedAt != null || link.CancelledAt != null || link.ExpiresAt <= Clock()) return null;
        if (link.Scope == ResetScopes.StaffPrivileged && !privilegedIpAllowed) return null;
        return link;
    }

    private string LinkUrl(string scope, string page, string? token)
    {
        var baseUrl = scope == ResetScopes.Client
            ? $"{_urls.GetPortalBaseUrl().TrimEnd('/')}/public"
            : scope == ResetScopes.StaffPrivileged && page != "not-me"
                ? $"{_urls.GetBaseUrl().TrimEnd('/')}/staff-portal"
                : _urls.GetBaseUrl().TrimEnd('/');
        // The code goes after '#': browsers never send that part to a server, so it stays out of server and proxy logs.
        return token == null ? $"{baseUrl}/{page}" : $"{baseUrl}/{page}#t={token}";
    }

    public static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    private static bool LooksLikeToken(string? t) =>
        t != null && t.Length == 43 && t.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_');

    private static string? Normalise(string? email)
    {
        var e = (email ?? "").Trim().ToLowerInvariant();
        return e.Length is >= 3 and <= 256 && e.Contains('@') ? e : null;
    }

    private static string? Cut(string? s, int max) => s == null ? null : s.Length <= max ? s : s[..max];

    /// <summary>SuperAdmin → Super Admin; the client roles are already one word.</summary>
    public static string Label(string role) =>
        string.Concat(role.Select((c, i) => i > 0 && char.IsUpper(c) ? " " + c : c.ToString()));
}
