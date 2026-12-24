using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using ShmsBackend.Api.Common;
using ShmsBackend.Api.Services.Security;
using ShmsBackend.Data.Context;
using ShmsBackend.Data.Models.Entities;

namespace ShmsBackend.Api.Services.Auth;

public static class SessionKinds
{
    public const string Admin = "Admin";    // staff
    public const string Portal = "Portal";  // tenant, agent, landlord, explorer
}

/// <summary>Why a session was ended. Kept short: stored in UserSessions.RevokedReason (max 40).</summary>
public static class SessionEndReasons
{
    public const string Logout = "Logout";
    public const string TokenReuse = "TokenReuse";
    public const string Deactivated = "Deactivated";
    public const string Deleted = "Deleted";
    public const string AccountRevived = "AccountRevived";
    public const string TenancyEnded = "TenancyEnded";
    public const string SecurityLock = "SecurityLock";
    public const string AuthenticatorReset = "AuthenticatorReset";
    public const string PasswordReset = "PasswordReset";
    public const string PasswordChanged = "PasswordChanged";
    public const string AccountInactive = "AccountInactive";
    public const string SignedOutFromMyDevices = "MyDevices";
    public const string SignedInAgain = "SignedInAgain";
}

public enum SessionLookupStatus { Ok, NotFound, Expired, Revoked, Reused, JustRotated }

/// <summary>IsNewDevice: this account has signed in before, but never on this device id (new-device email and notification).</summary>
public sealed record NewSession(Guid SessionId, string RawToken, DateTime ExpiresAt, bool IsNewDevice = false, string? DeviceName = null, string? IpAddress = null);

public sealed record SessionLookup(SessionLookupStatus Status, UserSession? Session);

public interface ISessionStore
{
    /// <summary>
    /// Starts a session for one device. The change is added to the shared DbContext; the caller's SaveChanges stores it,
    /// so the session and the sign-in it belongs to are saved together. Device and IP are read from the current request.
    /// </summary>
    Task<NewSession> CreateAsync(Guid userId, string kind, bool keepSignedIn);

    /// <summary>
    /// Finds the session a presented refresh token belongs to. A token that was already swapped for a new one ends that
    /// session at once (a copied token is being used), except within a few seconds of the swap, which is just two tabs
    /// renewing at the same moment.
    /// </summary>
    Task<SessionLookup> FindForRenewalAsync(string rawToken, string kind);

    /// <summary>Gives the session a new refresh token. ExpiresAt is never moved. Caller saves.</summary>
    string Renew(UserSession session);

    /// <summary>Ends one session (logout on this device). Saves.</summary>
    Task<bool> EndAsync(Guid sessionId, Guid userId, string reason);

    /// <summary>Ends one session found by lookup. Caller saves.</summary>
    void End(UserSession session, string reason);

    /// <summary>
    /// Ends every open session of the person, on every device. The change is added to the shared DbContext;
    /// the caller's SaveChanges stores it. Returns how many were ended.
    /// </summary>
    Task<int> EndAllAsync(Guid userId, string kind, string reason);

    /// <summary>True when the session is still open (used on every request, cached for a short time).</summary>
    Task<bool> IsOpenAsync(Guid sessionId);

    /// <summary>Session lengths now in force (from Security Thresholds, defaults when not set).</summary>
    Task<SessionLengths> GetLengthsAsync();

    /// <summary>My Devices: the person's open sessions, most recently used first.</summary>
    Task<List<UserSession>> ListOpenAsync(Guid userId, string kind);

    /// <summary>My Devices "Sign out all other devices": ends every open session except <paramref name="keepSessionId"/>. Saves.</summary>
    Task<int> EndOthersAsync(Guid userId, string kind, Guid keepSessionId, string reason);

    /// <summary>Deletes session rows that ended (signed out or timed out) before <paramref name="cutoffUtc"/>. Saves.</summary>
    Task<int> PruneEndedBeforeAsync(DateTime cutoffUtc);
}

