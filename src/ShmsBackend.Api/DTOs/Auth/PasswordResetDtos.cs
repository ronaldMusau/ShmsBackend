using System.ComponentModel.DataAnnotations;

namespace ShmsBackend.Api.Models.DTOs.Auth;

/// <summary>Forgot password (1 Jan 2027): the email only. Staff pages send staffPortal=true from the separate SuperAdmin/Admin page.</summary>
public class ResetRequestDto
{
    [Required, EmailAddress, MaxLength(256)]
    public string Email { get; set; } = string.Empty;
    /// <summary>"client" (portal and app) or "staff" (staff portal).</summary>
    [Required, MaxLength(10)]
    public string Scope { get; set; } = "client";
    public bool StaffPortal { get; set; }
}

public class ResetTokenDto
{
    [Required, MaxLength(64)]
    public string Token { get; set; } = string.Empty;
}

public class CompleteResetDto
{
    [Required, MaxLength(64)]
    public string Token { get; set; } = string.Empty;
    /// <summary>The ticked accounts, by role name as the open call listed them.</summary>
    [Required]
    public List<string> Roles { get; set; } = new();
    [Required, MaxLength(128)]
    public string NewPassword { get; set; } = string.Empty;
    /// <summary>Staff only: authenticator code per role, for the accounts listed with needsCode.</summary>
    public Dictionary<string, string>? Codes { get; set; }
}

public class ResetAccountDto
{
    public string Role { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public bool NeedsCode { get; set; }
}

public class ResetLinkInfoDto
{
    public string Email { get; set; } = string.Empty;
    public List<ResetAccountDto> Accounts { get; set; } = new();
}

public class NotMeInfoDto
{
    public string Email { get; set; } = string.Empty;
    public List<string> Accounts { get; set; } = new();
}
