using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace BrimDeck.Native;

// Where a desktop player keeps its program. The players are found the same way: the installer's uninstall entry, then the
// running process, then the folders the installer uses by default. What differs between players is the files it is known by and
// the folders it is installed to, which each caller passes in.
internal static class PlayerInstall
{
    // The program an uninstall entry lists, as its DisplayIcon or in the folder it installed to: null when the entry is another
    // program's, or when its values name none of the player's files. One entry that cannot be read (another program's, refused by
    // its ACL) is skipped, so the entries after it still count.
    public static string? FromUninstall(RegistryKey root, string[] nameMatches, string[] executables)
    {
        using var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
        if (uninstall is null) return null;
        foreach (var name in uninstall.GetSubKeyNames())
        {
            try
            {
                using var entry = uninstall.OpenSubKey(name);
                if (entry?.GetValue("DisplayName") is not string display) continue;
                if (!nameMatches.Any(match => display.Contains(match, StringComparison.OrdinalIgnoreCase))) continue;
                if (Checked(entry.GetValue("DisplayIcon") as string, executables) is { } icon) return icon;
                if (entry.GetValue("InstallLocation") is string { Length: > 0 } folder)
                    foreach (var executable in executables)
                        if (Checked(Located(folder, executable), executables) is { } located) return located;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return null;
    }

    // The program a running process of the player lives in: the process knows where it lives, whatever the records say.
    public static string? Running(string[] executables)
    {
        if (!ProcessSnapshot.Any(name => Known(name, executables))) return null;
        foreach (var executable in executables)
        {
            var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
            try
            {
                foreach (var process in processes)
                {
                    string? path;
                    try { path = process.MainModule?.FileName; }
                    catch (Win32Exception) { continue; }
                    catch (InvalidOperationException) { continue; }
                    if (Checked(path, executables) is { } running) return running;
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        return null;
    }

    // Last, the folders the installer uses by default, under each of the program folders a user install can land in.
    public static string? FromCommonFolders(string[] folders, string[] executables)
    {
        string?[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
        ];
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root)) continue;
            foreach (var folder in folders)
                foreach (var executable in executables)
                    if (Checked(Path.Combine(root, folder, executable), executables) is { } found) return found;
        }
        return null;
    }

    public static string Located(string folder, string executable)
        => Path.Combine(folder.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), executable);

    // A value that names one of the player's programs and whose file is there; the entry's icon offset (",0") and a command's
    // arguments are cut away first.
    public static string? Checked(string? value, string[] executables)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (value.StartsWith('"'))
        {
            int end = value.IndexOf('"', 1);
            value = end > 0 ? value[1..end] : value.Trim('"');
        }
        else
        {
            int comma = value.LastIndexOf(',');
            if (comma > 0 && int.TryParse(value[(comma + 1)..].Trim(), out _)) value = value[..comma];
            value = value.Trim().Trim('"');
            // A bare value may be the program's path (one whose folder is named with ".exe" in it) or a command with arguments:
            // the whole value is taken when it names the program, and only a command is cut at its program.
            if (At(value, executables) is { } whole) return whole;
            int exe = value.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exe >= 0) value = value[..(exe + 4)];
            value = value.Trim().Trim('"');
        }
        return At(value, executables);
    }

    // Whether a process name is one of the player's programs. Separated from Running: a name taken as a span cannot be used
    // inside a lambda.
    private static bool Known(ReadOnlySpan<char> name, string[] executables)
    {
        foreach (var executable in executables)
            if (name.Equals(executable, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // The program that path names, when it is one of the player's and its file is there.
    private static string? At(string value, string[] executables)
    {
        if (value.Length == 0) return null;
        try { value = Path.GetFullPath(value); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        foreach (var executable in executables)
            if (string.Equals(Path.GetFileName(value), executable, StringComparison.OrdinalIgnoreCase) && File.Exists(value)) return value;
        return null;
    }
}