public sealed record SessionLengths(int ClientMinutes, int ClientKeepDays, int StaffMinutes)
{
    public const int DefaultClientMinutes = 120;
    public const int DefaultClientKeepDays = 30;
    public const int DefaultStaffMinutes = 480;

    public static SessionLengths From(SecuritySettings? s) => new(
        s?.ClientSessionMinutes is int c && c >= 5 ? c : DefaultClientMinutes,
        s?.ClientKeepSignedInDays is int d && d >= 1 ? d : DefaultClientKeepDays,
        s?.StaffSessionMinutes is int m && m >= 5 ? m : DefaultStaffMinutes);
}

public class SessionStore : ISessionStore
{
    /// <summary>Two tabs renewing with the same token within this many seconds is normal, not theft.</summary>
    public const int ConcurrentRenewalGraceSeconds = 30;

    private readonly ShmsDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly ISecurityEventService _events;
    private readonly IHttpContextAccessor? _http;

    /// <summary>The clock. Tests set a fixed time; the app always uses UTC now.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
    private DateTime _now() => Clock();

    public SessionStore(ShmsDbContext db, IMemoryCache cache, ISecurityEventService events, IHttpContextAccessor? http = null)
    { _db = db; _cache = cache; _events = events; _http = http; }

    public static string OpenCacheKey(Guid sessionId) => $"auth:session:{sessionId}";

    public async Task<SessionLengths> GetLengthsAsync()
        => SessionLengths.From(await _db.SecuritySettings.AsNoTracking().OrderBy(x => x.Id).FirstOrDefaultAsync());

