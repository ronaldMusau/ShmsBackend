using System.ComponentModel.DataAnnotations;
using ShmsBackend.Data.Enums;

namespace ShmsBackend.Api.Models.DTOs.Auth;

public class LoginDto
{
    [Required]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required]
    [MinLength(6)]
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// The role to sign in as. Left out (25 Dec 2026, same as the client portal and phone app): the server finds which of this
    /// email's staff accounts the password opens, among the roles that page allows (the staff page: SuperAdmin and Admin;
    /// the public page: Manager, Accountant, Secretary). One = signed in, several = "Which account?", none = failed try.
    /// Sent only after "Which account?".
    /// </summary>
    public UserType? SelectedUserType { get; set; }

    /// <summary>True only from the separate staff sign-in page. SuperAdmin and Admin can only sign in there; everyone else only on the public page.</summary>
    public bool StaffPortal { get; set; }
}