using System.IO;
using Microsoft.Win32;

namespace BrimDeck.Native;

internal static class CloudyInstall
{
    private const string Executable = "Cloudy.exe";
    private static readonly string[] Executables = [Executable];
    private const string Uninstall = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\io.github.nya-owo.cloud-nya";

    public static string? FindExecutable() => FromRegistry(Read)
        ?? PlayerInstall.FromCommonFolders(["Cloudy"], Executables)
        ?? PlayerInstall.Running(Executables);

    internal static string? FromRegistry(Func<string, string?, string?> read)
    {
        if (PlayerInstall.Checked(read(Uninstall, "DisplayIcon"), Executables) is { } icon) return icon;
        if (read(Uninstall, "InstallLocation") is { Length: > 0 } folder &&
            PlayerInstall.Checked(PlayerInstall.Located(folder, Executable), Executables) is { } installed) return installed;

        // Unpacked copies can register themselves for MP3 and FLAC. Cloudy's file type ids omit the hyphens in its app id.
        foreach (var extension in new[] { "mp3", "flac" })
        {
            string key = $@"HKEY_CLASSES_ROOT\io.github.nyaowo.cloudnya.{extension}\shell\open\command";
            if (PlayerInstall.Checked(read(key, null), Executables) is { } registered) return registered;
        }
        return null;
    }

    private static string? Read(string key, string? name)
    {
        try { return Registry.GetValue(key, name, null) as string; }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }
}
