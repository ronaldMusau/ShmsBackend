using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using ShmsBackend.Api.Helpers;
using ShmsBackend.Api.Services.Auth;
using ShmsBackend.Api.Services.Email;
using ShmsBackend.Api.Services.Notifications;
using ShmsBackend.Api.Services.Security;
using ShmsBackend.Data.Context;

namespace ShmsBackend.Api.Controllers;

/// <summary>
/// The phone app's lock PIN (tenants, landlords, agents, explorers). After 5 minutes without use the app locks and asks
/// for this PIN instead of a full sign-in. The PIN is kept only as a BCrypt hash and is always checked here, never on
/// the phone. AppPinRules.MaxWrongTries (3) wrong tries in a row sign that device out, so a full sign-in is needed.
/// </summary>
[ApiController]
[Route("api/portal-pin")]
[Authorize]
public class PortalPinController : ControllerBase
{
    private readonly ShmsDbContext _db;
    private readonly ISessionStore _sessions;
    private readonly ISecurityEventService _events;

    public PortalPinController(ShmsDbContext db, ISessionStore sessions, ISecurityEventService events)
    {
        _db = db;
        _sessions = sessions;
        _events = events;
    }

    public record SetPinDto(string? Pin, string? CurrentPin);
    public record VerifyPinDto(string? Pin);

    /// <summary>Whether this person has a PIN yet (the app asks them to set one when they do not).</summary>
    [HttpGet("status")]
    public async Task<IActionResult> Status()
    {
        var me = MyDevicesView.CurrentUserId(User);
        if (me == null) return Unauthorized();
        var user = await _db.PortalUsers.AsNoTracking().Where(u => u.Id == me && !u.IsDeleted)
            .Select(u => new { u.AppPinHash, u.AppPinSetAt }).FirstOrDefaultAsync();
        if (user == null) return StatusCode(403, new { success = false, message = "Only client accounts have an app PIN." });
        return Ok(new { success = true, hasPin = user.AppPinHash != null, setAt = user.AppPinSetAt });
    }

    /// <summary>Sets the PIN the first time, or changes it (then the current PIN is needed and a wrong one counts as a try).</summary>
    [HttpPost("set")]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<IActionResult> Set([FromBody] SetPinDto dto)
    {
        var me = MyDevicesView.CurrentUserId(User);
        if (me == null) return Unauthorized();
        var user = await _db.PortalUsers.FirstOrDefaultAsync(u => u.Id == me && !u.IsDeleted);
        if (user == null) return StatusCode(403, new { success = false, message = "Only client accounts have an app PIN." });

        var problem = AppPinRules.Problem(dto.Pin);
        if (problem != null) return BadRequest(new { success = false, message = problem });

        if (user.AppPinHash != null)
        {
            if (string.IsNullOrEmpty(dto.CurrentPin) || !BCrypt.Net.BCrypt.Verify(dto.CurrentPin, user.AppPinHash))
                return await WrongTry(me.Value, "Your current PIN is not right.");
            if (BCrypt.Net.BCrypt.Verify(dto.Pin, user.AppPinHash))
                return BadRequest(new { success = false, message = "That is already your PIN. Choose a different one." });
        }

        user.AppPinHash = BCrypt.Net.BCrypt.HashPassword(dto.Pin);
        user.AppPinFailedAttempts = 0;
        user.AppPinSetAt = DateTime.UtcNow;
        user.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { success = true, message = "Your app PIN is set." });
    }

    /// <summary>Unlocks the app. A right PIN clears the wrong-try count; the 3rd wrong one in a row signs this device out.</summary>
    [HttpPost("verify")]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<IActionResult> Verify([FromBody] VerifyPinDto dto)
    {
        var me = MyDevicesView.CurrentUserId(User);
        if (me == null) return Unauthorized();
        var user = await _db.PortalUsers.AsNoTracking().Where(u => u.Id == me && !u.IsDeleted)
            .Select(u => new { u.AppPinHash }).FirstOrDefaultAsync();
        if (user == null) return StatusCode(403, new { success = false, message = "Only client accounts have an app PIN." });
        if (user.AppPinHash == null)
            return Conflict(new { success = false, noPin = true, message = "You have no app PIN. Sign in again to set one." });

        if (!string.IsNullOrEmpty(dto.Pin) && dto.Pin.Length == AppPinRules.Length && BCrypt.Net.BCrypt.Verify(dto.Pin, user.AppPinHash))
        {
            await _db.PortalUsers.Where(u => u.Id == me).ExecuteUpdateAsync(s => s.SetProperty(u => u.AppPinFailedAttempts, 0));
            return Ok(new { success = true });
        }
        return await WrongTry(me.Value, "That PIN is not right.");
    }

    /// <summary>
    /// Counts a wrong PIN in one database step (so two tries at once cannot both slip under the limit). At the limit the
    /// count starts again and this device is signed out.
    /// </summary>
    private async Task<IActionResult> WrongTry(Guid me, string message)
    {
        await _db.PortalUsers.Where(u => u.Id == me)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.AppPinFailedAttempts, u => u.AppPinFailedAttempts + 1));
        var tries = await _db.PortalUsers.Where(u => u.Id == me).Select(u => u.AppPinFailedAttempts).FirstAsync();
        if (tries < AppPinRules.MaxWrongTries)
        {
            var left = AppPinRules.MaxWrongTries - tries;
            return BadRequest(new { success = false, attemptsLeft = left,
                message = $"{message} {left} {(left == 1 ? "try" : "tries")} left before you are signed out." });
        }

        await _db.PortalUsers.Where(u => u.Id == me).ExecuteUpdateAsync(s => s.SetProperty(u => u.AppPinFailedAttempts, 0));
        var session = MyDevicesView.CurrentSessionId(User);
        if (session != null) await _sessions.EndAsync(session.Value, me, SessionEndReasons.SecurityLock);
        await _events.RecordAsync("Access", "AppPinTooManyTries", "Warning",
            $"{AppPinRules.MaxWrongTries} wrong app PINs in a row: that device was signed out.",
            me.ToString(), User.FindFirstValue(ClaimTypes.Role), HttpContext.Connection.RemoteIpAddress?.ToString(), "PortalUser", me);
        return Unauthorized(new { success = false, signedOut = true,
            message = "Too many wrong PINs. You have been signed out; sign in again with your email and password." });
    }
}

