using System.Text.Json.Nodes;

namespace BrimDeck.Core.Agenda;

// Which file of the folder (AgendaFolder) holds which item of the planner, and what each file was last read or written as.
// From it come the writes a save needs (Plan: only the items whose record changed, by reference, as AgendaBook replaces a
// record on every change) and the changes the folder brings into the book (Merge). Used on the UI thread only.
//
// A change made here that is not written yet wins over a change to the same item made in the folder meanwhile: the folder's
// change is left out, and the save writes this one (dev-docs/planner-storage.md §9). A scan is also left out for a file with a
// write under way or written after the scan was taken, as the file no longer holds what the scan saw.
//
// Notes: a day may have notes in several files (other devices); the planner shows them as one, in file order, with a blank line
// between, and their pictures one after another. A changed note is written to the first of them, and the others are removed
// (their words and pictures are in it).
public sealed class AgendaLedger
{
    private sealed class Known(string path, object item, long? order)
    {
        public string Path = path;
        public object Item = item;
        public long? Order = order;
    }

    private readonly Dictionary<string, Known> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<DateOnly, List<(string Path, AgendaNote Note)>> _notes = [];
    private readonly Dictionary<string, DateOnly> _noteDays = new(StringComparer.OrdinalIgnoreCase);
    // Files that cannot be read, and files that hold nothing: their names are not given to new items.
    private readonly HashSet<string> _bad = new(StringComparer.OrdinalIgnoreCase), _empty = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _writtenAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AgendaFileOp> _unsaved = new(StringComparer.OrdinalIgnoreCase);
    private long _maxOrder;
    private DateTime? _remindedTo;
    private JsonObject? _extra;
    private bool _stateUnsaved;

    // How many files of the folder cannot be read.
    public int Unreadable => _bad.Count;

    public static string Join(IEnumerable<string> texts) => string.Join("\n\n", texts.Where(text => !string.IsNullOrWhiteSpace(text)));

    // The notes of a day kept in several files, as one: their words, and their pictures; a picture of a later file that an earlier
    // one has already is left out (the same picture kept on two devices), one that a note has twice is kept twice.
    private static AgendaNote Join(IEnumerable<AgendaNote> notes)
    {
        var pictures = new List<AgendaPicture>();
        foreach (var note in notes)
        {
            var earlier = pictures.Select(picture => picture.Key).ToHashSet(StringComparer.Ordinal);
            pictures.AddRange(note.Pictures.Where(picture => !earlier.Contains(picture.Key)));
        }
        return new(Join(notes.Select(note => note.Text)), pictures);
    }

    // What the folder holds, as the planner's data, in the order BrimDeck gave the items (X-BRIMDECK-ORDER; others after them,
    // by file name).
    public AgendaData Load(AgendaFolderRead read)
    {
        Clear();
        _remindedTo = read.RemindedTo;
        _extra = read.Extra;
        var data = new AgendaData { RemindedTo = read.RemindedTo, Extra = read.Extra };
        var ordered = read.Entries.OrderBy(entry => entry.Item?.Order ?? long.MaxValue).ThenBy(entry => entry.Path, StringComparer.Ordinal);
        foreach (var entry in ordered)
        {
            if (entry.Bad) { _bad.Add(entry.Path); continue; }
            if (entry.Item is not { } item) { _empty.Add(entry.Path); continue; }
            if (item.Order is { } order && order > _maxOrder) _maxOrder = order;
            switch (item.Kind)
            {
                case AgendaFileKind.Event when Take(entry.Path, item.Event!.Id, item.Event, item.Order): data.Events.Add(item.Event); break;
                case AgendaFileKind.Todo when Take(entry.Path, item.Todo!.Id, item.Todo, item.Order): data.Todos.Add(item.Todo); break;
                case AgendaFileKind.Note: TakeNote(entry.Path, item); break;
                // The same Id in a second file (one item kept in two calendars): the first is shown, the other is left alone.
                default: _empty.Add(entry.Path); break;
            }
        }
        foreach (var day in _notes.Keys)
        {
            var note = NoteOf(day)!;
            if (!string.IsNullOrWhiteSpace(note.Text)) data.Notes[day] = note.Text;
            if (note.Pictures.Count > 0) data.NotePictures[day] = note.Pictures;
        }
        return data;
    }

