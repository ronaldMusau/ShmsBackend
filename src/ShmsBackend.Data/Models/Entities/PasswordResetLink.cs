using System;

namespace ShmsBackend.Data.Models.Entities;

/// <summary>
/// One emailed password link (1 Jan 2027). Kind "Reset" opens the page that lists the email's accounts to reset;
/// kind "NotMe" comes in the "your password was changed" email and locks the accounts that were reset.
/// The code in the link is never stored, only its SHA-256 fingerprint. Each link works once and expires.
/// </summary>
public class PasswordResetLink
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>"Reset" or "NotMe".</summary>
    public string Kind { get; set; } = "Reset";
    /// <summary>"Client" (tenant, landlord, agent, explorer), "Staff" (manager, accountant, secretary) or "StaffPrivileged" (SuperAdmin, Admin).</summary>
    public string Scope { get; set; } = "Client";
    /// <summary>Lower-case email the link was sent to.</summary>
    public string Email { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    /// <summary>Set when the link did its job. A concurrency token, so two clicks at once can't both use it.</summary>
    public DateTime? UsedAt { get; set; }
    /// <summary>Set when a newer link for the same email and scope replaced this one.</summary>
    public DateTime? CancelledAt { get; set; }
    /// <summary>NotMe links only: the accounts that were reset, as comma-separated ids.</summary>
    public string? AccountIds { get; set; }
    /// <summary>Wrong authenticator codes given with this link. At 5 the link stops working.</summary>
    public int Attempts { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
}
