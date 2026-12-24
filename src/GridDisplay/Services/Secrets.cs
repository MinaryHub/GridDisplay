using System.Security.Cryptography;
using System.Text;

namespace GridDisplay.Services;

/// <summary>
/// Encryption for the few secrets the wall keeps — a cell's sign-in password. Windows DPAPI with
/// the current-user scope: no key to store or lose, only the same Windows user on the same PC can
/// decrypt, and a settings file copied anywhere else carries nothing readable.
/// </summary>
internal static class Secrets
{
    /// <summary>Ties a blob to this app, so another program's DPAPI blob is not mistaken for ours.</summary>
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("GridDisplay.AutoLogin.v1");

    public static string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

    /// <summary>Null when the blob is damaged or belongs to another Windows user or PC.</summary>
    public static string? Unprotect(string blob)
    {
        if (string.IsNullOrEmpty(blob)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(blob), Entropy, DataProtectionScope.CurrentUser));
        }
        catch
        {
            return null;
        }
    }
}