    // The folder is gone (removed by hand): every item is written again, under new names.
    public void Forget()
    {
        Clear();
        _stateUnsaved = true;
    }

    private void Clear()
    {
        _items.Clear(); _ids.Clear(); _notes.Clear(); _noteDays.Clear(); _bad.Clear(); _empty.Clear(); _unsaved.Clear();
        _pending.Clear(); _writtenAt.Clear();
    }

    private bool Take(string path, string id, object item, long? order)
    {
        if (_items.ContainsKey(id)) return false;
        _items[id] = new Known(path, item, order);
        _ids[path] = id;
        return true;
    }

    private void TakeNote(string path, AgendaFileItem item)
    {
        if (!_notes.TryGetValue(item.Day, out var list)) _notes[item.Day] = list = [];
        list.Add((path, new AgendaNote(item.Note ?? "", item.Pictures)));
        _noteDays[path] = item.Day;
    }

    private AgendaNote? NoteOf(DateOnly day) => _notes.TryGetValue(day, out var list) && list.Count > 0 ? Join(list.Select(pair => pair.Note)) : null;

    // The files of the day's note, in order (its pictures are read from them to be shown).
    public IReadOnlyList<string> NotePaths(DateOnly day) => _notes.TryGetValue(day, out var list) ? [.. list.Select(pair => pair.Path)] : [];

    private bool Taken(string path) => _ids.ContainsKey(path) || _noteDays.ContainsKey(path) || _bad.Contains(path) || _empty.Contains(path) || _pending.ContainsKey(path);

    private string NewPath(string folder, string name)
    {
        var path = folder + "/" + name + ".ics";
        for (int i = 2; Taken(path); i++) path = folder + "/" + name + "-" + i + ".ics";
        return path;
    }

    // Whether an item belongs to BrimDeck's own calendars ("events", "todos"), or is not written yet; an item another program
    // keeps in a calendar of its own is not (it gives no reminders unless the settings say so, and is not moved to today).
    public bool IsOwn(string id)
        => !_items.TryGetValue(id, out var known) || known.Path.StartsWith(AgendaFolder.Events + "/", StringComparison.OrdinalIgnoreCase)
            || known.Path.StartsWith(AgendaFolder.Todos + "/", StringComparison.OrdinalIgnoreCase);

    // ---- Saving ----

