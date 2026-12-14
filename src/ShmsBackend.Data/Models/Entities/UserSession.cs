using System;

namespace ShmsBackend.Data.Models.Entities;

/// <summary>
/// One signed-in device. A person can have several at once (laptop and phone). Only the hash of the refresh token is kept,
/// so a copy of the database cannot be used to keep a session alive. ExpiresAt is fixed at sign-in and is never pushed back
/// by renewals, so a session always ends on time.
/// </summary>
public class UserSession
{
    public Guid Id { get; set; }

    /// <summary>Admin.Id for staff, PortalUser.Id for clients.</summary>
    public Guid UserId { get; set; }

    /// <summary>"Admin" (staff) or "Portal" (tenant, agent, landlord, explorer).</summary>
    public string UserKind { get; set; } = string.Empty;

    /// <summary>SHA-256 of the current refresh token.</summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>SHA-256 of the refresh token this one replaced. Seeing it again means a copied token is being used.</summary>
    public string? PreviousTokenHash { get; set; }
    public DateTime? RotatedAt { get; set; }

    public string? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public string? IpAddress { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime LastUsedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool KeepSignedIn { get; set; }

    public DateTime? RevokedAt { get; set; }
    public string? RevokedReason { get; set; }
}
