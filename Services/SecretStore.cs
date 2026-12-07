using System;
using System.Security.Cryptography;
using System.Text;

namespace ClaudeCouncilManager.Services;

/// <summary>
/// Secrets kept in the database (the hub's console token) are encrypted with DPAPI for the current
/// Windows user: a copy of the database is useless on another account or machine.
/// </summary>
public static class SecretStore
{
    private static readonly byte[] Entropy = "ClaudeCouncilManager.HubToken"u8.ToArray();

    public static string? Protect(string? secret)
        => string.IsNullOrEmpty(secret)
            ? null
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser));

    /// <summary>The secret, or null when there is none or it was encrypted for another user.</summary>
    public static string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