    // The writes that bring the folder to data, and whether the state file is to be written. The ledger counts them as done (the
    // next Plan does not repeat them); Done says how they went.
    public (List<AgendaFileOp> Ops, (DateTime? RemindedTo, JsonObject? Extra)? State) Plan(AgendaData data)
    {
        var ops = new Dictionary<string, AgendaFileOp>(_unsaved, StringComparer.OrdinalIgnoreCase);
        _unsaved.Clear();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Item(string id, object item, AgendaFileKind kind)
        {
            if (!seen.Add(id)) return;
            if (_items.TryGetValue(id, out var known))
            {
                if (ReferenceEquals(known.Item, item)) return;
                if (known.Item.GetType() == item.GetType())
                {
                    known.Item = item;
                    ops[known.Path] = new(known.Path, File(item, known.Order));
                    return;
                }
                // An event that became a to-do or the other way: written anew among BrimDeck's own, the old file removed.
                ops[known.Path] = new(known.Path, null);
                _ids.Remove(known.Path);
                _items.Remove(id);
            }
            var path = NewPath(kind == AgendaFileKind.Event ? AgendaFolder.Events : AgendaFolder.Todos, AgendaFolder.SafeName(id));
            long order = ++_maxOrder;
            _items[id] = new Known(path, item, order);
            _ids[path] = id;
            ops[path] = new(path, File(item, order));
        }
        foreach (var item in data.Events) Item(item.Id, item, AgendaFileKind.Event);
        foreach (var item in data.Todos) Item(item.Id, item, AgendaFileKind.Todo);
        foreach (var (id, known) in _items.Where(pair => !seen.Contains(pair.Key)).ToList())
        {
            ops[known.Path] = new(known.Path, null);
            _ids.Remove(known.Path);
            _items.Remove(id);
        }

        foreach (var day in data.Notes.Keys.Concat(data.NotePictures.Keys).Concat(_notes.Keys).Distinct().ToList())
        {
            var want = data.Note(day);
            if (AgendaNote.Same(want, NoteOf(day))) continue;
            var list = _notes.GetValueOrDefault(day) ?? [];
            var others = list.Skip(want is null ? 0 : 1).Select(pair => pair.Path).ToList();
            foreach (var path in others) { ops[path] = new(path, null); _noteDays.Remove(path); }
            if (want is null) { _notes.Remove(day); continue; }
            var first = list.Count > 0 ? list[0].Path : NewPath(AgendaFolder.Notes, Guid.NewGuid().ToString("N"));
            // The bytes of pictures added here go with the write; those of the other files are read from them as it is made.
            var bytes = want.Pictures.Where(picture => data.PictureBytes.ContainsKey(picture.Key)).DistinctBy(picture => picture.Key)
                .ToDictionary(picture => picture.Key, picture => data.PictureBytes[picture.Key], StringComparer.Ordinal);
            ops[first] = new(first, AgendaFileItem.Of(day, want) with { Bytes = bytes.Count > 0 ? bytes : null, From = others.Count > 0 ? others : null });
            _notes[day] = [(first, want)];
            _noteDays[first] = day;
        }

        (DateTime? RemindedTo, JsonObject? Extra)? state = null;
        if (_stateUnsaved || data.RemindedTo != _remindedTo || !ReferenceEquals(data.Extra, _extra))
        {
            _remindedTo = data.RemindedTo; _extra = data.Extra; _stateUnsaved = false;
            state = (data.RemindedTo, data.Extra);
        }
        foreach (var path in ops.Keys) _pending[path] = _pending.GetValueOrDefault(path) + 1;
        return (ops.Values.ToList(), state);
    }

    private static AgendaFileItem File(object item, long? order)
        => item is AgendaEvent ev ? AgendaFileItem.Of(ev, order) : AgendaFileItem.Of((AgendaTodo)item, order);

    // The writes of a Plan are done: those that failed are written again by the next Plan, unless a later one already has its own.
    public void Done(IReadOnlyList<AgendaFileOp> ops, AgendaFolderWrite result)
    {
        var failed = result.Failed.ToHashSet();
        foreach (var op in ops)
        {
            int left = _pending.GetValueOrDefault(op.Path) - 1;
            if (left > 0) _pending[op.Path] = left; else _pending.Remove(op.Path);
            _writtenAt[op.Path] = result.Seq;
            if (failed.Contains(op) && left <= 0) _unsaved[op.Path] = op;
        }
        if (result.StateFailed) _stateUnsaved = true;
    }

    public bool Unsaved => _unsaved.Count > 0 || _stateUnsaved;

    // ---- Changes from the folder ----

