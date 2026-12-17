namespace BrimDeck.Core;

// Run only on explicit data removal. The uninstaller owns the default folder and
// keeps the location file for a retry if any of the other locations are offline.
public static class DataRemoval
{
    public static bool DeleteMoved(string defaultFolder)
    {
        DataHome.UseDefault(defaultFolder);
        if (!DataHome.TryLoad(out _)) return false;
        var places = DataHome.Places;
        bool complete = true;
        foreach (var (part, folder) in places.Parts)
        {
            // Several parts can share a folder with unrelated documents.
            var names = DataHome.Names(part);
            if (part == DataPart.Shelf) names = [.. names, "shelf.dat.tmp"];
            complete &= Clean(folder, names);
        }
        if (places.Leftover is { } left && !DataHome.Same(left.Folder, defaultFolder))
            complete &= Clean(left.Folder, left.Files.Select(f => f.Path).ToArray(), leftover: true);
        if (places.Root is { } root && !DataHome.Same(root, defaultFolder))
            complete &= Clean(root, null);
        return complete;
    }

    private static bool Clean(string folder, IReadOnlyList<string>? names, bool leftover = false)
    {
        try
        {
            folder = Path.GetFullPath(folder);
            if (names is null && (DataHome.Within(DataHome.Default, folder) || DataHome.Within(AppContext.BaseDirectory, folder)
                || DataHome.Same(folder, Path.GetPathRoot(folder)!))) return false;

            // Do not follow a junction substituted for any component of a configured folder.
            // Missing subfolders are already clean, but a missing volume is not.
            if (!Directory.Exists(Path.GetPathRoot(folder))) return false;
            for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
                if ((File.GetAttributes(dir.FullName) & FileAttributes.ReparsePoint) != 0) return false;

            if (names is null)
            {
                // Only an entire data folder belongs to BrimDeck. Refuse a stale path
                // now pointing to an unrelated non-empty folder.
                if (!DataHome.CanHoldData(folder)) return false;
                // Keep the ownership check valid if another entry is locked and removal is retried.
                names = Directory.GetFileSystemEntries(folder).Select(path => Path.GetFileName(path)!)
                    .OrderBy(name => name.Equals("settings.json", StringComparison.OrdinalIgnoreCase)).ToArray();
            }
            bool complete = true;
            foreach (string name in names)
            {
                if (!complete && name.Equals("settings.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (!SafeEntry(folder, name)) { complete = false; continue; }
                complete &= DataMove.Delete(folder, [name]).Count == 0;
                try { File.GetAttributes(Path.Combine(folder, name)); complete = false; }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
                if (leftover) DataMove.RemoveEmptyFolders(folder, [name]);
            }
            DataMove.RemoveIfEmpty(folder);
            return complete;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return Directory.Exists(Path.GetPathRoot(folder)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }

    // Leftovers can be nested. Never resolve a saved relative name outside its folder.
    internal static bool SafeEntry(string folder, string name)
    {
        if (Path.IsPathRooted(name)) return false;
        try
        {
            string path = folder;
            foreach (string part in name.Split('\\', '/'))
            {
                if (part.TrimEnd(' ', '.').Length == 0 || part.Contains(':')) return false;
                path = Path.Combine(path, part);
                try { if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false; }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }
}
