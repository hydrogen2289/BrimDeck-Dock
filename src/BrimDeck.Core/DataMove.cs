namespace BrimDeck.Core;

// A file to move, by its path under the folder it is moved from.
public sealed record DataFile(string Relative, long Length);

// Why a step of a move failed: a code (DataMove.Reason) and the file it failed at, relative to the folder it was in.
public sealed class DataMoveException(string reason, string path, Exception? inner = null)
    : IOException(inner?.Message ?? reason, inner)
{
    public string Reason { get; } = reason;
    public string FilePath { get; } = path;
}

// Copying data from one folder to another, checking the copy, taking it back and deleting what was moved (DataMover). Each step
// works on the files it is given, so a folder's other files are never touched.
public static class DataMove
{
    public const string DiskFull = "disk-full", InUse = "in-use", Denied = "denied", Missing = "missing", Mismatch = "mismatch",
        Exists = "exists", Other = "other", Cancelled = "cancelled";

    // Links are neither followed nor moved: what is behind one is not BrimDeck's to copy or delete. Hidden and system files are.
    // The top-level names moved from a folder: the given ones that are there, or (names null) everything in it but skip.
    public static List<string> Entries(string from, IReadOnlyList<string>? names, IReadOnlySet<string> skip)
    {
        if (!Directory.Exists(from)) return [];
        if (names is not null)
        {
            var present = new List<string>();
            foreach (string name in names)
            {
                string path = Path.Combine(from, name);
                try
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException(path);
                    present.Add(name);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            }
            return present;
        }
        var info = new DirectoryInfo(from);
        return [.. info.EnumerateFileSystemInfos("*", Shallow).Where(entry => !Linked(entry) && !skip.Contains(entry.Name)).Select(entry => entry.Name)];
    }

    // Every file and folder under the entries, files with their sizes.
    public static (List<DataFile> Files, List<string> Folders) List(string from, IEnumerable<string> entries)
    {
        var files = new List<DataFile>(); var folders = new List<string>();
        foreach (var name in entries)
        {
            string path = Path.Combine(from, name);
            if (File.Exists(path)) { files.Add(new(name, new FileInfo(path).Length)); continue; }
            if (!Directory.Exists(path)) continue;
            folders.Add(name);
            Walk(new DirectoryInfo(path), entry =>
            {
                string relative = Path.GetRelativePath(from, entry.FullName);
                if (entry is FileInfo file) files.Add(new(relative, file.Length)); else if (!Linked(entry)) folders.Add(relative);
            });
        }
        return (files, folders);
    }

