namespace BrimDeck.Core.Agenda;

// What an item added from one notice became (AgendaBook.FromNotice): the notices page shows "已加入" and undoes it with these.
public sealed record AgendaFromNotice(IReadOnlyList<AgendaEvent> Events, IReadOnlyList<AgendaTodo> Todos)
{
    public bool Any => Events.Count > 0 || Todos.Count > 0;
}

// How much AgendaBook.Import took in: the events and to-dos added, and the days whose note was added or added to.
public sealed record AgendaImport(int Events, int Todos, int Notes)
{
    public bool Any => Events > 0 || Todos > 0 || Notes > 0;
}

// The planner's data and every change to it. Items are records: a change replaces one with an updated copy, keeping its Id.
// Each change that does something raises Changed once (AgendaCenter saves and redraws on it); a change that is refused or
// changes nothing returns null or false and raises nothing. Used on one thread only.
public sealed class AgendaBook
{
    private readonly AgendaData _items = new();
    private List<AgendaEvent> _events => _items.Events;
    private List<AgendaTodo> _todos => _items.Todos;
    private Dictionary<DateOnly, string> _notes => _items.Notes;
    private Dictionary<DateOnly, IReadOnlyList<AgendaPicture>> _pictures => _items.NotePictures;
    private Dictionary<string, byte[]> _pictureBytes => _items.PictureBytes;
    private System.Text.Json.Nodes.JsonObject? _extra;

    public AgendaBook() { }
    public AgendaBook(AgendaData data) { Load(data); }

    public IReadOnlyList<AgendaEvent> Events => _events;
    public IReadOnlyList<AgendaTodo> Todos => _todos;
    public IReadOnlyDictionary<DateOnly, string> Notes => _notes;
    // Counts the changes, so a view can tell whether it is drawn from the current data.
    public int Revision { get; private set; }
    // See AgendaData.RemindedTo. Set by whoever gives the reminders (AgendaCenter); not a change of what the planner shows, so
    // setting it raises nothing: the setter saves it itself.
    public DateTime? RemindedTo { get; set; }
    public event Action? Changed;

    // A copy of the data to save; the items themselves are shared, as they never change.
    public AgendaData Snapshot() => new()
    {
        Events = [.. _events], Todos = [.. _todos], Notes = new(_notes), NotePictures = new(_pictures), PictureBytes = new(_pictureBytes, StringComparer.Ordinal),
        RemindedTo = RemindedTo, Extra = _extra
    };

    // Replaces everything with what was read.
    public void Load(AgendaData data)
    {
        _events.Clear(); _todos.Clear(); _notes.Clear(); _pictures.Clear(); _pictureBytes.Clear();
        Merge(data, mine: false);
    }

    // Takes in what the file held after changes were made here before it could be read: what was made here is kept as it is
    // (the same Id, or a note of the same day), and everything else of the file is added.
    public void MergeLoaded(AgendaData file)
    {
        Merge(file, mine: true);
        Raise();
    }

