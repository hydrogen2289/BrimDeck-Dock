using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace BrimDeck.Core.Agenda;

// One file of the folder as read. Path is relative to the folder with '/' ("events/<name>.ics"). Item null and Bad false: the file
// holds nothing to show (a blank note). Bad: it cannot be read as one item; it is left as it is.
public sealed record AgendaFileEntry(string Path, AgendaFileItem? Item, bool Bad = false);

// What the folder held at the start. KeptAs: the name agenda.json was given when it could not be read (migration only).
// Retry: some files could not be read for now (in use); a later Scan reads them. IndexStale: files were read afresh, so the index
// is worth writing again.
public sealed record AgendaFolderRead(AgendaReadState State, IReadOnlyList<AgendaFileEntry> Entries, DateTime? RemindedTo, JsonObject? Extra,
    string? KeptAs, bool Retry, bool IndexStale, long Seq);

// What changed since the last look: files new or changed, and files gone. Missing: the folder itself is gone.
public sealed record AgendaFolderScan(IReadOnlyList<AgendaFileEntry> Changed, IReadOnlyList<string> Removed, bool Retry, bool Missing, long Seq);

// A write: Item written to Path, or the file at Path removed when Item is null.
public sealed record AgendaFileOp(string Path, AgendaFileItem? Item);

// What a write did: the writes that failed (to try again) and whether the state file could not be written.
public sealed record AgendaFolderWrite(IReadOnlyList<AgendaFileOp> Failed, bool StateFailed, long Seq);

// The planner's folder (dev-docs/planner-storage.md): "agenda" beside settings.json, one sub-folder a calendar ("events",
// "todos", "notes" for what BrimDeck makes; any other one a sync tool brings), one .ics file an item, in the vdir layout so a
// sync tool can keep it in step with a calendar server. ".brimdeck" (ignored by such tools) keeps the index (each file's size,
// time and item, so a start reads only the files that changed) and the state that belongs to no item (remindedTo).
//
// Every file is written through a temporary one beside it and moved over, and a file is changed only under its own name. The
// time and size of each file as last read or written (stamps) tell a change made by someone else from one's own. All calls run
// one at a time (a lock); they run off the UI thread. A Seq is given to each call, in order, so the caller can tell a scan taken
// before a write from one taken after it.
// mustExist: the folder holding "agenda" is one the user chose (About › 数据存储); while it is missing (a drive not plugged in)
// nothing is read or made, so no empty planner starts in its place, and the caller tries again later.
public sealed class AgendaFolder(string dataFolder, bool mustExist = false)
{
    public const string FolderName = "agenda", Events = "events", Todos = "todos", Notes = "notes", Meta = ".brimdeck";
    private const string IndexName = "index.json", StateName = "state.json";
    // 2: a note's pictures (Key, type, size) are kept with it. 3: an event's full rule and its changed times. 4: a picture's line and width.
    // 5: a picture's place in its line.
    private const int IndexFormat = 5;
    public string DataFolder { get; } = dataFolder;
    public string RootPath => Path.Combine(DataFolder, FolderName);
    private string MetaPath => Path.Combine(RootPath, Meta);

    private readonly object _gate = new();
    private readonly Dictionary<string, (long Length, long Ticks)> _stamps = new(StringComparer.OrdinalIgnoreCase);
    private long _seq;

    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly JsonSerializerOptions Written = new() { WriteIndented = false, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    // The file name (without ".ics") BrimDeck gives an item: its Id when that is a plain name, else a hash of it.
    public static string SafeName(string id)
    {
        bool plain = id.Length is > 0 and <= 80 && id[0] != '.' && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
        return plain ? id : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..32].ToLowerInvariant();
    }

    public string FullPath(string path) => Path.Combine(RootPath, path.Replace('/', Path.DirectorySeparatorChar));

    // ---- Opening ----

