using System.Security.Cryptography;
using System.Text;

namespace CouncilMesh.Hub;

/// <summary>Random bearer tokens; only their SHA-256 hash is ever stored.</summary>
public static class Tokens
{
    public static string New() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Constant-time comparison of a presented token against stored hashes.</summary>
    public static bool Matches(string token, IEnumerable<string> hashes)
    {
        var presented = Encoding.ASCII.GetBytes(Hash(token));
        var match = false;
        foreach (var h in hashes)
            match |= CryptographicOperations.FixedTimeEquals(presented, Encoding.ASCII.GetBytes(h.Trim().ToLowerInvariant()));
        return match;
    }

    /// <summary>The token of an <c>Authorization: Bearer …</c> header, or null.</summary>
    public static string? FromAuthorizationHeader(string? header)
        => header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && header.Length > 7
            ? header[7..].Trim()
            : null;
}
