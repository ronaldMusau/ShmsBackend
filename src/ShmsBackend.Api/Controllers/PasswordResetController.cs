using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using ShmsBackend.Api.Models.DTOs.Auth;
using ShmsBackend.Api.Models.Responses;
using ShmsBackend.Api.Services.Auth;
using ShmsBackend.Api.Services.Security;

namespace ShmsBackend.Api.Controllers;

/// <summary>
/// Password reset by emailed link for every account type (1 Jan 2027, #24): client portal, phone app and staff portal.
/// Every action is anonymous (marked one by one, as the endpoint guard test requires). The request always gets the same answer; the other calls need the link's code.
/// </summary>
[ApiController]
[Route("api/password-reset")]
public class PasswordResetController : ControllerBase
{
    public const string SentMessage = "If this email has an account, we've sent a link to reset the password.";

    private readonly IPasswordResetService _reset;
    private readonly IThreatGuard _guard;
    private readonly IConfiguration _cfg;

    public PasswordResetController(IPasswordResetService reset, IThreatGuard guard, IConfiguration cfg)
    {
        _reset = reset; _guard = guard; _cfg = cfg;
    }

    private string Ip => HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    private string UserAgent => Request.Headers.UserAgent.ToString();

    /// <summary>True when the separate SuperAdmin/Admin page may be used from this address (the same rule as its sign-in).</summary>
    private async Task<bool> PrivilegedAllowedAsync()
    {
        var st = await _guard.GetSettingsAsync();
        return !PrivilegedIpRule.Active(st, _cfg) || PrivilegedIpRule.IsAllowed(Ip, st.PrivilegedAllowedIps);
    }

    [AllowAnonymous]
    [HttpPost("request")]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<IActionResult> RequestReset([FromBody] ResetRequestDto dto)
    {
        var reply = Ok(ApiResponse<string>.SuccessResponse(null, SentMessage));
        if (!ModelState.IsValid) return reply;   // same answer for a bad email as for an unknown one

        string scope;
        if (string.Equals(dto.Scope, "client", StringComparison.OrdinalIgnoreCase)) scope = ResetScopes.Client;
        else if (string.Equals(dto.Scope, "staff", StringComparison.OrdinalIgnoreCase))
        {
            if (dto.StaffPortal && !await PrivilegedAllowedAsync()) return reply;   // nothing is sent, nothing is said
            scope = dto.StaffPortal ? ResetScopes.StaffPrivileged : ResetScopes.Staff;
        }
        else return reply;

        _reset.Queue(dto.Email, scope, Ip, UserAgent);
        return reply;
    }

    [AllowAnonymous]
    [HttpPost("open")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Open([FromBody] ResetTokenDto dto)
    {
        if (!ModelState.IsValid) return BadRequest(ApiResponse<string>.FailureResponse(PasswordResetService.ExpiredMessage));
        var r = await _reset.OpenAsync(dto.Token, await PrivilegedAllowedAsync());
        return r.Success ? Ok(r) : BadRequest(r);
    }

    [AllowAnonymous]
    [HttpPost("complete")]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<IActionResult> Complete([FromBody] CompleteResetDto dto)
    {
        if (!ModelState.IsValid) return BadRequest(ApiResponse<string>.FailureResponse("Check the form and try again."));
        var r = await _reset.CompleteAsync(dto, await PrivilegedAllowedAsync(), Ip, UserAgent);
        return r.Success ? Ok(r) : BadRequest(r);
    }

    [AllowAnonymous]
    [HttpPost("not-me/open")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> OpenNotMe([FromBody] ResetTokenDto dto)
    {
        if (!ModelState.IsValid) return BadRequest(ApiResponse<string>.FailureResponse(PasswordResetService.ExpiredMessage));
        var r = await _reset.OpenNotMeAsync(dto.Token);
        return r.Success ? Ok(r) : BadRequest(r);
    }

    [AllowAnonymous]
    [HttpPost("not-me/confirm")]
    [EnableRateLimiting("auth-sensitive")]
    public async Task<IActionResult> ConfirmNotMe([FromBody] ResetTokenDto dto)
    {
        if (!ModelState.IsValid) return BadRequest(ApiResponse<string>.FailureResponse(PasswordResetService.ExpiredMessage));
        var r = await _reset.ConfirmNotMeAsync(dto.Token, Ip);
        return r.Success ? Ok(r) : BadRequest(r);
    }
}