    public async Task<NewSession> CreateAsync(Guid userId, string kind, bool keepSignedIn)
    {
        var lengths = await GetLengthsAsync();
        var now = _now();
        var staff = kind == SessionKinds.Admin;
        var keep = !staff && keepSignedIn;   // staff never get "keep me signed in"
        var expires = staff ? now.AddMinutes(lengths.StaffMinutes)
                    : keep ? now.AddDays(lengths.ClientKeepDays)
                    : now.AddMinutes(lengths.ClientMinutes);

        var raw = NewRawToken();
        var ctx = _http?.HttpContext;
        var deviceId = CleanDeviceId(ctx?.Request.Headers["X-Device-Id"].ToString());
        var sessionKind = staff ? SessionKinds.Admin : SessionKinds.Portal;
        // New device = the account has signed in before, but never with this device id. No device id (an older app) never
        // counts as new, and neither does an account's very first sign-in.
        var isNewDevice = deviceId != null
            && await _db.UserSessions.AnyAsync(s => s.UserId == userId && s.UserKind == sessionKind)
            && !await _db.UserSessions.AnyAsync(s => s.UserId == userId && s.UserKind == sessionKind && s.DeviceId == deviceId);
        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            UserKind = sessionKind,
            TokenHash = RefreshTokenHash.Of(raw),
            DeviceId = deviceId,
            DeviceName = DeviceLabel.From(ctx?.Request.Headers.UserAgent.ToString()),
            IpAddress = Trim(ctx?.Connection.RemoteIpAddress?.ToString(), 45),
            CreatedAt = now,
            LastUsedAt = now,
            ExpiresAt = expires,
            KeepSignedIn = keep
        };
        // Signing in again on the same device: the browser has already dropped the old token, so its session would only sit
        // in My Devices until it timed out. End it now.
        if (deviceId != null)
        {
            var earlier = await _db.UserSessions
                .Where(s => s.UserId == userId && s.UserKind == sessionKind && s.DeviceId == deviceId && s.RevokedAt == null)
                .ToListAsync();
            foreach (var s in earlier) End(s, SessionEndReasons.SignedInAgain);
        }
        _db.UserSessions.Add(session);
        return new NewSession(session.Id, raw, expires, isNewDevice, session.DeviceName, session.IpAddress);
    }

    public async Task<SessionLookup> FindForRenewalAsync(string rawToken, string kind)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return new(SessionLookupStatus.NotFound, null);
        var hash = RefreshTokenHash.Of(rawToken);
        var now = _now();

        var session = await _db.UserSessions.FirstOrDefaultAsync(s => s.TokenHash == hash && s.UserKind == kind);
        if (session != null)
        {
            if (session.RevokedAt != null) return new(SessionLookupStatus.Revoked, session);
            if (session.ExpiresAt <= now) return new(SessionLookupStatus.Expired, session);
            return new(SessionLookupStatus.Ok, session);
        }

        // Not the current token. Is it the one this session had before?
        var earlier = await _db.UserSessions.FirstOrDefaultAsync(s => s.PreviousTokenHash == hash && s.UserKind == kind);
        if (earlier == null) return new(SessionLookupStatus.NotFound, null);
        if (earlier.RevokedAt != null) return new(SessionLookupStatus.Revoked, earlier);

        if (earlier.RotatedAt is DateTime rotated && (now - rotated).TotalSeconds <= ConcurrentRenewalGraceSeconds)
            return new(SessionLookupStatus.JustRotated, earlier);   // another tab renewed a moment ago; refuse quietly

        earlier.RevokedAt = now;
        earlier.RevokedReason = SessionEndReasons.TokenReuse;
        await _db.SaveChangesAsync();
        _cache.Remove(OpenCacheKey(earlier.Id));
        await _events.RecordAsync("Access", "SessionTokenReuse", "High",
            $"An old sign-in token was used again on a {earlier.UserKind} account, so that device's session was ended. The token may have been copied.",
            earlier.UserId.ToString(), earlier.UserKind == SessionKinds.Admin ? "Staff" : "Client",
            Trim(_http?.HttpContext?.Connection.RemoteIpAddress?.ToString(), 45), "UserSession", earlier.Id);
        return new(SessionLookupStatus.Reused, earlier);
    }

    public string Renew(UserSession session)
    {
        var raw = NewRawToken();
        var now = _now();
        session.PreviousTokenHash = session.TokenHash;
        session.TokenHash = RefreshTokenHash.Of(raw);
        session.RotatedAt = now;
        session.LastUsedAt = now;
        // ExpiresAt deliberately unchanged.
        return raw;
    }

    public void End(UserSession session, string reason)
    {
        if (session.RevokedAt != null) return;
        session.RevokedAt = _now();
        session.RevokedReason = reason;
        _cache.Remove(OpenCacheKey(session.Id));
    }

    public async Task<bool> EndAsync(Guid sessionId, Guid userId, string reason)
    {
        var session = await _db.UserSessions.FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId);
        if (session == null || session.RevokedAt != null) return false;
        End(session, reason);
        await _db.SaveChangesAsync();
        return true;
    }

    public async Task<int> EndAllAsync(Guid userId, string kind, string reason)
    {
        var open = await _db.UserSessions
            .Where(s => s.UserId == userId && s.UserKind == kind && s.RevokedAt == null)
            .ToListAsync();
        // Sessions already added in this unit of work but not yet saved (rare) are ended too.
        var pending = _db.ChangeTracker.Entries<UserSession>()
            .Where(e => e.State == EntityState.Added && e.Entity.UserId == userId && e.Entity.UserKind == kind && e.Entity.RevokedAt == null)
            .Select(e => e.Entity).ToList();
        open.AddRange(pending.Where(e => !open.Contains(e)));
        foreach (var s in open) End(s, reason);
        return open.Count;
    }

    public async Task<bool> IsOpenAsync(Guid sessionId)
    {
        var now = _now();
        return await _db.UserSessions.AsNoTracking()
            .AnyAsync(s => s.Id == sessionId && s.RevokedAt == null && s.ExpiresAt > now);
    }

    public async Task<List<UserSession>> ListOpenAsync(Guid userId, string kind)
    {
        var now = _now();
        return await _db.UserSessions.AsNoTracking()
            .Where(s => s.UserId == userId && s.UserKind == kind && s.RevokedAt == null && s.ExpiresAt > now)
            .OrderByDescending(s => s.LastUsedAt)
            .ToListAsync();
    }

    public async Task<int> EndOthersAsync(Guid userId, string kind, Guid keepSessionId, string reason)
    {
        var others = await _db.UserSessions
            .Where(s => s.UserId == userId && s.UserKind == kind && s.RevokedAt == null && s.Id != keepSessionId)
            .ToListAsync();
        foreach (var s in others) End(s, reason);
        if (others.Count > 0) await _db.SaveChangesAsync();
        return others.Count;
    }

    public async Task<int> PruneEndedBeforeAsync(DateTime cutoffUtc)
    {
        var old = await _db.UserSessions
            .Where(s => (s.RevokedAt != null && s.RevokedAt < cutoffUtc) || s.ExpiresAt < cutoffUtc)
            .ToListAsync();
        if (old.Count == 0) return 0;
        _db.UserSessions.RemoveRange(old);
        await _db.SaveChangesAsync();
        return old.Count;
    }

    private static string NewRawToken()
    {
        var bytes = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes);
    }

    private static string? CleanDeviceId(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        v = v.Trim();
        return v.Length <= 64 && v.All(c => char.IsLetterOrDigit(c) || c == '-') ? v : null;
    }

    private static string? Trim(string? v, int max) => string.IsNullOrEmpty(v) ? null : (v.Length <= max ? v : v[..max]);
}

