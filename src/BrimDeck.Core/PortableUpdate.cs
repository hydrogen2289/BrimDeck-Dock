using System.ComponentModel;
using System.Diagnostics;

namespace BrimDeck.Core;

// Replaces the files of a portable copy with those of a newer portable package.
//
// A portable copy is a folder with BrimDeck.portable, which lists the files the package shipped (relative paths, one per
// line). The installer never ships that file, so an installed copy, a build output or a copied folder is never treated
// as portable. Only listed files are replaced or removed; anything else in the folder stays.
//
// The running app extracts the new package and starts its executable with HelperArguments, then exits. The helper waits
// for that process, replaces the files and starts the new version. A folder the user cannot write to, such as one in
// Program Files, is replaced by a second copy of the helper started with administrator rights (ElevatedArgument); the
// first copy waits for it, so the new version starts without them. When the user declines the prompt or a file cannot
// be replaced, the old files are restored, FailureFile records why, and the old version starts again.
public static class PortableUpdate
{
    public const string ListFile = "BrimDeck.portable";
    public const string FailureFile = "restart-failure.txt";
    public const string Declined = "declined";
    public const string Failed = "failed";
    public const string HelperArgument = "--portable-update";
    public const string ElevatedArgument = "--portable-replace";
    private const string BackupPrefix = ".brimdeck-update-";
    // A backup is the only copy of the old files until they are back or the new ones are in place; then this file is written into it
    // and it is deleted. A later update deletes only a leftover backup that has it: one without it (the helper ended part way, or the
    // file could not be written) may hold old files found nowhere else, so it stays.
    public const string DoneMarker = "no-longer-needed.txt";
    // Lists, in a backup that stays, the old files that could not be put back.
    public const string KeptMarker = "restore-incomplete.txt";
    // Tests: called before the old files are put back, with the backup folder.
    internal static Action<string>? BeforeRestore;
    private const int Cancelled = 1223;

    public static bool IsPortable(string directory) => File.Exists(Path.Combine(directory, ListFile));

    // The extracted package: the folder itself, or the single folder the zip wraps the files in.
    public static string? FindPackage(string directory)
    {
        if (IsPortable(directory)) return directory;
        var folders = Directory.GetDirectories(directory);
        return folders.Length == 1 && IsPortable(folders[0]) ? folders[0] : null;
    }

    public static string[] HelperArguments(string target, int processId, string failureFile) =>
        [HelperArgument, Path.TrimEndingDirectorySeparator(target), processId.ToString(), failureFile];

    // The files a package lists, always including the list itself. A path that leaves the folder is refused.
    public static IReadOnlyList<string> Files(string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        var files = new List<string>();
        foreach (var line in File.ReadAllLines(Path.Combine(directory, ListFile)))
        {
            var file = line.Trim();
            if (file.Length == 0) continue;
            var full = Path.GetFullPath(Path.Combine(root, file));
            if (Path.IsPathRooted(file) || !full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || file.Split('\\', '/').Any(part => part is "" or "." or ".."))
                throw new InvalidDataException("The portable file list has an invalid path: " + file);
            files.Add(full[root.Length..]);
        }
        if (!files.Contains(ListFile, StringComparer.OrdinalIgnoreCase)) files.Add(ListFile);
        return files;
    }

