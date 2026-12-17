using System.IO;
using BrimDeck;
using BrimDeck.Native;

// Run with "music-launchers". No player installation, running process or registry changes are needed.
internal static class MusicLauncherChecks
{
    public static int Run()
    {
        foreach (var kind in Enum.GetValues<MusicPlayerKind>())
            if (MusicLauncher.Art(kind) is not { IsFrozen: true } art || MusicLauncher.Art(kind) != art)
                throw new InvalidOperationException($"Missing or uncached launcher icon for {kind}.");
        if (MusicLauncher.FullName(MusicPlayerKind.Cloudy) != "Cloudy")
            throw new InvalidOperationException("The Cloudy tile should identify its player.");
        Console.WriteLine("PASS: every launcher has a cached icon and the Cloudy tile has its own name");

        var folder = Directory.CreateTempSubdirectory("Cloudy test ");
        string player = Path.Combine(folder.FullName, "Cloudy.exe");
        string other = Path.Combine(folder.FullName, "Uninstall.exe");
        try
        {
            File.WriteAllBytes(player, []);
            File.WriteAllBytes(other, []);
            if (CloudyInstall.FromRegistry((_, name) => name == "DisplayIcon" ? $"\"{player}\",0" : null) != player)
                throw new InvalidOperationException("Cloudy's display icon should identify the executable.");
            if (CloudyInstall.FromRegistry((_, name) => name == "InstallLocation" ? folder.FullName : other) != player)
                throw new InvalidOperationException("An uninstaller icon should fall back to the installed player.");
            foreach (string extension in new[] { "mp3", "flac" })
            {
                string key = $@"HKEY_CLASSES_ROOT\io.github.nyaowo.cloudnya.{extension}\shell\open\command";
                if (CloudyInstall.FromRegistry((path, name) => path == key && name is null ? $"\"{player}\" \"%1\"" : null) != player)
                    throw new InvalidOperationException($"The {extension} handler should yield only Cloudy's path.");
            }
            File.Delete(player);
            if (CloudyInstall.FromRegistry((_, _) => player) is not null)
                throw new InvalidOperationException("A stale registration should not create a tile.");
            Console.WriteLine("PASS: Cloudy installation, file associations and stale registrations");
            return 0;
        }
        finally { folder.Delete(true); }
    }
}
