using System.Globalization;

namespace BrimDeck.Core;

// What the settings ask a data move to do (About › 数据存储). Kind: "root" moves the data folder, "part" one part of it.
// Mode: "move" copies the data over, "use" switches to the data already in the new place and leaves the current data where it
// is, "replace" first renames the data in the new place aside (<name>.replaced-<date>) and then moves the current data there.
public sealed record DataMoveRequest
{
    public int Pid { get; init; }
    public string Kind { get; init; } = "root";
    public DataPart? Part { get; init; }
    public string From { get; init; } = "";
    public string To { get; init; } = "";
    public bool KeepOld { get; init; }
    public string Mode { get; init; } = "move";
    public string Theme { get; init; } = "";
    public string Language { get; init; } = "";
}

// What a move came to, read by BrimDeck when it opens again. Reason: a DataMove code, or "busy" when BrimDeck did not close.
public sealed record DataMoveResult
{
    public bool Ok { get; init; }
    public bool Cancelled { get; init; }
    public string Reason { get; init; } = "";
    public string File { get; init; } = "";
    public string Detail { get; init; } = "";
    public long Needed { get; init; }
    public int Copied { get; init; }
    public int UndoLeft { get; init; }
    public string Kind { get; init; } = "root";
    public DataPart? Part { get; init; }
    public string From { get; init; } = "";
    public string To { get; init; } = "";
    public string Mode { get; init; } = "move";
}

public enum DataMoveStep { Closing, Copying, Checking, Switching, Deleting, Opening }

// What a move shows while it runs (DataMoveWindow); called from the move's thread.
public interface IDataMoveView
{
    void Step(DataMoveStep step);
    void Total(int files, long bytes);
    void Progress(int done, long bytes);
    void NoCancel();
}

// The move itself (DataMover runs it with BrimDeck closed): copies, checks every copy, switches to the new place, deletes the old
// files (unless kept). Anything that fails before the switch is taken back, so the data stays usable where it was.
public static class DataMoveJob
{
    public static DataMoveResult Failed(DataMoveRequest request, string reason, string file, string detail = "", long needed = 0, int undoLeft = 0) => new()
    {
        Ok = false, Cancelled = reason == DataMove.Cancelled, Reason = reason, File = file, Detail = detail, Needed = needed, UndoLeft = undoLeft,
        Kind = request.Kind, Part = request.Part, From = request.From, To = request.To, Mode = request.Mode,
    };