    // Takes what changed in the folder into book, in one change of it. Whether anything changed.
    public bool Merge(AgendaFolderScan scan, AgendaBook book)
    {
        var events = new List<AgendaEvent>();
        var todos = new List<AgendaTodo>();
        var drop = new List<string>();
        var notes = new Dictionary<DateOnly, AgendaNote?>();
        bool Busy(string path) => _pending.ContainsKey(path) || _writtenAt.TryGetValue(path, out var at) && at > scan.Seq;
        // Whether the book still shows the item as the ledger knows it, so nothing changed here waits to be written.
        bool Current(string id, object item) => ReferenceEquals((object?)book.FindEvent(id) ?? book.FindTodo(id), item);
        bool NoteCurrent(DateOnly day) => AgendaNote.Same(book.DayNote(day), NoteOf(day));

        // What the path held is left; false when it holds a change of this side not written yet.
        bool Leave(string path)
        {
            if (_ids.TryGetValue(path, out var id))
            {
                var known = _items[id];
                if (!Current(id, known.Item)) return false;
                _items.Remove(id); _ids.Remove(path);
                drop.Add(id);
            }
            else if (_noteDays.TryGetValue(path, out var day))
            {
                if (!NoteCurrent(day)) return false;
                _noteDays.Remove(path);
                if (_notes.TryGetValue(day, out var list)) { list.RemoveAll(pair => string.Equals(pair.Path, path, StringComparison.OrdinalIgnoreCase)); if (list.Count == 0) _notes.Remove(day); }
                notes[day] = NoteOf(day);
            }
            _bad.Remove(path); _empty.Remove(path);
            return true;
        }

        foreach (var entry in scan.Changed)
        {
            if (Busy(entry.Path)) continue;
            // The same item changed in place: replaced, keeping its place in the book.
            if (entry.Item is { Kind: not AgendaFileKind.Note } same && _ids.TryGetValue(entry.Path, out var id) && id == (same.Event?.Id ?? same.Todo!.Id))
            {
                var known = _items[id];
                if (!Current(id, known.Item)) continue;
                known.Item = (object?)same.Event ?? same.Todo!;
                known.Order = same.Order ?? known.Order;
                if (same.Event is { } ev) events.Add(ev); else todos.Add(same.Todo!);
                drop.Remove(id);
                continue;
            }
            if (!Leave(entry.Path)) continue;
            if (entry.Bad) { _bad.Add(entry.Path); continue; }
            switch (entry.Item)
            {
                case null: _empty.Add(entry.Path); break;
                case { Kind: AgendaFileKind.Event, Event: { } ev } when !_items.ContainsKey(ev.Id):
                    _items[ev.Id] = new Known(entry.Path, ev, entry.Item.Order); _ids[entry.Path] = ev.Id; events.Add(ev); drop.Remove(ev.Id); break;
                case { Kind: AgendaFileKind.Todo, Todo: { } todo } when !_items.ContainsKey(todo.Id):
                    _items[todo.Id] = new Known(entry.Path, todo, entry.Item.Order); _ids[entry.Path] = todo.Id; todos.Add(todo); drop.Remove(todo.Id); break;
                case { Kind: AgendaFileKind.Note } note: TakeNote(entry.Path, note); notes[note.Day] = NoteOf(note.Day); break;
                default: _empty.Add(entry.Path); break;
            }
            if (entry.Item?.Order is { } order && order > _maxOrder) _maxOrder = order;
        }
        foreach (var path in scan.Removed)
        {
            if (Busy(path)) continue;
            Leave(path);
            _bad.Remove(path); _empty.Remove(path);
        }
        return book.MergeExternal(events, todos, drop, notes);
    }

    // ---- Index ----

    // What the index keeps: every file the ledger knows, with what it holds.
    public List<AgendaFileEntry> Index()
    {
        var entries = new List<AgendaFileEntry>(_items.Count + _noteDays.Count + _bad.Count + _empty.Count);
        foreach (var known in _items.Values) entries.Add(new(known.Path, File(known.Item, known.Order)));
        foreach (var (day, list) in _notes) foreach (var (path, note) in list) entries.Add(new(path, AgendaFileItem.Of(day, note)));
        foreach (var path in _bad) entries.Add(new(path, null, Bad: true));
        foreach (var path in _empty) entries.Add(new(path, null));
        return entries;
    }
}