/// <summary>What My Devices shows for one signed-in device. Token hashes and device ids never leave the server.</summary>
public static class MyDevicesView
{
    public static object Map(UserSession s, Guid? currentSessionId) => new
    {
        s.Id,
        DeviceName = string.IsNullOrWhiteSpace(s.DeviceName) ? "Unknown device" : s.DeviceName,
        s.IpAddress,
        SignedInAt = s.CreatedAt,
        LastActiveAt = s.LastUsedAt,
        EndsAt = s.ExpiresAt,
        s.KeepSignedIn,
        IsThisDevice = currentSessionId.HasValue && s.Id == currentSessionId.Value
    };

    public static Guid? CurrentSessionId(System.Security.Claims.ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirst(TokenService.SessionClaim)?.Value, out var sid) ? sid : null;

    public static Guid? CurrentUserId(System.Security.Claims.ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var uid) ? uid : null;
}

/// <summary>A short, readable device label from the User-Agent, for the future My Devices page ("Chrome on Windows").</summary>
public static class DeviceLabel
{
    public static string? From(string? ua)
    {
        if (string.IsNullOrWhiteSpace(ua)) return null;
        string os = ua.Contains("Android", StringComparison.OrdinalIgnoreCase) ? "Android"
            : ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ? "iPhone"
            : ua.Contains("iPad", StringComparison.OrdinalIgnoreCase) ? "iPad"
            : ua.Contains("Windows", StringComparison.OrdinalIgnoreCase) ? "Windows"
            : ua.Contains("Mac OS", StringComparison.OrdinalIgnoreCase) ? "Mac"
            : ua.Contains("Linux", StringComparison.OrdinalIgnoreCase) ? "Linux"
            : "Unknown system";
        string app = ua.Contains("Edg/", StringComparison.Ordinal) ? "Edge"
            : ua.Contains("OPR/", StringComparison.Ordinal) ? "Opera"
            : ua.Contains("Firefox/", StringComparison.Ordinal) ? "Firefox"
            : ua.Contains("Chrome/", StringComparison.Ordinal) ? "Chrome"
            : ua.Contains("Safari/", StringComparison.Ordinal) ? "Safari"
            : "Browser";
        var label = $"{app} on {os}";
        return label.Length <= 120 ? label : label[..120];
    }
}