    // Visits everything under a folder, a folder before what is in it. A link is visited but not entered.
    private static void Walk(DirectoryInfo folder, Action<FileSystemInfo> visit)
    {
        foreach (var entry in folder.EnumerateFileSystemInfos("*", Shallow).ToList())
        {
            if (entry is FileInfo file) { if (!Linked(file)) visit(file); continue; }
            visit(entry);
            if (!Linked(entry)) Walk((DirectoryInfo)entry, visit);
        }
    }
    private static bool Linked(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0;
    private static readonly EnumerationOptions Shallow = new() { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false };

    // Copies, remembering what it made so a failure or a cancel takes it all back (Undo). progress: files and bytes done.
    public sealed class Copy(string from, string to)
    {
        private readonly List<string> _files = [], _folders = [];
        public int Retries { get; set; } = 6;
        public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

        public void Run(List<DataFile> files, List<string> folders, Action<int, long>? progress, CancellationToken stop)
        {
            MakeFolder(to);
            foreach (var folder in folders) MakeFolder(Path.Combine(to, folder));
            int done = 0; long bytes = 0;
            foreach (var file in files)
            {
                if (stop.IsCancellationRequested) throw new DataMoveException(Cancelled, file.Relative);
                string source = Path.Combine(from, file.Relative), target = Path.Combine(to, file.Relative);
                MakeFolder(Path.GetDirectoryName(target)!);
                if (File.Exists(target)) throw new DataMoveException(Exists, file.Relative);
                for (int attempt = 0; ; attempt++)
                {
                    try { File.Copy(source, target, false); _files.Add(target); break; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // A copy cut off part way (a full disk) leaves its start behind: it goes with the rest.
                        if (File.Exists(target) && !_files.Contains(target)) _files.Add(target);
                        string reason = Reason(ex);
                        if (reason == InUse && attempt < Retries && !stop.IsCancellationRequested) { Thread.Sleep(RetryDelay); continue; }
                        throw new DataMoveException(reason, file.Relative, ex);
                    }
                }
                done++; bytes += file.Length;
                progress?.Invoke(done, bytes);
            }
        }

        private void MakeFolder(string folder)
        {
            if (Directory.Exists(folder)) return;
            // The folders made, outermost first, so Undo removes them innermost first.
            var made = new List<string>();
            for (var at = folder; at is not null && !Directory.Exists(at); at = Path.GetDirectoryName(at)) made.Insert(0, at);
            try { Directory.CreateDirectory(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new DataMoveException(Reason(ex), Path.GetRelativePath(to, folder), ex); }
            _folders.AddRange(made);
        }

        // Deletes what this copy made; returns how many files could not be deleted.
        public int Undo()
        {
            int left = 0;
            foreach (var file in _files)
                try { if (File.Exists(file)) { File.SetAttributes(file, FileAttributes.Normal); File.Delete(file); } }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left++; }
            for (int i = _folders.Count - 1; i >= 0; i--)
                try { if (Directory.Exists(_folders[i]) && !Directory.EnumerateFileSystemEntries(_folders[i]).Any()) Directory.Delete(_folders[i]); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _files.Clear(); _folders.Clear();
            return left;
        }
    }

    // Every copied file is there at its size; throws at the first one that is not.
    public static void Verify(string to, IEnumerable<DataFile> files)
    {
        foreach (var file in files)
        {
            var info = new FileInfo(Path.Combine(to, file.Relative));
            if (!info.Exists || info.Length != file.Length) throw new DataMoveException(Mismatch, file.Relative);
        }
    }

    // Deletes the entries from a folder, file by file; returns those that stayed. Folders left empty go too.
    public static List<DataLeftoverFile> Delete(string from, IEnumerable<string> entries)
    {
        var left = new List<DataLeftoverFile>();
        void Remove(string path)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left.Add(new(Path.GetRelativePath(from, path), Reason(ex))); }
        }
        foreach (var name in entries)
        {
            string path = Path.Combine(from, name);
            if (File.Exists(path)) { Remove(path); continue; }
            if (!Directory.Exists(path)) continue;
            try
            {
                var folders = new List<string> { path };
                // A link inside is removed as a link; what it points to stays.
                Walk(new DirectoryInfo(path), entry =>
                {
                    if (entry is FileInfo) Remove(entry.FullName);
                    else if (Linked(entry))
                        try { Directory.Delete(entry.FullName); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left.Add(new(Path.GetRelativePath(from, entry.FullName), Reason(ex))); }
                    else folders.Add(entry.FullName);
                });
                foreach (var folder in folders.OrderByDescending(folder => folder.Length))
                    try { if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left.Add(new(name, Reason(ex))); }
        }
        return left;
    }

    // Deletes leftover files again; returns those that still stay. A file already gone counts as deleted.
    public static List<DataLeftoverFile> DeleteAgain(DataLeftover leftover)
    {
        var left = new List<DataLeftoverFile>();
        var checkedPaths = new List<string>();
        foreach (var file in leftover.Files)
        {
            if (!DataRemoval.SafeEntry(leftover.Folder, file.Path)) { left.Add(file with { Reason = Denied }); continue; }
            checkedPaths.Add(file.Path);
            string path = Path.Combine(leftover.Folder, file.Path);
            if (Directory.Exists(path)) { left.AddRange(Delete(leftover.Folder, [file.Path])); continue; }
            try { if (File.Exists(path)) { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); } }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left.Add(file with { Reason = Reason(ex) }); }
        }
        RemoveEmptyFolders(leftover.Folder, checkedPaths);
        return left;
    }

    // Removes the folders under from that held the given paths, once empty, innermost first.
    public static void RemoveEmptyFolders(string from, IEnumerable<string> paths)
    {
        var folders = paths.SelectMany(path =>
        {
            var list = new List<string>();
            for (var at = Path.GetDirectoryName(path); !string.IsNullOrEmpty(at); at = Path.GetDirectoryName(at)) list.Add(at);
            return list;
        }).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(folder => folder.Length);
        foreach (var folder in folders)
            try { string full = Path.Combine(from, folder); if (Directory.Exists(full) && !Directory.EnumerateFileSystemEntries(full).Any()) Directory.Delete(full); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // A folder BrimDeck made for itself, removed once nothing is left in it.
    public static void RemoveIfEmpty(string folder)
    {
        try { if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // The code for what went wrong with a file.
    public static string Reason(Exception error)
    {
        if (error is DataMoveException moved) return moved.Reason;
        if (error is UnauthorizedAccessException) return Denied;
        if (error is FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException) return Missing;
        int code = error.HResult & 0xFFFF;
        return code switch
        {
            32 or 33 => InUse,         // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
            39 or 112 => DiskFull,     // ERROR_HANDLE_DISK_FULL, ERROR_DISK_FULL
            80 or 183 => Exists,       // ERROR_FILE_EXISTS, ERROR_ALREADY_EXISTS
            2 or 3 or 15 or 21 or 53 or 67 => Missing, // not found, no drive, drive not ready, network path or name not found
            5 => Denied,
            _ => Other,
        };
    }
}
