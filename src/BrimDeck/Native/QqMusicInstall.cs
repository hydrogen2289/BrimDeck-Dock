using System.ComponentModel;
using System.IO;
using Microsoft.Win32;

namespace BrimDeck.Native;

// QQ Music keeps no single documented place for its installation. Its installer writes an uninstall entry, it registers the
// qqmusic:// handler, it may be running, and the common folders cover a machine where the entry is missing. Its versions have
// not always used the same executable name, so every place is checked for each known name rather than for QQMusic.exe alone.
internal static class QqMusicInstall
{
    private static readonly string[] Executables = ["QQMusic.exe", "QQMusicQ.exe", "qqmusicex.exe"];
    private static readonly string[] ProtocolClasses = ["qqmusic", "QQMusic"];
    private static readonly string[] NameMatches = ["QQ音乐", "QQMusic"];
    private static readonly string[] CommonFolders = [@"Tencent\QQMusic", @"Tencent\QQMusicQ", "QQMusic", "QQMusicQ"];

    public static string? FindExecutable()
    {
        try
        {
            // The installer's own record is the most exact: it names the program it installed and the folder it went into.
            foreach (var (hive, view) in new[] { (RegistryHive.CurrentUser, RegistryView.Default), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.LocalMachine, RegistryView.Registry64) })
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                if (PlayerInstall.FromUninstall(root, NameMatches, Executables) is { } listed) return listed;
                if (FromTencentKey(root) is { } registered) return registered;
            }
            // The handler remains when the uninstall entry is missing; its command names the same program.
            foreach (var name in ProtocolClasses)
            {
                using var handler = Registry.ClassesRoot.OpenSubKey(name + @"\shell\open\command");
                if (PlayerInstall.Checked(handler?.GetValue(null) as string, Executables) is { } handled) return handled;
            }
            // Started by the user already: the running process knows where it lives, whatever the records say.
            if (PlayerInstall.Running(Executables) is { } running) return running;
            // Last, the folders the installer uses by default.
            return PlayerInstall.FromCommonFolders(CommonFolders, Executables);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    // Tencent's own records, for the builds that do not write the uninstall entry.
    private static string? FromTencentKey(RegistryKey root)
    {
        foreach (var path in new[] { @"Software\Tencent\QQMusic", @"Software\Tencent\QQMusicQ" })
        {
            using var key = root.OpenSubKey(path);
            if (key is null) continue;
            foreach (var name in new[] { "InstallPath", "InstallLocation", "AppPath", "Path" })
            {
                if (key.GetValue(name) is not string { Length: > 0 } folder) continue;
                foreach (var executable in Executables)
                    if (PlayerInstall.Checked(PlayerInstall.Located(folder, executable), Executables) is { } located) return located;
            }
        }
        return null;
    }
}
