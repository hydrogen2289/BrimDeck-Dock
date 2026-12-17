using System.ComponentModel;
using System.IO;
using Microsoft.Win32;

namespace BrimDeck.Native;

// Soda Music puts a launcher at its install root (SodaMusicLauncher.exe); the program itself sits in a version folder below it,
// which launcher_config.json's cur_path names, so a version update only replaces that folder. The uninstall entry gives the
// launcher as its DisplayIcon, which stays at the root whatever the version, so the launcher is the entry to open; the running
// process is the second source. The install folder is chosen at install time (not always under Program Files), so the common
// folders are only a fallback.
internal static class SodaMusicInstall
{
    private static readonly string[] Executables = ["SodaMusicLauncher.exe", "SodaMusic.exe"];
    private static readonly string[] NameMatches = ["SodaMusic", "汽水"];
    private static readonly string[] CommonFolders = ["SodaMusic", "Soda Music"];

    public static string? FindExecutable()
    {
        try
        {
            foreach (var (hive, view) in new[] { (RegistryHive.CurrentUser, RegistryView.Default), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.LocalMachine, RegistryView.Registry64) })
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                if (PlayerInstall.FromUninstall(root, NameMatches, Executables) is { } listed) return listed;
            }
            // Started by the user already: the running process knows where it lives, whatever the records say.
            if (PlayerInstall.Running(Executables) is { } running) return running;
            return PlayerInstall.FromCommonFolders(CommonFolders, Executables);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }
}
