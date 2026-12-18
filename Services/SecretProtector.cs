using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace FleetConsole.Services;

/// <summary>
/// DPAPI, current-user scope, for the one secret this app keeps on disk (the Dell API secret).
/// settings.json is otherwise plain text that people copy around. The cost: a settings file
/// moved to another account or machine cannot decrypt it, and the secret has to be re-entered.
/// Kept out of Storage.cs so that file stays linkable into the plain net10.0 test harness.
/// </summary>
[SupportedOSPlatform("windows")]
public static class SecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("FleetConsole.DellWarranty");

    public static string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

    /// <summary>Null when blank, corrupt, or encrypted by a different account.</summary>
    public static string? Unprotect(string? cipher)
    {
        if (string.IsNullOrWhiteSpace(cipher)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(cipher), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }
}
