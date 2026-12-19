using System;
using ShmsBackend.Data.Enums;
using ShmsBackend.Data.Models.Interfaces;

namespace ShmsBackend.Data.Models.Entities.Portal;

public abstract class PortalUser : ISoftDelete
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string? PhoneNumber { get; set; }
    public string? County { get; set; }
    public string? Constituency { get; set; }
    public string? Ward { get; set; }
    public string? Theme { get; set; }   // null = never synced; callers treat as Default theme
    public string? Mode { get; set; }    // null = never synced; callers treat as dark mode
    public DateTime? DateOfBirth { get; set; }
    public string? NationalId { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsEmailVerified { get; set; } = false;
    public string? PendingEmail { get; set; }
    public string? EmailVerificationToken { get; set; }
    public DateTime? EmailVerificationTokenExpiry { get; set; }
    public string? RefreshToken { get; set; }
    public DateTime? RefreshTokenExpiryTime { get; set; }
    public string? PasswordResetToken { get; set; }
    public DateTime? PasswordResetTokenExpiry { get; set; }

    // Login lockout + reset-attempt hardening
    public int FailedLoginAttempts { get; set; } = 0;
    public bool IsLockedOut { get; set; } = false;
    public int PasswordResetAttempts { get; set; } = 0;

    // Phone app lock: after 5 minutes without use the app asks for this 4-digit PIN instead of a full sign-in.
    // Stored as a BCrypt hash only. Wrong tries are counted; at 3 in a row that device is signed out. Staff (SuperAdmin, Admin,
    // Secretary) can clear it, which also signs the person out everywhere so a full sign-in comes before a new PIN.
    public string? AppPinHash { get; set; }
    public int AppPinFailedAttempts { get; set; } = 0;
    public DateTime? AppPinSetAt { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public PortalUserType PortalUserType { get; set; }
    public bool IsDeleted { get; set; } = false;
    public DateTime? DeletedAt { get; set; }
}
