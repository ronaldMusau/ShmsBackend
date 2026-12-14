using System;
using System.Collections.Generic;

namespace ShmsBackend.Api.Models.Responses;

public class PortalAuthResponse
{
    public string AccessToken { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public Guid UserId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }

    /// <summary>
    /// Set only when no role was given and the password opens more than one account: no tokens are issued; the app
    /// shows "Which account?" and signs in again with the chosen role.
    /// </summary>
    public List<PortalAccountChoice>? AccountChoices { get; set; }
}

/// <summary>One account the password opened (only those are ever listed).</summary>
public class PortalAccountChoice
{
    public string Role { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
}
