using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using ShmsBackend.Api.Configuration;
using ShmsBackend.Data.Enums;

namespace ShmsBackend.Api.Services.Auth;

public class TokenService : ITokenService
{
    public const string SessionClaim = "shms_sid";   // own name: "sid" would be remapped to ClaimTypes.Sid on the way in

    private readonly JwtOptions _jwtOptions;
    private readonly ILogger<TokenService> _logger;

    public TokenService(IOptions<JwtOptions> jwtOptions, ILogger<TokenService> logger)
    {
        _jwtOptions = jwtOptions.Value;
        _logger = logger;
    }

    public string GenerateAccessToken(Guid userId, string email, UserType userType, Guid? sessionId = null)
    {
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Email, email),
            new Claim(ClaimTypes.Role, userType.ToString()),
            new Claim("user_type", userType.ToString()),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };
        // The device session this token belongs to: lets logout end only this device, and lets a session that was
        // ended elsewhere stop working on the next request.
        if (sessionId.HasValue) claims.Add(new Claim(SessionClaim, sessionId.Value.ToString()));

        _logger.LogInformation("Generated admin access token for {Email} as {UserType}", email, userType);

        return BuildToken(claims, _jwtOptions.AdminAccessTokenExpirationMinutes);
    }

    public string GeneratePortalAccessToken(Guid userId, string email, PortalUserType portalUserType, Guid? sessionId = null)
    {
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Email, email),
            new Claim(ClaimTypes.Role, portalUserType.ToString()),
            new Claim("portal_user_type", portalUserType.ToString()),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };
        // The device session this token belongs to: lets logout end only this device, and lets a session that was
        // ended elsewhere stop working on the next request.
        if (sessionId.HasValue) claims.Add(new Claim(SessionClaim, sessionId.Value.ToString()));

        _logger.LogInformation("Generated portal access token for {Email} as {PortalUserType}", email, portalUserType);

        return BuildToken(claims, _jwtOptions.PortalAccessTokenExpirationMinutes);
    }

    public string GenerateRefreshToken()
    {
        var randomNumber = new byte[32];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(randomNumber);
        return Convert.ToBase64String(randomNumber);
    }

    public ClaimsPrincipal? GetPrincipalFromExpiredToken(string token)
    {
        var tokenValidationParameters = new TokenValidationParameters
        {
            ValidateAudience = true,
            ValidateIssuer = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_jwtOptions.Secret)),
            ValidateLifetime = false,
            ValidIssuer = _jwtOptions.Issuer,
            ValidAudience = _jwtOptions.Audience
        };

        var tokenHandler = new JwtSecurityTokenHandler();

        try
        {
            var principal = tokenHandler.ValidateToken(token, tokenValidationParameters, out SecurityToken securityToken);

            if (securityToken is not JwtSecurityToken jwtSecurityToken ||
                !jwtSecurityToken.Header.Alg.Equals(SecurityAlgorithms.HmacSha256, StringComparison.InvariantCultureIgnoreCase))
            {
                throw new SecurityTokenException("Invalid token");
            }

            return principal;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error validating expired token");
            return null;
        }
    }

    public Task<bool> ValidateRefreshTokenAsync(Guid userId, string refreshToken)
    {
        return Task.FromResult(!string.IsNullOrEmpty(refreshToken));
    }

    private string BuildToken(List<Claim> claims, int expiresMinutes)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_jwtOptions.Secret));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _jwtOptions.Issuer,
            audience: _jwtOptions.Audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(expiresMinutes),
            signingCredentials: credentials
        );

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