    // Reads everything at the start. Without the folder, agenda.json (an earlier version's file) is moved into it first: written in
    // "agenda.migrating", which then becomes "agenda", and agenda.json is renamed "agenda.migrated-<time>.json" and kept.
    public AgendaFolderRead Open(DateTime now, TimeZoneInfo zone, DateTime utcNow)
    {
        lock (_gate)
        {
            long seq = ++_seq;
            string? keptAs = null;
            try
            {
                if (mustExist && !Directory.Exists(DataFolder)) return new(AgendaReadState.Unavailable, [], null, null, null, false, false, seq);
                if (!Directory.Exists(RootPath))
                {
                    var legacy = new AgendaStore(DataFolder).Read(now);
                    if (!legacy.Writable) return new(legacy.State, [], null, null, null, false, false, seq);
                    keptAs = legacy.KeptAs;
                    Migrate(legacy.Data, zone, utcNow, legacy.State == AgendaReadState.Loaded, now);
                }
                Ensure();
                var (remindedTo, extra) = ReadState();
                var index = ReadIndex(zone);
                var entries = new List<AgendaFileEntry>();
                bool retry = false, stale = false;
                _stamps.Clear();
                foreach (var (path, info) in Files())
                {
                    var stamp = (info.Length, info.LastWriteTimeUtc.Ticks);
                    if (index.TryGetValue(path, out var cached) && cached.Stamp == stamp) { _stamps[path] = stamp; entries.Add(cached.Entry); continue; }
                    stale = true;
                    if (ReadFile(path, info, zone) is { } entry) entries.Add(entry); else retry = true;
                }
                if (index.Count != entries.Count) stale = true;
                return new(keptAs is null ? AgendaReadState.Loaded : AgendaReadState.Recovered, entries, remindedTo, extra, keptAs, retry, stale, seq);
            }
            catch (UnauthorizedAccessException) { return new(AgendaReadState.Denied, [], null, null, keptAs, false, false, seq); }
            catch (Exception ex) when (ex is IOException or System.Security.SecurityException) { return new(AgendaReadState.Unavailable, [], null, null, keptAs, false, false, seq); }
        }
    }

    private void Migrate(AgendaData data, TimeZoneInfo zone, DateTime utcNow, bool hadFile, DateTime now)
    {
        var temporary = RootPath + ".migrating";
        if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
        Directory.CreateDirectory(temporary);
        long order = 0;
        void Put(string folder, string name, AgendaFileItem item)
        {
            var directory = Path.Combine(temporary, folder);
            Directory.CreateDirectory(directory);
            WriteAtomic(Path.Combine(directory, name + ".ics"), AgendaIcsItems.Write(item, null, zone, utcNow));
        }
        foreach (var item in data.Events) Put(Events, SafeName(item.Id), AgendaFileItem.Of(item, ++order));
        foreach (var item in data.Todos) Put(Todos, SafeName(item.Id), AgendaFileItem.Of(item, ++order));
        foreach (var (day, text) in data.Notes.OrderBy(pair => pair.Key))
            if (!string.IsNullOrWhiteSpace(text)) Put(Notes, Guid.NewGuid().ToString("N"), AgendaFileItem.Of(day, text));
        Directory.CreateDirectory(Path.Combine(temporary, Meta));
        WriteAtomic(Path.Combine(temporary, Meta, StateName), StateText(data.RemindedTo, data.Extra));
        Directory.Move(temporary, RootPath);
        if (!hadFile) return;
        var legacy = Path.Combine(DataFolder, AgendaStore.FileName);
        var stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var name = $"agenda.migrated-{stamp}.json";
        for (int i = 2; File.Exists(Path.Combine(DataFolder, name)); i++) name = $"agenda.migrated-{stamp}-{i}.json";
        try { File.Move(legacy, Path.Combine(DataFolder, name)); }
        catch (IOException) { }
    }

    // The three calendars of BrimDeck's own, each with the name a calendar application shows (vdir's "displayname").
    private void Ensure()
    {
        Directory.CreateDirectory(MetaPath);
        foreach (var (folder, shown) in new[] { (Events, Loc.T("日程", "Events")), (Todos, Loc.T("待办", "To-dos")), (Notes, Loc.T("便签", "Notes")) })
        {
            var directory = Path.Combine(RootPath, folder);
            Directory.CreateDirectory(directory);
            var name = Path.Combine(directory, "displayname");
            if (!File.Exists(name)) WriteAtomic(name, shown);
        }
    }