    public static bool CanWrite(string directory)
    {
        var probe = Path.Combine(directory, BackupPrefix + Guid.NewGuid().ToString("N") + ".tmp");
        try { using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { } return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Moves the old files aside, copies the new ones and only then removes the old ones; on any error the old files return.
    public static void Apply(string source, string target)
    {
        var incoming = Files(source);
        foreach (var file in incoming)
            if (!File.Exists(Path.Combine(source, file))) throw new InvalidDataException("The portable package is missing " + file);
        var current = IsPortable(target) ? Files(target) : [];
        foreach (var leftover in Directory.GetDirectories(target, BackupPrefix + "*"))
            if (File.Exists(Path.Combine(leftover, DoneMarker))) TryDeleteTree(leftover);
        var backup = Path.Combine(target, BackupPrefix + Guid.NewGuid().ToString("N"));
        var moved = new List<string>(); var copied = new List<string>();
        void MoveAside(string file)
        {
            var path = Path.Combine(target, file);
            if (!File.Exists(path)) return;
            var aside = Path.Combine(backup, file);
            Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
            File.Move(path, aside); moved.Add(file);
        }
        try
        {
            foreach (var file in current) MoveAside(file);
            // A file of the new package that the old list did not name is kept aside too, so a failure can put it back.
            foreach (var file in incoming) if (!moved.Contains(file, StringComparer.OrdinalIgnoreCase)) MoveAside(file);
            foreach (var file in incoming)
            {
                var path = Path.Combine(target, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(Path.Combine(source, file), path); copied.Add(file);
            }
        }
        catch (Exception error)
        {
            foreach (var file in copied) TryDelete(Path.Combine(target, file));
            // The folders the new files needed go first, while empty: one may stand where an old file goes back (a file that became a
            // folder in the new version). A folder an old file needs is made again for it.
            RemoveEmptyFolders(target, incoming);
            BeforeRestore?.Invoke(backup);
            var stranded = new List<string>();
            foreach (var file in moved)
                try
                {
                    var path = Path.Combine(target, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.Move(Path.Combine(backup, file), path, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { stranded.Add(file); }
            if (stranded.Count == 0) { Discard(backup); throw; }
            // An old file that could not go back is only in the backup, which stays (it has no DoneMarker).
            try { File.WriteAllLines(Path.Combine(backup, KeptMarker), stranded); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw new IOException($"The old files could not all be put back; {stranded.Count} of them are kept in {backup}.", error);
        }
        Discard(backup);
        RemoveEmptyFolders(target, moved);
    }

    // A backup no longer needed is marked so (DoneMarker), then deleted; what cannot be deleted now goes at the next update.
    private static void Discard(string backup)
    {
        if (!Directory.Exists(backup)) return;
        try { File.WriteAllText(Path.Combine(backup, DoneMarker), ""); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        TryDeleteTree(backup);
    }

    // Runs the update step that args ask for. Returns false when they ask for none, so the app starts normally.
    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        var source = AppContext.BaseDirectory;
        if (args is [ElevatedArgument, var replace])
        {
            // Any failure: Apply has put back what it could, and the helper that started this one starts the old version again.
            try { Apply(source, replace); }
            catch (Exception) { exitCode = 1; }
            return true;
        }
        if (args is not [HelperArgument, var target, var process, var failureFile] || !int.TryParse(process, out var processId)) return false;
        try
        {
            // The old version was asked to exit before this started. However long it takes, the files are replaced only once it
            // has, and a version is started afterwards either way: giving up here would leave none running.
            using var running = Process.GetProcessById(processId);
            running.WaitForExit();
        }
        catch (ArgumentException) { }
        string? failure = null; Exception? error = null;
        try
        {
            if (CanWrite(target)) Apply(source, target);
            else failure = ReplaceElevated(target);
        }
        // Any failure, so that the version in the folder is always started again below.
        catch (Exception ex) { failure = Failed; error = ex; }
        if (failure is not null)
        {
            try { File.WriteAllText(failureFile, failure + Environment.NewLine + error); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            exitCode = 1;
        }
        // Started by this helper, which runs without administrator rights, so the app does not get them either.
        try { Process.Start(new ProcessStartInfo(Path.Combine(target, Path.GetFileName(Environment.ProcessPath!))) { UseShellExecute = true, WorkingDirectory = target })?.Dispose(); }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException) { exitCode = 1; }
        return true;
    }

    private static string? ReplaceElevated(string target)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory };
        start.ArgumentList.Add(ElevatedArgument); start.ArgumentList.Add(target);
        try
        {
            using var elevated = Process.Start(start) ?? throw new Win32Exception();
            elevated.WaitForExit();
            return elevated.ExitCode == 0 ? null : Failed;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == Cancelled) { return Declined; }
    }

    // Folders that held only replaced files are removed; the app folder itself always stays.
    private static void RemoveEmptyFolders(string target, IEnumerable<string> files)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        foreach (var folder in files.Select(file => Path.GetDirectoryName(Path.Combine(root, file))!).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(folder => folder.Length))
        {
            for (var current = folder; current.Length > root.Length && Directory.Exists(current); current = Path.GetDirectoryName(current)!)
            {
                try { if (Directory.EnumerateFileSystemEntries(current).Any()) break; Directory.Delete(current); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { break; }
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteTree(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
