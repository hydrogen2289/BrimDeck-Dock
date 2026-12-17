using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BrimDeck.Core;
using Microsoft.Win32;

namespace BrimDeck.Native;

// The Qoder desktop app (and Qoder CN) is an Electron app installed per user or for every user; its uninstall entry is named
// "Qoder 0.5.14" ("Qoder CN 0.5.14") with the publisher Qoder, and its uninstaller sits in the install folder. The Qoder IDE has
// entries of its own ("Qoder IDE"), which the version in the name keeps apart. Find serves QoderProcesses, which tells the app's
// processes apart; reading the credits needs only the sign-in. The app keeps it in auth.v1.dat in its data folder, encrypted
// with Chromium's os_crypt like the other Electron apps (ChromiumSecrets).
internal static partial class QoderDesktopReader
{
    private const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly object FindGate = new();
    private static readonly (string? Path, long CheckedTicks)[] FoundCache = new (string?, long)[2];

    public static string? Find(bool china)
    {
        int slot = china ? 1 : 0;
        var exe = china ? "Qoder CN.exe" : "Qoder.exe";
        long now = Environment.TickCount64;
        lock (FindGate)
        {
            var (cached, checkedAt) = FoundCache[slot];
            if (checkedAt != 0)
            {
                if (cached is not null)
                {
                    if (File.Exists(Path.Combine(cached, exe))) return cached;
                }
                else if (now - checkedAt < 60_000) return null;
            }
        }
        var found = ScanInstall(china, exe);
        lock (FindGate) FoundCache[slot] = (found, now == 0 ? 1 : now);
        return found;
    }

    private static string? ScanInstall(bool china, string exe)
    {
        var name = china ? NameCn() : NameGlobal();
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var root = hive.OpenSubKey(Uninstall);
                if (root is null) continue;
                foreach (var subkey in root.GetSubKeyNames())
                {
                    using var entry = root.OpenSubKey(subkey);
                    if (entry?.GetValue("DisplayName") is not string display || !name.IsMatch(display) || entry.GetValue("Publisher") as string != "Qoder") continue;
                    if (Folder(entry.GetValue("UninstallString") as string) is { } folder && File.Exists(Path.Combine(folder, exe))) return folder;
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return null;
    }

    // The folder of the quoted uninstaller: "D:\Programs\Qoder\Uninstall Qoder.exe" /currentuser.
    private static string? Folder(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var match = Quoted().Match(command);
        var path = match.Success ? match.Groups[1].Value : command.Trim();
        try { return Path.GetDirectoryName(path); } catch (ArgumentException) { return null; }
    }

    // The QwenWork desktop apps (QwenWork CN, 千问办公, and the international QwenWork) are built on the same app and keep their
    // sign-in the same way, in auth-v2.dat.
    public static string? ReadSignIn(string folder, string name = "auth.v1.dat")
    {
        var file = Path.Combine(folder, name);
        if (!File.Exists(file)) return null;
        try
        {
            return ChromiumSecrets.DecryptUtf8(Path.Combine(folder, "Local State"), SharedFile.ReadAllBytes(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or FormatException or CryptographicException or ArgumentException)
        { return null; }
    }

    [GeneratedRegex(@"^Qoder \d")] private static partial Regex NameGlobal();
    [GeneratedRegex(@"^Qoder CN \d")] private static partial Regex NameCn();
    [GeneratedRegex("^\"([^\"]+)\"")] private static partial Regex Quoted();
}
