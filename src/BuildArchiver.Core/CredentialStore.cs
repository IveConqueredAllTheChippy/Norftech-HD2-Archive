// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;

namespace BuildArchiver.Core;

/// <summary>
/// Remembers the Steam sign-in token (never the password) so the next run needs no
/// password or Steam Guard code. On Windows the token is encrypted for the current
/// Windows user (DPAPI); on other systems nothing is remembered.
/// </summary>
public sealed class CredentialStore
{
    readonly string dir;

    public CredentialStore(string? dir = null)
    {
        this.dir = dir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BuildArchiver");
    }

    public static bool CanRemember => OperatingSystem.IsWindows();

    string PathFor(string user, string kind)
    {
        var safe = string.Concat(user.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_'));
        return Path.Combine(dir, $"{safe}.{kind}");
    }

    public string? Get(string user, string kind)
    {
        if (!CanRemember)
            return null;
        var p = PathFor(user, kind);
        if (!File.Exists(p))
            return null;
        try
        {
            return Encoding.UTF8.GetString(Unprotect(File.ReadAllBytes(p)));
        }
        catch (CryptographicException)
        {
            return null; // made by another Windows user or machine
        }
    }

    public void Set(string user, string kind, string? value)
    {
        if (!CanRemember)
            return;
        var p = PathFor(user, kind);
        if (string.IsNullOrEmpty(value))
        {
            File.Delete(p);
            return;
        }
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(p, Protect(Encoding.UTF8.GetBytes(value)));
    }

    public void Forget(string user)
    {
        Set(user, "token", null);
        Set(user, "guard", null);
    }

    static byte[] Protect(byte[] data) =>
        OperatingSystem.IsWindows() ? ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser) : throw new PlatformNotSupportedException();

    static byte[] Unprotect(byte[] data) =>
        OperatingSystem.IsWindows() ? ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser) : throw new PlatformNotSupportedException();
}
