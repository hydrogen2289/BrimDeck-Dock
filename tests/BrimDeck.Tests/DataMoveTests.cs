using BrimDeck.Core;
using BrimDeck.Core.Agenda;

// Moving the data (About › 数据存储): where it is (data-location.json), which folder the data can move to, copying
// with its check and its undo, deleting what was moved and remembering what could not be, and a planner whose chosen folder is
// missing.
static class DataMoveTests
{
    public static void Run(string root, Action<string, bool> check)
    {
        string original = DataHome.Default;
        try
        {
            Places(Path.Combine(root, "data-places"), check);
            Target(Path.Combine(root, "data-target"), check);
            CopyAndDelete(Path.Combine(root, "data-copy"), check);
            Undo(Path.Combine(root, "data-undo"), check);
            Leftovers(Path.Combine(root, "data-leftover"), check);
            Overlaps(check);
            Reasons(check);
            AgendaWaits(Path.Combine(root, "data-agenda"), check);
            Jobs(Path.Combine(root, "data-jobs"), check);
            Removal(Path.Combine(root, "data-uninstall"), check);
        }
        finally { DataHome.UseDefault(original); }
    }

    private static void Removal(string folder, Action<string, bool> check)
    {
        string home = Path.Combine(folder, "default"), root = Path.Combine(folder, "root"), shared = Path.Combine(folder, "shared");
        string old = Path.Combine(folder, "old"), offline = Path.Combine(folder, "offline");
        DataHome.UseDefault(home);
        void Write(string at, string name)
        {
            string path = Path.Combine(at, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{}");
        }
        Write(root, "settings.json");
        Write(root, "cache/locked.dat");
        Write(shared, "mine.txt");
        Write(old, "mine.txt");
        Write(old, "shelf/left.dat");
        string[] owned = ["agenda/events/event.ics", "shelf.dat", "shelf.dat.tmp", "shelf/1.png", "notices/history", "updates/pending.json", "themes/my.json", "backups/file"];
        foreach (string name in owned) Write(shared, name);
        var places = new DataPlaces { Root = root, Leftover = new(old, [new("shelf/left.dat", DataMove.InUse)]) };
        foreach (var part in Enum.GetValues<DataPart>()) places = places.WithPart(part, shared);
        DataHome.Save(places.WithPart(DataPart.Agenda, offline));
        var move = Move("part", DataPart.Agenda, offline, shared, mode: "replace");
        check("data move: missing source stops before replace and preserves the original location",
            move.Reason == "source-unavailable" && DataHome.Folder(DataPart.Agenda) == offline && File.Exists(Path.Combine(shared, owned[0])));
        DataHome.Save(places);
        using (File.Open(DataHome.PlacePath, FileMode.Open, FileAccess.Read, FileShare.None))
            check("uninstall: locked locations do not authorize deletion", !DataRemoval.DeleteMoved(home) && File.Exists(Path.Combine(root, "settings.json")));
        using (File.Open(Path.Combine(root, "cache/locked.dat"), FileMode.Open, FileAccess.Read, FileShare.None))
            check("uninstall: locked files report an incomplete cleanup and allow a retry", !DataRemoval.DeleteMoved(home)
                && File.Exists(DataHome.PlacePath) && File.Exists(Path.Combine(root, "settings.json")));
        check("uninstall: retry clears the moved root and listed leftovers", DataRemoval.DeleteMoved(home)
            && !Directory.Exists(root) && !Directory.Exists(Path.Combine(old, "shelf")) && File.Exists(Path.Combine(old, "mine.txt")));
        check("uninstall: all six parts removed without touching unrelated files", owned.All(name => !File.Exists(Path.Combine(shared, name)))
            && File.Exists(Path.Combine(shared, "mine.txt")) && File.Exists(DataHome.PlacePath));
        check("uninstall: repeating cleanup is safe", DataRemoval.DeleteMoved(home));
        DataHome.Save(new DataPlaces { Root = shared, Leftover = new(old, [new("../shared/mine.txt", DataMove.InUse)]) });
        check("uninstall: stale root and out-of-folder leftovers cannot remove unrelated files",
            !DataRemoval.DeleteMoved(home) && File.Exists(Path.Combine(shared, "mine.txt")));
        File.WriteAllText(DataHome.PlacePath, "{");
        check("uninstall: malformed location files are reported", !DataRemoval.DeleteMoved(home));
    }

    private static void Places(string folder, Action<string, bool> check)
    {
        DataHome.UseDefault(folder);
        check("data places: no file means everything in the default folder", DataHome.Load() == DataPlaces.Defaults && DataHome.Root == folder && !DataHome.Moved);
        var places = new DataPlaces { Root = @"D:\Data\BrimDeck", Leftover = new(@"C:\Old\BrimDeck", [new("shelf\\a.dat", DataMove.InUse)]) }
            .WithPart(DataPart.Agenda, @"D:\Sync\BrimDeck").WithPart(DataPart.Shelf, @"F:\BrimDeck");
        DataHome.Save(places);
        var read = DataHome.Read(DataHome.PlacePath);
        check("data places: the data folder is read back", read.Root == @"D:\Data\BrimDeck");
        check("data places: parts kept apart are read back", read.Parts.Count == 2 && read.Parts[DataPart.Agenda] == @"D:\Sync\BrimDeck" && read.Parts[DataPart.Shelf] == @"F:\BrimDeck");
        check("data places: leftover files are read back", read.Leftover is { Folder: @"C:\Old\BrimDeck", Files: [{ Path: "shelf\\a.dat", Reason: DataMove.InUse }] });
        DataHome.Load();
        check("data places: a part kept apart has its own folder", DataHome.Folder(DataPart.Agenda) == @"D:\Sync\BrimDeck" && DataHome.KeptApart(DataPart.Agenda));
        check("data places: a part that follows is in the data folder", DataHome.Folder(DataPart.Notices) == @"D:\Data\BrimDeck" && !DataHome.KeptApart(DataPart.Notices));
        DataHome.Save(DataPlaces.Defaults);
        check("data places: the default places leave no file", !File.Exists(DataHome.PlacePath) && DataHome.Root == folder);
        DataHome.Save(places);
        using (File.Open(DataHome.PlacePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            check("data places: a locked file stops startup without switching folders",
                !DataHome.TryLoad(out var error) && error is IOException && DataHome.Places == places);
            var move = Move("root", null, folder, Path.Combine(folder, "new"));
            check("data places: a locked file stops the move before copying", !move.Ok && move.File == DataHome.PlacePath && !Directory.Exists(move.To));
        }
        check("data places: retry reads the original location", DataHome.TryLoad(out _) && DataHome.Root == places.Root);
        var good = DataHome.Places;
        foreach (string text in new[] { "{ not json", "null", "{}", "{\"root\":\"relative\"}", "{\"parts\":{\"agenda\":\"relative\"}}",
            "{\"leftover\":{\"folder\":\"D:\\\\Old\",\"files\":[null]}}" })
        {
            File.WriteAllText(DataHome.PlacePath, text);
            check("data places: invalid data cannot silently select defaults " + text, !DataHome.TryLoad(out var error)
                && error is InvalidDataException && DataHome.Places == good && File.ReadAllText(DataHome.PlacePath) == text);
        }
        File.WriteAllText(DataHome.PlacePath, "{\"root\":\"D:\\\\Data\",\"parts\":{\"future\":\"D:\\\\X\"}}");
        check("data places: unknown parts do not affect a valid location", DataHome.Load().Parts.Count == 0 && DataHome.Root == @"D:\Data");
        File.Delete(DataHome.PlacePath);
        Directory.CreateDirectory(DataHome.PlacePath);
        check("data places: an inaccessible path is not a missing file", !DataHome.TryLoad(out var denied) && denied is UnauthorizedAccessException);
        Directory.Delete(DataHome.PlacePath);
        check("data places: a default folder needs no location file", DataHome.Load() == DataPlaces.Defaults);
    }

    private static void Target(string folder, Action<string, bool> check)
    {
        Directory.CreateDirectory(folder);
        string chosen = Path.Combine(folder, "Data");
        check("data target: the folder chosen is used as it is", DataHome.FullPath(chosen) == chosen);
        check("data target: quotes, spaces and a trailing separator are dropped", DataHome.FullPath("  \"" + chosen + "\\\" ") == chosen);
        check("data target: a relative path or no path is refused", DataHome.FullPath(@"Data\BrimDeck") is null && DataHome.FullPath(@"\Data") is null && DataHome.FullPath("  ") is null);
        check("data target: a drive root keeps its separator", DataHome.FullPath(@"D:\") == @"D:\");
        check("data target: a folder not there yet can hold the data", DataHome.CanHoldData(Path.Combine(folder, "new", "deeper")));
        string empty = Path.Combine(folder, "empty");
        Directory.CreateDirectory(empty);
        check("data target: an empty folder can hold the data", DataHome.CanHoldData(empty));
        string home = Path.Combine(folder, "home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, DataHome.PlaceFile), "{}");
        File.WriteAllText(Path.Combine(home, "notice-banners.json"), "{}");
        check("data target: the default folder with only what stays there can hold the data", DataHome.CanHoldData(home));
        string data = Path.Combine(folder, "data");
        Directory.CreateDirectory(Path.Combine(data, "shelf"));
        File.WriteAllText(Path.Combine(data, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(data, "my notes.txt"), "mine");
        check("data target: a folder with BrimDeck's settings can hold the data", DataHome.CanHoldData(data));
        string mine = Path.Combine(folder, "mine");
        Directory.CreateDirectory(Path.Combine(mine, "backups"));
        File.WriteAllText(Path.Combine(mine, "my notes.txt"), "mine");
        check("data target: a folder of the user's own files cannot hold the data", !DataHome.CanHoldData(mine));
    }

    private static void CopyAndDelete(string folder, Action<string, bool> check)
    {
        string from = Path.Combine(folder, "from"), to = Path.Combine(folder, "to", "BrimDeck");
        Directory.CreateDirectory(Path.Combine(from, "shelf"));
        Directory.CreateDirectory(Path.Combine(from, "agenda", "events"));
        Directory.CreateDirectory(Path.Combine(from, "agenda", "empty"));
        File.WriteAllText(Path.Combine(from, "settings.json"), "{\"a\":1}");
        File.WriteAllBytes(Path.Combine(from, "shelf.dat"), new byte[5000]);
        File.WriteAllText(Path.Combine(from, "shelf", "x.html"), "<b>x</b>");
        File.WriteAllText(Path.Combine(from, "agenda", "events", "e.ics"), "BEGIN:VCALENDAR");
        string hidden = Path.Combine(from, "agenda", ".brimdeck");
        File.WriteAllText(hidden, "index");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        File.WriteAllText(Path.Combine(from, DataHome.PlaceFile), "{}");
        File.WriteAllText(Path.Combine(from, "notice-banners.json"), "{}");

        var entries = DataMove.Entries(from, null, DataHome.StaysHome);
        check("data copy: what stays home is not moved", !entries.Contains(DataHome.PlaceFile) && !entries.Contains("notice-banners.json") && entries.Count == 4);
        var (files, folders) = DataMove.List(from, entries);
        check("data copy: every file is listed, hidden ones too", files.Count == 5 && files.Any(f => f.Relative == Path.Combine("agenda", ".brimdeck")));
        check("data copy: empty folders are listed", folders.Contains(Path.Combine("agenda", "empty")));
        int shown = 0; long bytes = 0;
        new DataMove.Copy(from, to).Run(files, folders, (done, sum) => { shown = done; bytes = sum; }, CancellationToken.None);
        check("data copy: progress reaches every file and byte", shown == 5 && bytes == files.Sum(f => f.Length));
        DataMove.Verify(to, files);
        check("data copy: the copy is whole", File.ReadAllText(Path.Combine(to, "settings.json")) == "{\"a\":1}" && Directory.Exists(Path.Combine(to, "agenda", "empty")));
        File.WriteAllText(Path.Combine(to, "shelf", "x.html"), "changed!!");
        bool caught = false;
        try { DataMove.Verify(to, files); } catch (DataMoveException ex) { caught = ex.Reason == DataMove.Mismatch && ex.FilePath == Path.Combine("shelf", "x.html"); }
        check("data copy: a copy of another size is found", caught);

        var left = DataMove.Delete(from, entries);
        check("data delete: everything moved is gone", left.Count == 0 && !Directory.Exists(Path.Combine(from, "agenda")) && !File.Exists(Path.Combine(from, "shelf.dat")));
        check("data delete: what stays home is kept", File.Exists(Path.Combine(from, DataHome.PlaceFile)) && File.Exists(Path.Combine(from, "notice-banners.json")));

        var partEntries = DataMove.Entries(to, DataHome.Names(DataPart.Shelf), DataHome.StaysHome);
        check("data copy: a part moves only its own names", partEntries.SequenceEqual(["shelf.dat", "shelf"]));
    }

    private static void Undo(string folder, Action<string, bool> check)
    {
        string from = Path.Combine(folder, "from"), to = Path.Combine(folder, "to");
        Directory.CreateDirectory(Path.Combine(from, "a"));
        File.WriteAllText(Path.Combine(from, "a", "1.txt"), "1");
        File.WriteAllText(Path.Combine(from, "b.txt"), "2");
        Directory.CreateDirectory(to);
        File.WriteAllText(Path.Combine(to, "b.txt"), "already there");
        File.WriteAllText(Path.Combine(to, "theirs.txt"), "not ours");
        var (files, folders) = DataMove.List(from, ["a", "b.txt"]);
        var copy = new DataMove.Copy(from, to);
        string reason = "";
        try { copy.Run(files, folders, null, CancellationToken.None); } catch (DataMoveException ex) { reason = ex.Reason; }
        check("data undo: a file already there stops the copy", reason == DataMove.Exists);
        int left = copy.Undo();
        check("data undo: what the copy made is gone", left == 0 && !Directory.Exists(Path.Combine(to, "a")));
        check("data undo: what was there before stays", File.ReadAllText(Path.Combine(to, "b.txt")) == "already there" && File.Exists(Path.Combine(to, "theirs.txt")));

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        string fresh = Path.Combine(folder, "fresh", "BrimDeck");
        var cancelled = new DataMove.Copy(from, fresh);
        reason = "";
        try { cancelled.Run(files, folders, null, stop.Token); } catch (DataMoveException ex) { reason = ex.Reason; }
        cancelled.Undo();
        check("data undo: a cancel takes back the folders it made", reason == DataMove.Cancelled && !Directory.Exists(fresh) && !Directory.Exists(Path.GetDirectoryName(fresh)));
    }

    private static void Leftovers(string folder, Action<string, bool> check)
    {
        string from = Path.Combine(folder, "from");
        Directory.CreateDirectory(Path.Combine(from, "shelf"));
        string locked = Path.Combine(from, "shelf", "held.dat");
        File.WriteAllText(locked, "held");
        File.WriteAllText(Path.Combine(from, "shelf", "free.dat"), "free");
        List<DataLeftoverFile> left;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            left = DataMove.Delete(from, ["shelf"]);
        check("data leftover: a file in use stays and says why", left is [{ Reason: DataMove.InUse }] && left[0].Path == Path.Combine("shelf", "held.dat"));
        check("data leftover: the other files go", !File.Exists(Path.Combine(from, "shelf", "free.dat")));
        var again = DataMove.DeleteAgain(new DataLeftover(from, left));
        check("data leftover: deleted once free, with its folder", again.Count == 0 && !Directory.Exists(Path.Combine(from, "shelf")));
        check("data leftover: a file already gone counts as deleted", DataMove.DeleteAgain(new DataLeftover(from, left)).Count == 0);
    }

    private static void Overlaps(Action<string, bool> check)
    {
        check("data paths: inside", DataHome.Within(@"D:\Data\BrimDeck\sub", @"D:\Data\BrimDeck") && DataHome.Within(@"d:\data\brimdeck", @"D:\Data\BrimDeck\"));
        check("data paths: a name that only starts the same is not inside", !DataHome.Within(@"D:\Data\BrimDeck2", @"D:\Data\BrimDeck"));
        check("data paths: same ignores case and the last separator", DataHome.Same(@"D:\Data\BrimDeck\", @"d:\data\brimdeck"));
    }

    private static void Reasons(Action<string, bool> check)
    {
        check("data reasons: denied", DataMove.Reason(new UnauthorizedAccessException()) == DataMove.Denied);
        check("data reasons: missing", DataMove.Reason(new DirectoryNotFoundException()) == DataMove.Missing);
        check("data reasons: in use", DataMove.Reason(new IOException("", unchecked((int)0x80070020))) == DataMove.InUse);
        check("data reasons: disk full", DataMove.Reason(new IOException("", unchecked((int)0x80070070))) == DataMove.DiskFull);
        check("data reasons: anything else", DataMove.Reason(new IOException("", unchecked((int)0x80070057))) == DataMove.Other);
    }

    private static void AgendaWaits(string folder, Action<string, bool> check)
    {
        var missing = Path.Combine(folder, "not plugged in");
        var read = new AgendaFolder(missing, mustExist: true).Open(DateTime.Now, TimeZoneInfo.Local, DateTime.UtcNow);
        check("data agenda: a chosen folder that is missing is not made", read.State == AgendaReadState.Unavailable && !Directory.Exists(missing));
        Directory.CreateDirectory(missing);
        read = new AgendaFolder(missing, mustExist: true).Open(DateTime.Now, TimeZoneInfo.Local, DateTime.UtcNow);
        check("data agenda: read once the folder is there", read.State != AgendaReadState.Unavailable && Directory.Exists(Path.Combine(missing, AgendaFolder.FolderName)));
    }

    private sealed class View : IDataMoveView
    {
        public readonly List<DataMoveStep> Steps = [];
        public bool Stopped;
        public void Step(DataMoveStep step) => Steps.Add(step);
        public void Total(int files, long bytes) { }
        public void Progress(int done, long bytes) { }
        public void NoCancel() => Stopped = true;
    }

    private static DataMoveResult Move(string kind, DataPart? part, string from, string to, string mode = "move", long free = long.MaxValue, bool keep = false, CancellationToken stop = default)
        => DataMoveJob.Run(new DataMoveRequest { Kind = kind, Part = part, From = from, To = to, Mode = mode, KeepOld = keep }, new View(), _ => free, _ => true, stop);

    private static void Jobs(string folder, Action<string, bool> check)
    {
        string home = Path.Combine(folder, "home");
        DataHome.UseDefault(home);
        Directory.CreateDirectory(Path.Combine(home, "shelf"));
        Directory.CreateDirectory(Path.Combine(home, "agenda", "events"));
        File.WriteAllText(Path.Combine(home, "settings.json"), "{\"home\":1}");
        File.WriteAllBytes(Path.Combine(home, "shelf.dat"), new byte[3000]);
        File.WriteAllText(Path.Combine(home, "shelf", "a.html"), "a");
        File.WriteAllText(Path.Combine(home, "agenda", "events", "x.ics"), "x");
        File.WriteAllText(Path.Combine(home, "notice-banners.json"), "{}");
        bool Only(string at, params string[] names) => Directory.EnumerateFileSystemEntries(at).Select(Path.GetFileName).OrderBy(n => n).SequenceEqual(names.OrderBy(n => n));

        // Not enough room: nothing changes, nothing is made.
        string d = Path.Combine(folder, "d", "BrimDeck");
        var full = Move("root", null, home, d, free: 1000);
        check("data job: no room stops the move before copying", !full.Ok && full.Reason == DataMove.DiskFull && full.Needed > 0 && !Directory.Exists(d) && DataHome.Load().Root is null);

        // Cancelled before it starts copying: taken back.
        using (var stop = new CancellationTokenSource())
        {
            stop.Cancel();
            var cancelled = Move("root", null, home, d, stop: stop.Token);
            check("data job: a cancel leaves the data where it was", cancelled.Cancelled && !Directory.Exists(d) && File.Exists(Path.Combine(home, "settings.json")) && DataHome.Load().Root is null);
        }

        // The data folder moves; the default folder keeps only what stays home.
        var moved = Move("root", null, home, d);
        DataHome.Load();
        check("data job: the data folder moves", moved.Ok && DataHome.Root == d && File.ReadAllText(Path.Combine(d, "settings.json")) == "{\"home\":1}"
            && File.Exists(Path.Combine(d, "agenda", "events", "x.ics")) && File.Exists(Path.Combine(d, "shelf", "a.html")));
        check("data job: the default folder keeps where the data is and the banner ledger", Only(home, DataHome.PlaceFile, "notice-banners.json"));

        // A part goes to a folder of its own, and back.
        string s = Path.Combine(folder, "s", "BrimDeck");
        var shelf = Move("part", DataPart.Shelf, d, s);
        DataHome.Load();
        check("data job: a part moves to a folder of its own", shelf.Ok && DataHome.Folder(DataPart.Shelf) == s && Only(s, "shelf", "shelf.dat")
            && !File.Exists(Path.Combine(d, "shelf.dat")) && File.Exists(Path.Combine(d, "settings.json")));
        var back = Move("part", DataPart.Shelf, s, d);
        DataHome.Load();
        check("data job: a part follows the data folder again", back.Ok && !DataHome.KeptApart(DataPart.Shelf) && File.Exists(Path.Combine(d, "shelf.dat")) && !Directory.Exists(s));

        // A file of the same name in the new place: the copy is taken back, the file there is left alone.
        string e = Path.Combine(folder, "e", "BrimDeck");
        Directory.CreateDirectory(e);
        File.WriteAllText(Path.Combine(e, "settings.json"), "{\"e\":1}");
        var clash = Move("root", null, d, e);
        check("data job: a clash fails and is taken back", !clash.Ok && clash.Reason == DataMove.Exists && Only(e, "settings.json") && File.ReadAllText(Path.Combine(e, "settings.json")) == "{\"e\":1}"
            && DataHome.Load().Root == d && File.Exists(Path.Combine(d, "shelf.dat")));

        // Replacing: the data there is put aside beside the folder, and the current data moves in.
        var replaced = Move("root", null, d, e, mode: "replace");
        DataHome.Load();
        string aside = Directory.EnumerateDirectories(Path.GetDirectoryName(e)!, "BrimDeck.replaced-*").SingleOrDefault() ?? "";
        check("data job: replacing keeps the data that was there aside", replaced.Ok && DataHome.Root == e && File.ReadAllText(Path.Combine(e, "settings.json")) == "{\"home\":1}"
            && aside.Length > 0 && File.ReadAllText(Path.Combine(aside, "settings.json")) == "{\"e\":1}" && !Directory.Exists(d));

        // Files in use when the old place is cleared stay, and are remembered.
        string g = Path.Combine(folder, "g", "BrimDeck");
        DataMoveResult held;
        using (new FileStream(Path.Combine(e, "shelf.dat"), FileMode.Open, FileAccess.Read, FileShare.Read))
            held = Move("root", null, e, g);
        var places = DataHome.Load();
        check("data job: a file that cannot be deleted is remembered", held.Ok && DataHome.Root == g && places.Leftover is { Files: [{ Path: "shelf.dat", Reason: DataMove.InUse }] } left && DataHome.Same(left.Folder, e));
        check("data job: the copy of a held file is whole", new FileInfo(Path.Combine(g, "shelf.dat")).Length == 3000);
        var after = DataMove.DeleteAgain(places.Leftover!);
        DataHome.Save(DataHome.Places with { Leftover = after.Count > 0 ? places.Leftover! with { Files = after } : null });
        check("data job: deleted again once free", after.Count == 0 && DataHome.Load().Leftover is null && !File.Exists(Path.Combine(e, "shelf.dat")));

        // Using the data already somewhere else: nothing is copied or deleted.
        string f = Path.Combine(folder, "f", "BrimDeck");
        Directory.CreateDirectory(f);
        File.WriteAllText(Path.Combine(f, "settings.json"), "{\"f\":1}");
        var used = Move("root", null, g, f, mode: "use");
        check("data job: using the data there switches only", used.Ok && DataHome.Load().Root == f && File.Exists(Path.Combine(g, "settings.json")) && Only(f, "settings.json"));

        check("data job: a stale request cannot move files from an inactive folder",
            Move("root", null, g, home).Reason == "location-changed" && DataHome.Load().Root == f && File.Exists(Path.Combine(g, "settings.json")));
        check("data job: switch back to the previous folder", Move("root", null, f, g, mode: "use").Ok);
        // Back to the default folder, keeping the old files this time.
        var home2 = Move("root", null, g, home, keep: true);
        check("data job: back to the default folder", home2.Ok && DataHome.Load().Root is null && !File.Exists(DataHome.PlacePath)
            && File.ReadAllText(Path.Combine(home, "settings.json")) == "{\"home\":1}" && File.Exists(Path.Combine(home, "notice-banners.json")));
        check("data job: kept files stay in the old place", File.Exists(Path.Combine(g, "settings.json")));
    }
}