    public static DataMoveResult Run(DataMoveRequest request, IDataMoveView window, Func<string, long?> freeFor, Func<int, bool> waitForExit, CancellationToken stop)
    {
        // BrimDeck closes first; nothing is touched before it has.
        window.Step(DataMoveStep.Closing);
        if (!waitForExit(request.Pid)) return Failed(request, "busy", "");

        string from = request.From, to = request.To;
        bool part = request.Kind == "part" && request.Part is not null;
        var names = part ? DataHome.Names(request.Part!.Value) : null;
        if (!DataHome.TryLoad(out var error))
            return Failed(request, DataMove.Reason(error), DataHome.PlacePath, error.Message);
        var places = DataHome.Places;
        if (!DataHome.Same(from, part ? DataHome.Folder(request.Part!.Value) : DataHome.Root))
            return Failed(request, "location-changed", DataHome.PlacePath);

        // Switching to the data already there moves nothing.
        if (request.Mode == "use")
        {
            if (DataHome.FolderError(to) is { } unavailable) return Failed(request, DataMove.Reason(unavailable), to, unavailable.Message);
            try { DataHome.Save(Switched(places, request)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Failed(request, DataMove.Reason(ex), DataHome.PlaceFile, ex.Message); }
            return Done(request, 0);
        }

        if (DataHome.FolderError(from) is { } sourceError)
            return Failed(request, "source-unavailable", from, sourceError.Message);
        window.Step(DataMoveStep.Copying);
        // The data already in the new place is put aside first, and put back if the move fails: a part's names are renamed
        // <name>.replaced-<date> beside it; the data folder's entries go into <folder>.replaced-<date> next to it (never the
        // folder itself: the default one keeps where the data is).
        var renamed = new List<(string From, string To)>();
        string? asideFolder = null;
        void PutBack()
        {
            for (int i = renamed.Count - 1; i >= 0; i--)
                try { if (Directory.Exists(renamed[i].To)) Directory.Move(renamed[i].To, renamed[i].From); else if (File.Exists(renamed[i].To)) File.Move(renamed[i].To, renamed[i].From); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            renamed.Clear();
            if (asideFolder is not null) DataMove.RemoveIfEmpty(asideFolder);
        }
        static string Free(string path)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string aside = path + ".replaced-" + stamp;
            for (int i = 2; File.Exists(aside) || Directory.Exists(aside); i++) aside = path + ".replaced-" + stamp + "-" + i;
            return aside;
        }
        void Move(string path, string aside)
        {
            if (Directory.Exists(path)) Directory.Move(path, aside); else File.Move(path, aside);
            renamed.Add((path, aside));
        }
        if (request.Mode == "replace")
        {
            try
            {
                if (part)
                    foreach (var path in names!.Select(name => Path.Combine(to, name)).Where(path => File.Exists(path) || Directory.Exists(path)))
                        Move(path, Free(path));
                else if (DataMove.Entries(to, null, DataHome.StaysHome) is { Count: > 0 } there)
                {
                    asideFolder = Free(Path.TrimEndingDirectorySeparator(to));
                    Directory.CreateDirectory(asideFolder);
                    foreach (var name in there) Move(Path.Combine(to, name), Path.Combine(asideFolder, name));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                PutBack();
                return Failed(request, DataMove.Reason(ex), Path.GetFileName(to), ex.Message);
            }
        }

        List<string> entries; List<DataFile> files; List<string> folders;
        try
        {
            entries = DataMove.Entries(from, names, DataHome.StaysHome);
            (files, folders) = DataMove.List(from, entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { PutBack(); return Failed(request, DataMove.Reason(ex), "", ex.Message); }
        long total = files.Sum(file => file.Length);
        if (freeFor(to) is { } free && free < total + 16L * 1024 * 1024)
        { PutBack(); return Failed(request, DataMove.DiskFull, "", needed: total + 16L * 1024 * 1024 - free); }
        window.Total(files.Count, total);

        var copy = new DataMove.Copy(from, to);
        long lastShown = 0;
        try
        {
            copy.Run(files, folders, (done, bytes) =>
            {
                long now = Environment.TickCount64;
                if (now - lastShown < 50 && done < files.Count) return;
                lastShown = now; window.Progress(done, bytes);
            }, stop);
            window.Step(DataMoveStep.Checking);
            DataMove.Verify(to, files);
            if (stop.IsCancellationRequested) throw new DataMoveException(DataMove.Cancelled, "");
            window.Step(DataMoveStep.Switching);
            window.NoCancel();
            try { DataHome.Save(Switched(places, request)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new DataMoveException(DataMove.Reason(ex), DataHome.PlaceFile, ex); }
        }
        catch (DataMoveException ex)
        {
            int left = copy.Undo();
            PutBack();
            return Failed(request, ex.Reason, ex.FilePath, ex.InnerException?.Message ?? "", undoLeft: left) with { Copied = files.Count };
        }

        // Switched: the old files go now, unless they are to be kept; what could not be deleted is remembered and shown.
        if (!request.KeepOld)
        {
            window.Step(DataMoveStep.Deleting);
            var left = DataMove.Delete(from, entries);
            // A folder BrimDeck made for itself goes once empty; the default one stays (it keeps where the data is).
            if (!DataHome.Same(from, DataHome.Default) && !DataHome.Same(from, DataHome.Root)) DataMove.RemoveIfEmpty(from);
            if (left.Count > 0)
                try { DataHome.Save(DataHome.Places with { Leftover = new DataLeftover(from, left) }); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        window.Step(DataMoveStep.Opening);
        return Done(request, files.Count);
    }

    private static DataMoveResult Done(DataMoveRequest request, int copied) => new()
    {
        Ok = true, Copied = copied, Kind = request.Kind, Part = request.Part, From = request.From, To = request.To, Mode = request.Mode,
    };

    // Where the data is once the move is done. The default folder, or the data folder for a part, is written as no place of its own.
    private static DataPlaces Switched(DataPlaces places, DataMoveRequest request)
    {
        if (request.Kind == "part" && request.Part is { } part)
            return places.WithPart(part, DataHome.Same(request.To, places.Root ?? DataHome.Default) ? null : request.To);
        return places with { Root = DataHome.Same(request.To, DataHome.Default) ? null : request.To };
    }
}