/// <summary>
/// Staff help with a forgotten app PIN. SuperAdmin, Admin and Secretary, after checking it is really the person. Clearing
/// the PIN also signs them out on every device, so whoever holds the phone cannot set a new PIN without the password.
/// </summary>
[ApiController]
[Route("api/portal-users")]
[Authorize(Roles = "SuperAdmin,Admin,Secretary")]
public class PortalUserPinAdminController : ControllerBase
{
    private readonly ShmsDbContext _db;
    private readonly ISessionStore _sessions;
    private readonly ISecurityEventService _events;

    private readonly INotificationService _notify;
    private readonly IEmailService _email;
    private readonly Microsoft.Extensions.Logging.ILogger<PortalUserPinAdminController> _logger;

    public PortalUserPinAdminController(ShmsDbContext db, ISessionStore sessions, ISecurityEventService events,
        INotificationService notify, IEmailService email, Microsoft.Extensions.Logging.ILogger<PortalUserPinAdminController> logger)
    {
        _db = db;
        _sessions = sessions;
        _events = events;
        _notify = notify;
        _email = email;
        _logger = logger;
    }

    /// <summary>Finds client accounts by name, email or phone, with whether each has an app PIN.</summary>
    [HttpGet("app-pins")]
    public async Task<IActionResult> Search([FromQuery] string? q, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        pageSize = Math.Clamp(pageSize, 5, 100); page = Math.Max(1, page);
        var query = _db.PortalUsers.AsNoTracking().Where(u => !u.IsDeleted);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim().ToLower();
            query = query.Where(u => u.Email.ToLower().Contains(t) || (u.FirstName + " " + u.LastName).ToLower().Contains(t)
                                     || (u.PhoneNumber != null && u.PhoneNumber.Contains(t)));
        }
        var total = await query.CountAsync();
        var items = await query.OrderBy(u => u.FirstName).ThenBy(u => u.LastName)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(u => new { id = u.Id, name = u.FirstName + " " + u.LastName, email = u.Email, phone = u.PhoneNumber,
                               role = u.PortalUserType.ToString(), hasPin = u.AppPinHash != null, pinSetAt = u.AppPinSetAt })
            .ToListAsync();
        return Ok(new { items, total, page, pageSize });
    }

    [HttpPost("{id:guid}/reset-app-pin")]
    public async Task<IActionResult> Reset(Guid id)
    {
        var user = await _db.PortalUsers.FirstOrDefaultAsync(u => u.Id == id && !u.IsDeleted);
        if (user == null) return NotFound(new { success = false, message = "That account was not found." });
        if (user.AppPinHash == null) return BadRequest(new { success = false, message = "That account has no app PIN to reset." });

        user.AppPinHash = null;
        user.AppPinFailedAttempts = 0;
        user.AppPinSetAt = null;
        user.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _sessions.EndAllAsync(id, SessionKinds.Portal, SessionEndReasons.SecurityLock);
        await _db.SaveChangesAsync();

        await _events.RecordAsync("Access", "AppPinReset", "Info",
            $"The app PIN of {user.PortalUserType} {user.Email} was reset by staff. They were signed out and choose a new PIN when they next sign in.",
            User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Role),
            HttpContext.Connection.RemoteIpAddress?.ToString(), "PortalUser", id);

        // The person is always told (security): in-app bell + push, and email, none of them muted by preferences.
        // A failure to send never undoes the reset.
        try
        {
            await _notify.SendForcedToUserAsync(id.ToString(),
                "Your Romah app PIN was reset by management and the app was signed out. Sign in with your email and password, then choose a new PIN.",
                "security", "AppPin", id.ToString());
        }
        catch (Exception ex) { _logger.LogWarning(ex, "App PIN reset: in-app/push notice failed for {UserId}", id); }
        try { await _email.SendAppPinResetEmailAsync(user.Email, user.FirstName, id.ToString()); }
        catch (Exception ex) { _logger.LogWarning(ex, "App PIN reset: email failed for {UserId}", id); }

        return Ok(new { success = true, message = $"{user.FirstName}'s app PIN was reset. They sign in again on their phone and choose a new PIN." });
    }
}
