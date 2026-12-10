using System.Security.Cryptography;
using System.Text;

namespace ShmsBackend.Api.Common;

/// <summary>
/// Refresh tokens are stored as a SHA-256 hash, never as the token itself. The person keeps the real token; a copy of the
/// database cannot be used to keep a session alive. The token is 32 random bytes, so a fast unsalted hash is safe here.
/// </summary>
public static class RefreshTokenHash
{
    public static string Of(string? token)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token ?? string.Empty)));
}
