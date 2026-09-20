using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace RestaurantPos.Web.Services.Licensing;

/// <summary>
/// A short code identifying this PC, e.g. "7K2F9-QXM4T", that the owner reads out or WhatsApps to
/// Quetech. Derived from the Windows MachineGuid, which is stable across reboots, updates and
/// hardware changes but new after a Windows reinstall. A reinstall therefore needs a re-issued
/// license, which is the support call you want anyway.
///
/// Hashed rather than shown raw: the MachineGuid is not a secret, but there is no reason to
/// publish it, and a hash gives a short code that is easy to type.
/// </summary>
public static class MachineCode
{
    // Crockford base32: no I, L, O or U, so nothing can be misread over the phone.
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string ForThisMachine()
    {
        var identity = (OperatingSystem.IsWindows() ? ReadMachineGuid() : null) ?? Environment.MachineName;

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("RestaurantPos.machine|" + identity.Trim().ToLowerInvariant()));

        return Format(ToBase32(hash, 10));
    }

    /// <summary>Uppercase, separators ignored, and the easily-confused letters mapped as Crockford does.</summary>
    public static string Normalize(string code)
    {
        var chars = code.ToUpperInvariant()
            .Where(char.IsLetterOrDigit)
            .Select(c => c switch { 'O' => '0', 'I' or 'L' => '1', _ => c });

        return Format(new string(chars.ToArray()));
    }

    public static bool AreSame(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.Ordinal);

    private static string Format(string raw) =>
        raw.Length == 10 ? $"{raw[..5]}-{raw[5..]}" : raw;

    private static string ToBase32(byte[] bytes, int length)
    {
        var result = new StringBuilder(length);
        var buffer = 0;
        var bits = 0;
        var index = 0;

        while (result.Length < length)
        {
            if (bits < 5)
            {
                buffer = (buffer << 8) | bytes[index++];
                bits += 8;
            }

            result.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
            bits -= 5;
        }

        return result.ToString();
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadMachineGuid()
    {
        try
        {
            // Explicitly the 64-bit view, so the value is the same whatever bitness reads it.
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");

            return key?.GetValue("MachineGuid") as string;
        }
        catch
        {
            return null;
        }
    }
}