    private void Merge(AgendaData data, bool mine)
    {
        _extra = data.Extra;
        // Merged, the later of the two.
        RemindedTo = mine && RemindedTo is { } here && !(data.RemindedTo > here) ? here : data.RemindedTo;
        var events = _events.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var todos = _todos.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var item in data.Events) if (events.Add(item.Id) && !todos.Contains(item.Id)) _events.Add(item);
        foreach (var item in data.Todos) if (todos.Add(item.Id) && !events.Contains(item.Id)) _todos.Add(item);
        // A note made here is kept whole, its words and pictures together.
        HashSet<DateOnly> made = mine ? [.. _notes.Keys, .. _pictures.Keys] : [];
        foreach (var (day, text) in data.Notes) if (!string.IsNullOrWhiteSpace(text) && !made.Contains(day)) _notes[day] = text;
        foreach (var (day, pictures) in data.NotePictures) if (pictures.Count > 0 && !made.Contains(day)) _pictures[day] = pictures;
        foreach (var (key, bytes) in data.PictureBytes) _pictureBytes.TryAdd(key, bytes);
    }

    // Takes in the data of another file (an export, a copy of agenda.json from another PC): the events and to-dos whose Id is not
    // here yet are added, and nothing here is changed or removed. A note of a day that has none is taken as it is; where both
    // have one, the other's is added under this one's unless this one says it already.
    public AgendaImport Import(AgendaData other)
    {
        var ids = _events.Select(item => item.Id).Concat(_todos.Select(item => item.Id)).ToHashSet(StringComparer.Ordinal);
        int events = 0, todos = 0, notes = 0;
        foreach (var item in other.Events) if (ids.Add(item.Id)) { _events.Add(item); events++; }
        foreach (var item in other.Todos) if (ids.Add(item.Id)) { _todos.Add(item); todos++; }
        foreach (var day in other.Notes.Keys.Concat(other.NotePictures.Keys).Distinct().ToList())
        {
            bool added = false;
            if (other.Notes.GetValueOrDefault(day) is { } text && !string.IsNullOrWhiteSpace(text))
            {
                if (!_notes.TryGetValue(day, out var mine)) { _notes[day] = text; added = true; }
                else if (!mine.Contains(text.Trim(), StringComparison.Ordinal)) { _notes[day] = mine.TrimEnd() + "\n" + text.Trim(); added = true; }
            }
            // The pictures the day does not have yet, when the file carries them.
            var have = NotePictures(day);
            var fresh = (other.NotePictures.GetValueOrDefault(day) ?? []).Where(each => other.PictureBytes.ContainsKey(each.Key) && have.All(kept => kept.Key != each.Key)).ToList();
            if (fresh.Count > 0)
            {
                foreach (var each in fresh) _pictureBytes[each.Key] = other.PictureBytes[each.Key];
                _pictures[day] = [.. have, .. fresh];
                added = true;
            }
            if (added) notes++;
        }
        var taken = new AgendaImport(events, todos, notes);
        if (taken.Any) Raise();
        return taken;
    }

    // Takes in what changed in the planner's folder (AgendaLedger.Merge), in one change: the items given replace those with their
    // Id (an event may replace a to-do, or the other way) or are added at the end; the items of drop go; a day's note becomes the
    // text given, or goes with null. Whether anything changed.
    public bool MergeExternal(IReadOnlyList<AgendaEvent> events, IReadOnlyList<AgendaTodo> todos, IReadOnlyCollection<string> drop, IReadOnlyDictionary<DateOnly, AgendaNote?> notes)
    {
        bool changed = false;
        foreach (var id in drop) changed |= _events.RemoveAll(item => item.Id == id) + _todos.RemoveAll(item => item.Id == id) > 0;
        foreach (var item in events)
        {
            int at = _events.FindIndex(each => each.Id == item.Id);
            if (at >= 0) _events[at] = item;
            else { _todos.RemoveAll(each => each.Id == item.Id); _events.Add(item); }
            changed = true;
        }
        foreach (var item in todos)
        {
            int at = _todos.FindIndex(each => each.Id == item.Id);
            if (at >= 0) _todos[at] = item;
            else { _events.RemoveAll(each => each.Id == item.Id); _todos.Add(item); }
            changed = true;
        }
        foreach (var (day, note) in notes)
        {
            var wanted = note is { Blank: false } ? note : null;
            if (AgendaNote.Same(DayNote(day), wanted)) continue;
            PutNote(day, wanted);
            changed = true;
        }
        if (changed) Raise();
        return changed;
    }

    private void Raise() { Revision++; Changed?.Invoke(); }
    private static string NewId() => Guid.NewGuid().ToString("N");
    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    public AgendaEvent? FindEvent(string id) => _events.Find(item => item.Id == id);
    public AgendaTodo? FindTodo(string id) => _todos.Find(item => item.Id == id);
    // The day's words.
    public string? Note(DateOnly day) => _notes.GetValueOrDefault(day);
    // The day's note, words and pictures; null when it has neither.
    public AgendaNote? DayNote(DateOnly day) => _items.Note(day);
    public IReadOnlyList<AgendaPicture> NotePictures(DateOnly day) => _pictures.GetValueOrDefault(day) ?? [];
    // The bytes of a picture added and not written yet; null for one that is in the folder (read from there).
    public byte[]? PendingPicture(string key) => _pictureBytes.GetValueOrDefault(key);

    // ---- Events ----

    // An event as the form gives it, checked and put in shape, or null when it cannot be one: no title, a timed event that ends
    // before or as it starts, an all-day event whose last day is before its first. Times are cut to the minute; a timed event
    // without an end lasts an hour; an all-day event keeps only the dates. An event that does not repeat keeps no last day or
    // skipped days; a series keeps its last day only when it is not before its first day, and the skipped days from its first day.
    // A reminder out of range for the kind of event is dropped (AgendaReminders.Normalize). rule: a rule of another calendar
    // application, kept only when repeat is None; changes: times changed alone, kept for a series, from its first day.
    public static AgendaEvent? Shape(string id, string title, DateTime start, DateTime? end, bool allDay, string? detail, AgendaSource? source, DateTime created,
        AgendaRepeat repeat = AgendaRepeat.None, DateOnly? until = null, IReadOnlyList<DateOnly>? skipped = null, int? remind = null,
        AgendaRule? rule = null, IReadOnlyList<AgendaChange>? changes = null)
    {
        if (Clean(title) is not { } name) return null;
        DateTime from, to;
        if (allDay)
        {
            from = AgendaTime.Midnight(DateOnly.FromDateTime(start));
            to = AgendaTime.Midnight(DateOnly.FromDateTime(end ?? start));
            if (to < from) return null;
        }
        else
        {
            from = AgendaTime.Minute(start);
            to = end is { } given ? AgendaTime.Minute(given) : from.AddHours(1);
            if (to <= from) return null;
        }
        var first = DateOnly.FromDateTime(from);
        if (!Enum.IsDefined(repeat)) repeat = AgendaRepeat.None;
        if (repeat != AgendaRepeat.None) rule = null;
        if (repeat == AgendaRepeat.None && rule is null) { until = null; skipped = null; changes = null; }
        if (until < first) until = null;
        IReadOnlyList<DateOnly> skip = skipped is null ? [] : skipped.Any(day => day < first) ? skipped.Where(day => day >= first).ToList() : skipped;
        IReadOnlyList<AgendaChange> changed = changes is null ? [] : changes.Any(change => change.Day < first || change.Day > until || skip.Contains(change.Day))
            ? changes.Where(change => change.Day >= first && !(change.Day > until) && !skip.Contains(change.Day)).ToList() : changes;
        return new AgendaEvent
        {
            Id = id, Title = name, Start = from, End = to, AllDay = allDay, Detail = Clean(detail), Source = source, Created = AgendaTime.Second(created),
            Repeat = repeat, Until = until, Skipped = skip, Remind = AgendaReminders.Normalize(remind, allDay), Rule = rule, Changes = changed
        };
    }

    public AgendaEvent? AddEvent(string title, DateTime start, DateTime? end, bool allDay, DateTime now, string? detail = null, AgendaSource? source = null, AgendaRepeat repeat = AgendaRepeat.None,
        int? remind = null)
    {
        if (Shape(NewId(), title, start, end, allDay, detail, source, now, repeat, remind: remind) is not { } item) return null;
        _events.Add(item); Raise();
        return item;
    }

    // Changes an event's title, times, all-day, detail and, when given, how it repeats (null keeps it); its Id, source and creation
    // stay, and a series keeps its last day and skipped days (see Shape). A rule of another calendar application stays while the
    // repeat given is None (the editor shows it so), as do the times changed alone while the series repeats as it did. A series' times are its first time's: every time of it
    // changes. Null when there is no such event or the new values are refused (see Shape); the event is unchanged then.
    // The reminder stays as it was (made to fit an event that became all-day or timed, AgendaReminders.Normalize); the overload
    // with remind sets it.
    public AgendaEvent? UpdateEvent(string id, string title, DateTime start, DateTime? end, bool allDay, string? detail, AgendaRepeat? repeat = null)
        => Update(id, title, start, end, allDay, detail, repeat, null, keepRemind: true);

    // remind: the new reminder, null for none.
    public AgendaEvent? UpdateEvent(string id, string title, DateTime start, DateTime? end, bool allDay, string? detail, AgendaRepeat? repeat, int? remind)
        => Update(id, title, start, end, allDay, detail, repeat, remind, keepRemind: false);

    private AgendaEvent? Update(string id, string title, DateTime start, DateTime? end, bool allDay, string? detail, AgendaRepeat? repeat, int? remind, bool keepRemind)
    {
        int index = _events.FindIndex(item => item.Id == id);
        if (index < 0) return null;
        var old = _events[index];
        if (keepRemind) remind = old.Remind;
        var kind = repeat ?? old.Repeat;
        var changes = kind == old.Repeat ? old.Changes : null;
        if (Shape(id, title, start, end, allDay, detail, old.Source, old.Created, kind, old.Until, old.Skipped, remind, old.Rule, changes) is not { } shaped) return null;
        var item = shaped with { Extra = _events[index].Extra };
        if (item == _events[index]) return item;
        _events[index] = item; Raise();
        return item;
    }

    // Deletes the time of a series that starts on day: the day it was due on is skipped (for a time changed alone, the day of the
    // rule, not the day it was moved to). A series left without any time is removed whole, as is an event that does not repeat.
    // Returns the series as it is now; null when it was removed or has no time on day.
    public AgendaEvent? SkipOccurrence(string id, DateOnly day)
    {
        int index = _events.FindIndex(item => item.Id == id);
        if (index < 0 || _events[index].DueDay(day) is not { } due) return null;
        var item = _events[index];
        if (!item.Repeats) { RemoveEvent(id); return null; }
        day = due;
        var changed = item with { Skipped = [.. item.Skipped, day], Changes = item.Changes.Where(change => change.Day != day).ToList() };
        if (changed.Until is { } until && !changed.OccursBefore(until.AddDays(1))) { RemoveEvent(id); return null; }
        _events[index] = changed; Raise();
        return changed;
    }

    // Deletes the times of a series from day on: its last day becomes the day before. A series without a time before day is
    // removed whole, as is an event that does not repeat. Returns the series as it is now; null when it was removed or not there.
    public AgendaEvent? EndBefore(string id, DateOnly day)
    {
        int index = _events.FindIndex(item => item.Id == id);
        if (index < 0) return null;
        var item = _events[index];
        if (item.Repeats && item.DueDay(day) is { } due) day = due;
        if (!item.Repeats || !item.OccursBefore(day)) { RemoveEvent(id); return null; }
        var changed = item with
        {
            Until = day.AddDays(-1), Skipped = item.Skipped.Where(skip => skip < day).ToList(), Changes = item.Changes.Where(change => change.Day < day).ToList()
        };
        _events[index] = changed; Raise();
        return changed;
    }

    // The removed event, to put back with Restore, or null when there was none.
    public AgendaEvent? RemoveEvent(string id)
    {
        int index = _events.FindIndex(item => item.Id == id);
        if (index < 0) return null;
        var item = _events[index];
        _events.RemoveAt(index); Raise();
        return item;
    }

    // ---- To-dos ----

    // A to-do of day (null: "长期"). Null when the text is blank.
    public AgendaTodo? AddTodo(string text, DateOnly? day, DateTime now, AgendaSource? source = null)
    {
        if (Clean(text) is not { } words) return null;
        var item = new AgendaTodo { Id = NewId(), Text = words, Day = day, Source = source, Created = AgendaTime.Second(now) };
        _todos.Add(item); Raise();
        return item;
    }

    private AgendaTodo? ChangeTodo(string id, Func<AgendaTodo, AgendaTodo> change)
    {
        int index = _todos.FindIndex(item => item.Id == id);
        if (index < 0) return null;
        var item = change(_todos[index]);
        if (item != _todos[index]) { _todos[index] = item; Raise(); }
        return item;
    }

    // Ticks or unticks a to-do. Null when there is no such to-do. A tick is kept as now (DoneAt), moved to shown when it is given:
    // the day whose list it was ticked on, so a "长期" one ticked on another day's list stays done on that day, not on today.
    public AgendaTodo? SetDone(string id, bool done, DateTime now, DateOnly? shown = null)
        => ChangeTodo(id, item => item.Done == done ? item : item with { Done = done, DoneAt = done ? AgendaTime.Second(shown is { } day ? day.ToDateTime(TimeOnly.FromDateTime(now)) : now) : null });

    // Null when there is no such to-do or the text is blank.
    public AgendaTodo? SetTodoText(string id, string text)
        => Clean(text) is { } words ? ChangeTodo(id, item => item with { Text = words }) : null;

    // Moves a to-do to another day, or to "长期" with null.
    public AgendaTodo? SetTodoDay(string id, DateOnly? day) => ChangeTodo(id, item => item with { Day = day });

    public AgendaTodo? RemoveTodo(string id)
    {
        int index = _todos.FindIndex(item => item.Id == id);
        if (index < 0) return null;
        var item = _todos[index];
        _todos.RemoveAt(index); Raise();
        return item;
    }

    // AgendaLeftTodos.Move: the to-dos left on earlier days unfinished (AgendaQuery.Overdue) now belong to today; only those which
    // takes when it is given (BrimDeck's own, not another program's). Returns how many moved.
    public int MoveToToday(DateOnly today, Func<AgendaTodo, bool>? which = null)
    {
        int moved = 0;
        for (int i = 0; i < _todos.Count; i++)
            if (AgendaQuery.Overdue(_todos[i], today) && (which is null || which(_todos[i]))) { _todos[i] = _todos[i] with { Day = today }; moved++; }
        if (moved > 0) Raise();
        return moved;
    }

    // ---- Notes ----

    // Sets a day's note to note (its words and pictures), or removes it (null).
    private void PutNote(DateOnly day, AgendaNote? note)
    {
        if (note is null || string.IsNullOrWhiteSpace(note.Text)) _notes.Remove(day); else _notes[day] = note.Text;
        if (note is null || note.Pictures.Count == 0) _pictures.Remove(day); else _pictures[day] = note.Pictures;
    }

    // Adds pictures (MIME type and bytes) to the end of the day's note; one the note has already is left out. Whether any was added.
    public bool AddNotePictures(DateOnly day, IEnumerable<(string Type, byte[] Bytes)> pictures)
    {
        var have = NotePictures(day);
        var added = new List<AgendaPicture>();
        foreach (var (type, bytes) in pictures)
        {
            var picture = AgendaPicture.Of(type, bytes);
            if (have.Concat(added).Any(each => each.Key == picture.Key)) continue;
            _pictureBytes[picture.Key] = bytes;
            added.Add(picture);
        }
        if (added.Count == 0) return false;
        _pictures[day] = [.. have, .. added];
        Raise();
        return true;
    }

    public bool RemoveNotePicture(DateOnly day, string key)
    {
        var have = NotePictures(day);
        if (have.All(each => each.Key != key)) return false;
        var left = have.Where(each => each.Key != key).ToList();
        if (left.Count == 0) _pictures.Remove(day); else _pictures[day] = left;
        if (!_pictures.Values.Any(list => list.Any(each => each.Key == key))) _pictureBytes.Remove(key);
        Raise();
        return true;
    }

    // Sets a day's note as its editor has it: the words, and the pictures in order with their places and widths (AgendaPicture
    // .Line, Width). bytes: those of pictures the note does not have now (added, or put back by undoing a deletion); one whose
    // bytes are nowhere is left out. Whether anything changed.
    public bool SetNoteContent(DateOnly day, string? text, IReadOnlyList<AgendaPicture> pictures, IReadOnlyDictionary<string, byte[]> bytes)
    {
        var have = NotePictures(day);
        var kept = new List<AgendaPicture>();
        // The same picture may be in the note more than once (pasted again), each in a place of its own.
        foreach (var picture in pictures)
        {
            if (kept.All(each => each.Key != picture.Key) && have.All(each => each.Key != picture.Key) && !_pictureBytes.ContainsKey(picture.Key))
            {
                if (!bytes.TryGetValue(picture.Key, out var found)) continue;
                _pictureBytes[picture.Key] = found;
            }
            kept.Add(picture);
        }
        var want = new AgendaNote(string.IsNullOrWhiteSpace(text) ? "" : text, kept);
        if (AgendaNote.Same(DayNote(day) ?? new AgendaNote("", []), want)) return false;
        PutNote(day, want.Blank ? null : want);
        foreach (var gone in have.Where(each => kept.All(left => left.Key != each.Key)))
            if (!_pictures.Values.Any(list => list.Any(each => each.Key == gone.Key))) _pictureBytes.Remove(gone.Key);
        Raise();
        return true;
    }

    // The pictures of keys are in the folder now: their bytes are let go and read from the files from here on. Changes nothing shown.
    public void PicturesWritten(IEnumerable<string> keys)
    {
        foreach (var key in keys) _pictureBytes.Remove(key);
    }

    // Sets a day's words; blank text removes them (its pictures stay). Whether anything changed.
    public bool SetNote(DateOnly day, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            if (!_notes.Remove(day)) return false;
        }
        else
        {
            if (_notes.TryGetValue(day, out var old) && old == text) return false;
            _notes[day] = text;
        }
        Raise();
        return true;
    }

    // ---- Between to-dos and events ----

    // "转为日程": the to-do becomes an event with the title and body given (null title: its text), keeping its Id, source and
    // creation, and the to-do is gone. Null (and the to-do stays) when there is no such to-do or the values are refused (see Shape).
    public AgendaEvent? TodoToEvent(string todoId, string? title, DateTime start, DateTime? end, bool allDay, string? detail = null, AgendaRepeat repeat = AgendaRepeat.None, int? remind = null)
    {
        int index = _todos.FindIndex(item => item.Id == todoId);
        if (index < 0) return null;
        var todo = _todos[index];
        if (Shape(todo.Id, title ?? todo.Text, start, end, allDay, detail, todo.Source, todo.Created, repeat, remind: remind) is not { } item) return null;
        _todos.RemoveAt(index); _events.Add(item); Raise();
        return item;
    }

    // Takes an event back to a to-do of day (null: "长期"), with its title as the text, keeping its Id, source and creation.
    // The event's body, how it repeats and its reminder have no place in a to-do and are dropped.
    public AgendaTodo? EventToTodo(string eventId, DateOnly? day)
    {
        int index = _events.FindIndex(item => item.Id == eventId);
        if (index < 0) return null;
        var item = _events[index];
        var todo = new AgendaTodo { Id = item.Id, Text = item.Title, Day = day, Source = item.Source, Created = item.Created };
        _events.RemoveAt(index); _todos.Add(todo); Raise();
        return todo;
    }

    // ---- Putting back ----

    // Puts back an event or to-do removed earlier (an undo), with its Id. False when an item with that Id is there already.
    public bool Restore(AgendaEvent item)
    {
        if (FindEvent(item.Id) is not null || FindTodo(item.Id) is not null) return false;
        _events.Add(item); Raise();
        return true;
    }
    public bool Restore(AgendaTodo item)
    {
        if (FindEvent(item.Id) is not null || FindTodo(item.Id) is not null) return false;
        _todos.Add(item); Raise();
        return true;
    }

    // ---- From notices ----

    public AgendaFromNotice FromNotice(string noticeId)
        => new(_events.Where(item => item.Source?.NoticeId == noticeId).ToList(), _todos.Where(item => item.Source?.NoticeId == noticeId).ToList());

    // "撤销": removes everything added from the notice. Returns how many items went.
    public int RemoveFromNotice(string noticeId)
    {
        int removed = _events.RemoveAll(item => item.Source?.NoticeId == noticeId) + _todos.RemoveAll(item => item.Source?.NoticeId == noticeId);
        if (removed > 0) Raise();
        return removed;
    }

    // ---- Queries on the current data (AgendaQuery) ----

    public IReadOnlyList<AgendaSegment> Segments(DateOnly day) => AgendaQuery.Segments(_events, day);
    public AgendaTodoDay TodosOf(DateOnly day, DateOnly today) => AgendaQuery.Todos(_todos, day, today);
    public AgendaCounts Counts(DateOnly day, DateOnly today) => AgendaQuery.Counts(_items, day, today);
    public IReadOnlyList<AgendaDayMark> Marks(DateOnly first, int count) => AgendaQuery.Marks(_items, first, count);
}
