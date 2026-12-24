using Microsoft.AspNetCore.RateLimiting;
using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ShmsBackend.Api.Models.DTOs.Auth;
using ShmsBackend.Api.Models.DTOs.PortalAuth;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.PortalAuth;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Enums;
using ShmsBackend.Data.Models.Entities;


namespace ShmsBackend.Api.Controllers;

[ApiController]
[Route("api/portalauth")]
public class PortalAuthController : ControllerBase
{
    private readonly IPortalAuthService _portalAuthService;
    private readonly ILogger<PortalAuthController> _logger;
    private readonly ShmsDbContext _context;
    private readonly INotificationPreferenceService _notificationPreferenceService;
    private readonly ShmsBackend.Api.Services.Security.IThreatGuard _guard;

    public PortalAuthController(
        IPortalAuthService portalAuthService,
        ILogger<PortalAuthController> logger,
        ShmsDbContext context,
        INotificationPreferenceService notificationPreferenceService,
        ShmsBackend.Api.Services.Security.IThreatGuard guard)
    {
        _guard = guard;
        _portalAuthService = portalAuthService;
        _logger = logger;
        _context = context;
        _notificationPreferenceService = notificationPreferenceService;
    }

    /// <summary>
    /// Authenticates a portal user (Landlord, Agent, Tenant, or Explorer).
    /// </summary>
    [AllowAnonymous]
    [HttpPost("login")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Login([FromBody] PortalLoginDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var result = await _portalAuthService.LoginAsync(dto);
        await _guard.OnLoginAsync(HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            Request.Headers.UserAgent.ToString(), dto.Email, result.Success, dto.PortalUserType?.ToString() ?? "AnyRole");
        if (!result.Success)
            return Unauthorized(result);

        return Ok(result);
    }

    /// <summary>
    /// Self-registration for Explorer accounts only.
    /// Sends a verification email — account is not active until email is confirmed.
    /// </summary>
    [AllowAnonymous]
    [HttpPost("register")]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<IActionResult> Register([FromBody] RegisterExplorerDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var result = await _portalAuthService.RegisterExplorerAsync(dto);
        if (!result.Success)
            return BadRequest(result);

        return Ok(result);
    }

    /// <summary>
    /// Issues a new access token using a valid refresh token.
    /// </summary>
    [AllowAnonymous]
    [HttpPost("refresh-token")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> RefreshToken([FromBody] PortalRefreshTokenDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var result = await _portalAuthService.RefreshTokenAsync(dto);
        if (!result.Success)
            return Unauthorized(result);

        return Ok(result);
    }

    /// <summary>
    /// Invalidates the current access token.
    /// </summary>
    // ── My Devices: every device signed in to this account (Settings > My Devices) ──

    [HttpGet("devices")]
    [Authorize]
    public async Task<IActionResult> MyDevices([FromServices] ShmsBackend.Api.Services.Auth.ISessionStore sessions)
    {
        var userId = ShmsBackend.Api.Services.Auth.MyDevicesView.CurrentUserId(User);
        if (userId == null) return Unauthorized();
        var current = ShmsBackend.Api.Services.Auth.MyDevicesView.CurrentSessionId(User);
        var list = await sessions.ListOpenAsync(userId.Value, ShmsBackend.Api.Services.Auth.SessionKinds.Portal);
        return Ok(new { success = true, data = list.Select(s => ShmsBackend.Api.Services.Auth.MyDevicesView.Map(s, current)) });
    }

    /// <summary>Signs out one device. Signing out the device you are using works too (the app then goes to sign-in).</summary>
    [HttpPost("devices/{id:guid}/sign-out")]
    [Authorize]
    public async Task<IActionResult> SignOutDevice(Guid id, [FromServices] ShmsBackend.Api.Services.Auth.ISessionStore sessions)
    {
        var userId = ShmsBackend.Api.Services.Auth.MyDevicesView.CurrentUserId(User);
        if (userId == null) return Unauthorized();
        var ended = await sessions.EndAsync(id, userId.Value, ShmsBackend.Api.Services.Auth.SessionEndReasons.SignedOutFromMyDevices);
        return ended
            ? Ok(new { success = true, message = "That device has been signed out." })
            : NotFound(new { success = false, message = "That device is already signed out." });
    }

    /// <summary>Signs out every device except the one making this request.</summary>
    [HttpPost("devices/sign-out-others")]
    [Authorize]
    public async Task<IActionResult> SignOutOtherDevices([FromServices] ShmsBackend.Api.Services.Auth.ISessionStore sessions)
    {
        var userId = ShmsBackend.Api.Services.Auth.MyDevicesView.CurrentUserId(User);
        var current = ShmsBackend.Api.Services.Auth.MyDevicesView.CurrentSessionId(User);
        if (userId == null || current == null) return Unauthorized();
        var count = await sessions.EndOthersAsync(userId.Value, ShmsBackend.Api.Services.Auth.SessionKinds.Portal, current.Value,
            ShmsBackend.Api.Services.Auth.SessionEndReasons.SignedOutFromMyDevices);
        return Ok(new { success = true, count, message = count == 1 ? "1 other device signed out." : $"{count} other devices signed out." });
    }

    /// <summary>Signs out every device, this one included.</summary>
    [HttpPost("devices/sign-out-all")]
    [Authorize]
    public async Task<IActionResult> SignOutAllDevices([FromServices] ShmsBackend.Api.Services.Auth.ISessionStore sessions)
    {
        var userId = ShmsBackend.Api.Services.Auth.MyDevicesView.CurrentUserId(User);
        if (userId == null) return Unauthorized();
        var count = await sessions.EndAllAsync(userId.Value, ShmsBackend.Api.Services.Auth.SessionKinds.Portal,
            ShmsBackend.Api.Services.Auth.SessionEndReasons.SignedOutFromMyDevices);
        await _context.SaveChangesAsync();
        return Ok(new { success = true, count, message = "Signed out on every device." });
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout()
    {
        var token = HttpContext.Request.Headers["Authorization"]
            .ToString()
            .Replace("Bearer ", string.Empty);


        Guid? userId = Guid.TryParse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var uid) ? uid : null;
        Guid? sessionId = Guid.TryParse(User.FindFirst(ShmsBackend.Api.Services.Auth.TokenService.SessionClaim)?.Value, out var sid) ? sid : null;
        var result = await _portalAuthService.LogoutAsync(token, userId, sessionId);
        if (!result.Success)
            return BadRequest(result);

        return Ok(result);
    }

    /// <summary>
    /// Sends a 6-digit OTP to the registered email for password reset.
    /// </summary>
    [AllowAnonymous]
    [HttpPost("request-password-reset")]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<IActionResult> RequestPasswordReset([FromBody] PortalRequestPasswordResetDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var result = await _portalAuthService.RequestPasswordResetAsync(dto);
        return Ok(result);
    }

    /// <summary>
    /// Resets the password using the OTP received by email.
    /// OTP is single-use and expires in 15 minutes.
    /// </summary>
    [AllowAnonymous]
    [HttpPost("reset-password")]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<IActionResult> ResetPassword([FromBody] PortalResetPasswordDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var result = await _portalAuthService.ResetPasswordAsync(dto);
        if (!result.Success)
            return BadRequest(result);

        return Ok(result);
    }

    /// <summary>
    /// Verifies the email address of a Landlord, Agent, or Tenant using the token sent by email.
    /// </summary>
    [HttpPost("verify-email")]
    [EnableRateLimiting("auth-sensitive")]
    [AllowAnonymous]
    public async Task<IActionResult> VerifyEmail([FromBody] PortalVerifyEmailDto dto)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var result = await _portalAuthService.VerifyEmailAsync(dto);
        if (!result.Success) return BadRequest(result);
        return Ok(result);
    }

    /// <summary>
    /// Allows a Landlord, Agent, or Tenant to set a new password using their temporary password.
    /// </summary>
    [HttpPost("set-password")]
    [EnableRateLimiting("auth-sensitive")]
    [AllowAnonymous]
    public async Task<IActionResult> SetPassword([FromBody] PortalSetPasswordDto dto)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var result = await _portalAuthService.SetPasswordAsync(dto);
        if (!result.Success) return BadRequest(result);
        return Ok(result);
    }

