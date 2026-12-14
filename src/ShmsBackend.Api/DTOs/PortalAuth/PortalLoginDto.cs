using System.ComponentModel.DataAnnotations;
using ShmsBackend.Data.Enums;

namespace ShmsBackend.Api.Models.DTOs.PortalAuth;

public class PortalLoginDto
{
    [Required]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required]
    [MinLength(8)]
    public string Password { get; set; } = string.Empty;

    [Required]
    public PortalUserType PortalUserType { get; set; }

    /// <summary>"Keep me signed in on this device": ticked = long session (30 days by default), not ticked = short (2 hours by default).</summary>
    public bool KeepSignedIn { get; set; }
}