    // Every .ics file of every calendar; folders starting with "." are not calendars.
    private IEnumerable<(string Path, FileInfo Info)> Files()
    {
        var root = new DirectoryInfo(RootPath);
        var options = new EnumerationOptions { MatchType = MatchType.Simple, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        foreach (var directory in root.EnumerateDirectories("*", options))
        {
            if (directory.Name.StartsWith('.')) continue;
            foreach (var file in directory.EnumerateFiles("*", options))
                if (string.Equals(file.Extension, ".ics", StringComparison.OrdinalIgnoreCase)) yield return (directory.Name + "/" + file.Name, file);
        }
    }

    // The file's item, with its stamp kept; null (and no stamp) when it cannot be read for now.
    private AgendaFileEntry? ReadFile(string path, FileInfo info, TimeZoneInfo zone)
    {
        var stamp = (info.Length, info.LastWriteTimeUtc.Ticks);
        byte[] bytes;
        try
        {
            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        _stamps[path] = stamp;
        try { return new(path, AgendaIcsItems.Read(bytes, zone, Path.GetFileNameWithoutExtension(info.Name))); }
        catch (Exception ex) when (ex is FormatException or ArgumentException or DecoderFallbackException) { return new(path, null, Bad: true); }
    }

    // ---- Looking for changes ----

    public AgendaFolderScan Scan(TimeZoneInfo zone)
    {
        lock (_gate)
        {
            long seq = ++_seq;
            if (!Directory.Exists(RootPath)) { _stamps.Clear(); return new([], [], false, true, seq); }
            var changed = new List<AgendaFileEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool retry = false;
            try
            {
                foreach (var (path, info) in Files())
                {
                    seen.Add(path);
                    if (_stamps.TryGetValue(path, out var stamp) && stamp == (info.Length, info.LastWriteTimeUtc.Ticks)) continue;
                    if (ReadFile(path, info, zone) is { } entry) changed.Add(entry); else retry = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return new([], [], true, false, seq); }
            var removed = _stamps.Keys.Where(path => !seen.Contains(path)).ToList();
            foreach (var path in removed) _stamps.Remove(path);
            return new(changed, removed, retry, false, seq);
        }
    }

    // ---- Writing ----

    // Writes and removes the files of ops, and the state when state is given. A write that fails is left out and returned.
    public AgendaFolderWrite Apply(IReadOnlyList<AgendaFileOp> ops, (DateTime? RemindedTo, JsonObject? Extra)? state, TimeZoneInfo zone, DateTime utcNow)
    {
        lock (_gate)
        {
            long seq = ++_seq;
            var failed = new List<AgendaFileOp>();
            bool stateFailed = false;
            try { Ensure(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ops, state is not null, seq); }
            // The pictures of the files a note is gathered from, read before any of them is removed.
            var carried = new Dictionary<AgendaFileOp, Dictionary<string, byte[]>>();
            foreach (var op in ops)
            {
                if (op.Item?.From is not { Count: > 0 } from) continue;
                var bytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                foreach (var path in from)
                {
                    try
                    {
                        var full = FullPath(path);
                        if (File.Exists(full)) foreach (var (key, picture) in AgendaIcsItems.PictureBytes(File.ReadAllBytes(full))) bytes.TryAdd(key, picture);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                carried[op] = bytes;
            }
            foreach (var op in ops)
            {
                var full = FullPath(op.Path);
                try
                {
                    if (op.Item is null)
                    {
                        if (File.Exists(full)) File.Delete(full);
                        _stamps.Remove(op.Path);
                        continue;
                    }
                    byte[]? original = File.Exists(full) ? File.ReadAllBytes(full) : null;
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    WriteAtomic(full, AgendaIcsItems.Write(op.Item, original, zone, utcNow, carried.GetValueOrDefault(op)));
                    var info = new FileInfo(full);
                    _stamps[op.Path] = (info.Length, info.LastWriteTimeUtc.Ticks);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed.Add(op); }
            }
            if (state is { } kept)
            {
                try { WriteAtomic(Path.Combine(MetaPath, StateName), StateText(kept.RemindedTo, kept.Extra)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { stateFailed = true; }
            }
            return new(failed, stateFailed, seq);
        }
    }

    private static void WriteAtomic(string path, string text)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var bytes = Utf8.GetBytes(text);
            stream.Write(bytes);
            stream.Flush(true);
        }
        File.Move(temporary, path, true);
    }

    // ---- State ----

    private static string StateText(DateTime? remindedTo, JsonObject? extra)
    {
        var root = extra?.DeepClone().AsObject() ?? [];
        root["format"] = 1;
        if (remindedTo is { } reminded) root["remindedTo"] = AgendaTime.Text(AgendaTime.Second(reminded)); else root.Remove("remindedTo");
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) });
    }

    private (DateTime? RemindedTo, JsonObject? Extra) ReadState()
    {
        var path = Path.Combine(MetaPath, StateName);
        if (!File.Exists(path)) return (null, null);
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) return (null, null);
            var reminded = root["remindedTo"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) ? AgendaTime.Parse(text) : null;
            var extra = new JsonObject(root.Where(pair => pair.Key is not ("format" or "remindedTo")).Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
            return (reminded, extra.Count == 0 ? null : extra);
        }
        catch (JsonException) { return (null, null); }
    }

    // ---- Index ----

    // Writes the index: each entry with the stamp of its file. A file without a stamp (not read yet) is left out. The index is
    // only a help for the next start, so a failure is ignored.
    public void WriteIndex(IReadOnlyList<AgendaFileEntry> entries, TimeZoneInfo zone)
    {
        lock (_gate)
        {
            var files = new JsonArray();
            foreach (var entry in entries)
            {
                if (!_stamps.TryGetValue(entry.Path, out var stamp)) continue;
                var node = new JsonObject { ["path"] = entry.Path, ["length"] = stamp.Length, ["time"] = stamp.Ticks };
                if (entry.Bad) node["bad"] = true;
                if (entry.Item is { } item)
                {
                    if (item.Order is { } order) node["order"] = order;
                    switch (item.Kind)
                    {
                        case AgendaFileKind.Event: node["event"] = AgendaStore.Node(item.Event!); break;
                        case AgendaFileKind.Todo: node["todo"] = AgendaStore.Node(item.Todo!); break;
                        default:
                            node["day"] = AgendaTime.Text(item.Day); node["note"] = item.Note;
                            if (item.Pictures.Count > 0)
                                node["pictures"] = new JsonArray([.. item.Pictures.Select(each => (JsonNode)new JsonObject
                                {
                                    ["key"] = each.Key, ["type"] = each.Type, ["length"] = each.Length, ["line"] = each.Line, ["width"] = each.Width,
                                    ["column"] = each.Column
                                })]);
                            break;
                    }
                }
                files.Add(node);
            }
            var root = new JsonObject { ["format"] = IndexFormat, ["zone"] = zone.Id, ["language"] = Loc.Language, ["files"] = files };
            try
            {
                Directory.CreateDirectory(MetaPath);
                WriteAtomic(Path.Combine(MetaPath, IndexName), root.ToJsonString(Written));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // The index as kept, or nothing when it is missing, cannot be read, or was written for another zone or language (times and
    // the words for an untitled item would differ).
    private Dictionary<string, ((long Length, long Ticks) Stamp, AgendaFileEntry Entry)> ReadIndex(TimeZoneInfo zone)
    {
        var read = new Dictionary<string, ((long, long), AgendaFileEntry)>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(MetaPath, IndexName);
        try
        {
            if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) return read;
            if (Int(root["format"]) != IndexFormat || Str(root["zone"]) != zone.Id || Str(root["language"]) != Loc.Language) return read;
            foreach (var each in root["files"] as JsonArray ?? [])
            {
                if (each is not JsonObject node || Str(node["path"]) is not { } file || Long(node["length"]) is not { } length || Long(node["time"]) is not { } ticks) continue;
                long? order = Long(node["order"]);
                AgendaFileItem? item = null;
                if (node["event"] is JsonObject ev && AgendaStore.Event(ev) is { } readEvent) item = AgendaFileItem.Of(readEvent, order);
                else if (node["todo"] is JsonObject todo && AgendaStore.Todo(todo) is { } readTodo) item = AgendaFileItem.Of(readTodo, order);
                else if (AgendaTime.ParseDay(Str(node["day"])) is { } day && Str(node["note"]) is { } note)
                    item = AgendaFileItem.Of(day, note) with { Pictures = IndexPictures(node["pictures"]) };
                bool bad = node["bad"] is System.Text.Json.Nodes.JsonValue flag && flag.TryGetValue<bool>(out var isBad) && isBad;
                read[file] = ((length, ticks), new AgendaFileEntry(file, item, bad));
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException) { read.Clear(); }
        return read;
    }

    private static List<AgendaPicture> IndexPictures(JsonNode? node)
    {
        var pictures = new List<AgendaPicture>();
        foreach (var each in node as JsonArray ?? [])
            if (each is JsonObject picture && Str(picture["key"]) is { } key && Str(picture["type"]) is { } type && Int(picture["length"]) is { } length)
                pictures.Add(new AgendaPicture(key, type, length, Int(picture["line"]),
                    picture["width"] is System.Text.Json.Nodes.JsonValue width && width.TryGetValue<double>(out var part) && part > 0 && part <= 1 ? part : null,
                    Int(picture["line"]) is null ? null : Int(picture["column"])));
        return pictures;
    }

    // The bytes of the pictures in the files of paths, by Key (AgendaCenter reads a note's pictures with it to show them).
    public Dictionary<string, byte[]> ReadPictures(IEnumerable<string> paths)
    {
        var found = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            try
            {
                var full = FullPath(path);
                if (!File.Exists(full)) continue;
                using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                foreach (var (key, picture) in AgendaIcsItems.PictureBytes(bytes)) found.TryAdd(key, picture);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return found;
    }

    private static string? Str(JsonNode? node) => node is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static long? Long(JsonNode? node) => node is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<long>(out var number) ? number : null;
    private static int? Int(JsonNode? node) => node is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}