    /// <summary>
    /// Allows an authenticated portal user (Landlord, Agent, Tenant, or Explorer) to change
    /// their password by supplying their current password.
    /// </summary>
    [HttpPost("change-password")]
    [Authorize]
    public async Task<IActionResult> ChangePassword([FromBody] PortalChangePasswordDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userIdStr) || !Guid.TryParse(userIdStr, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token." });

        var result = await _portalAuthService.ChangePasswordAsync(userId, dto,
            ShmsBackend.Api.Services.Auth.MyDevicesView.CurrentSessionId(User));
        if (!result.Success)
            return BadRequest(result);

        return Ok(result);
    }

    [HttpGet("me")]
    [Authorize]
    public async Task<IActionResult> GetMe()
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userIdStr) || !Guid.TryParse(userIdStr, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token." });

        var user = await _context.PortalUsers
            .FirstOrDefaultAsync(u => u.Id == userId);

        if (user == null)
            return NotFound(new { success = false, message = "User not found." });

        // Location source: for Tenants, prefer the assigned flat's location
        // (the tenant's own PortalUser County/Constituency/Ward are typically empty);
        // for all other roles, use the user's own values.
        var county = user.County;
        var constituency = user.Constituency;
        var ward = user.Ward;
        string? houseNumber = null;
        // Agency name is kept on Landlord and Agent accounts only.
        var agencyName = user switch { ShmsBackend.Data.Models.Entities.Portal.Agent a => a.AgencyName, ShmsBackend.Data.Models.Entities.Portal.Landlord l => l.AgencyName, _ => null };

        if (user.PortalUserType == PortalUserType.Tenant)
        {
            var tenant = await _context.Tenants
                .Include(t => t.House)
                    .ThenInclude(h => h!.Flat)
                .FirstOrDefaultAsync(t => t.Id == userId);

            houseNumber = tenant?.House?.HouseNumber;
            if (tenant?.House?.Flat != null)
            {
                county = tenant.House.Flat.County;
                constituency = tenant.House.Flat.Constituency;
                ward = tenant.House.Flat.Ward;
            }
        }

        return Ok(new
        {
            success = true,
            data = new
            {
                user.Id,
                user.FirstName,
                user.LastName,
                user.Email,
                user.PendingEmail,
                user.PhoneNumber,
                user.NationalId,
                user.DateOfBirth,
                County = county,
                Constituency = constituency,
                Ward = ward,
                HouseNumber = houseNumber,
                AgencyName = agencyName,
                user.IsActive,
                user.IsEmailVerified,
                user.PortalUserType,
                user.CreatedAt
            }
        });
    }

    /// <summary>
    /// Allows an authenticated portal user to update their own phone number and/or
    /// request an email-address change. A phone change applies immediately; an email
    /// change is staged in PendingEmail until confirmed via the link sent to the new address.
    /// </summary>
    [HttpPatch("update-profile")]
    [Authorize]
    public async Task<IActionResult> UpdateProfile([FromBody] UpdatePortalProfileDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userIdStr) || !Guid.TryParse(userIdStr, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token." });

        var result = await _portalAuthService.UpdateProfileAsync(userId, dto);
        if (!result.Success)
            return BadRequest(result);

        return Ok(result);
    }

    /// <summary>
    /// Confirms a requested email-address change using the token sent to the new address.
    /// AllowAnonymous because the link is clicked from an email, not an authenticated session.
    /// </summary>
    [HttpPost("confirm-email-change")]
    [EnableRateLimiting("auth-sensitive")]
    [AllowAnonymous]
    public async Task<IActionResult> ConfirmEmailChange([FromBody] ConfirmEmailChangeDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var result = await _portalAuthService.ConfirmEmailChangeAsync(dto);
        if (!result.Success)
            return BadRequest(result);

        return Ok(result);
    }

    [HttpGet("notification-preferences")]
    [Authorize]
    public async Task<IActionResult> GetNotificationPreferences()
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userIdStr) || !Guid.TryParse(userIdStr, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token." });

        var pref = await _notificationPreferenceService.GetOrCreateAsync(userId, isPortalUser: true);
        return Ok(new { success = true, data = NotificationPreferenceDto.FromEntity(pref) });
    }

    [HttpPut("notification-preferences")]
    [Authorize]
    public async Task<IActionResult> UpdateNotificationPreferences([FromBody] NotificationPreferenceDto dto)
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userIdStr) || !Guid.TryParse(userIdStr, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token." });

        await _notificationPreferenceService.UpdateAsync(userId, isPortalUser: true, dto);
        return Ok(new { success = true, message = "Notification preferences updated." });
    }

    [HttpPost("push-subscription")]
    [Authorize]
    public async Task<IActionResult> SavePushSubscription([FromBody] PushSubscriptionDto dto)
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userIdStr) || !Guid.TryParse(userIdStr, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token." });

        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var exists = await _context.PushSubscriptions
            .AnyAsync(s => s.UserId == userId && s.IsPortalUser && s.Endpoint == dto.Endpoint);

        if (!exists)
        {
            _context.PushSubscriptions.Add(new PushSubscription
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                IsPortalUser = true,
                Endpoint = dto.Endpoint,
                P256dh = dto.Keys.P256dh,
                Auth = dto.Keys.Auth,
                CreatedAt = DateTime.UtcNow
            });
            await _context.SaveChangesAsync();
        }

        return Ok(new { success = true });
    }

    [HttpPost("push-unsubscribe")]
    [Authorize]
    public async Task<IActionResult> RemovePushSubscription([FromBody] PushSubscriptionDto dto)
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userIdStr) || !Guid.TryParse(userIdStr, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token." });

        var rows = await _context.PushSubscriptions
            .Where(s => s.UserId == userId && s.IsPortalUser && s.Endpoint == dto.Endpoint)
            .ToListAsync();

        if (rows.Count > 0)
        {
            _context.PushSubscriptions.RemoveRange(rows);
            await _context.SaveChangesAsync();
        }

        return Ok(new { success = true });
    }

    /// <summary>
    /// The explorer terms, readable before an account exists so the registration form can link to them.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("terms/explorer")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> GetExplorerTerms()
    {
        var roleValue = (int)PortalUserType.Explorer;
        var terms = await _context.TermsAndConditions
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Role == roleValue);

        return Ok(new
        {
            success = true,
            data = new { content = terms?.Content, version = terms?.Version ?? 0 }
        });
    }

    /// <summary>
    /// Returns the current terms &amp; conditions for the authenticated user's role,
    /// plus whether this user has accepted the current version.
    /// </summary>
    [HttpGet("terms")]
    [Authorize]
    public async Task<IActionResult> GetTerms()
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userIdStr) || !Guid.TryParse(userIdStr, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token." });

        var roleStr = User.FindFirstValue(ClaimTypes.Role);
        if (!Enum.TryParse<PortalUserType>(roleStr, out var role))
            return Unauthorized(new { success = false, message = "Invalid token." });
        var roleValue = (int)role;

        var terms = await _context.TermsAndConditions
            .FirstOrDefaultAsync(t => t.Role == roleValue);

        if (terms == null)
        {
            return Ok(new
            {
                success = true,
                data = new { content = (string?)null, version = 0, hasAccepted = false, acceptedAt = (DateTime?)null }
            });
        }

        var acceptance = await _context.TermsAcceptances
            .Where(a => a.PortalUserId == userId && a.Role == roleValue && a.Version == terms.Version)
            .OrderByDescending(a => a.AcceptedAt)
            .FirstOrDefaultAsync();

        return Ok(new
        {
            success = true,
            data = new
            {
                content = terms.Content,
                version = terms.Version,
                hasAccepted = acceptance != null,
                acceptedAt = acceptance?.AcceptedAt
            }
        });
    }

    /// <summary>
    /// Records acceptance of the current terms version for the authenticated user's role.
    /// Idempotent — accepting an already-accepted version is a no-op success.
    /// </summary>
    [HttpPost("terms/accept")]
    [Authorize]
    public async Task<IActionResult> AcceptTerms()
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userIdStr) || !Guid.TryParse(userIdStr, out var userId))
            return Unauthorized(new { success = false, message = "Invalid token." });

        var roleStr = User.FindFirstValue(ClaimTypes.Role);
        if (!Enum.TryParse<PortalUserType>(roleStr, out var role))
            return Unauthorized(new { success = false, message = "Invalid token." });
        var roleValue = (int)role;

        var terms = await _context.TermsAndConditions
            .FirstOrDefaultAsync(t => t.Role == roleValue);
        if (terms == null)
            return BadRequest(new { success = false, message = "No terms are configured for your account type." });

        var alreadyAccepted = await _context.TermsAcceptances
            .AnyAsync(a => a.PortalUserId == userId && a.Role == roleValue && a.Version == terms.Version);

        if (!alreadyAccepted)
        {
            _context.TermsAcceptances.Add(new TermsAcceptance
            {
                Id = Guid.NewGuid(),
                PortalUserId = userId,
                Role = roleValue,
                Version = terms.Version,
                AcceptedAt = DateTime.UtcNow
            });
            await _context.SaveChangesAsync();
        }

        return Ok(new { success = true, message = "Terms accepted." });
    }
}
