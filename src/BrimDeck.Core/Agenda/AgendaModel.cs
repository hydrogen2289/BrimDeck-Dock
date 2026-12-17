using System.Globalization;
using System.Text.Json.Nodes;
using BrimDeck.Core.Notices;

namespace BrimDeck.Core.Agenda;

// The planner page ("计划" / "Planner"): events, to-dos and one note a day, kept in the planner's folder (AgendaFolder). Every time here
// is local wall time, a DateTime of Kind Unspecified to the minute: "14:00" is 14:00 wherever the PC is, and nothing is ever
// turned into UTC. Nothing in this namespace reads the clock; "now" and "today" are always passed in.

// Which of the three the planner shows for a day.
public enum AgendaView { Events, Todos, Note }

// A request to show Day in the planner, switched to View, with the item ItemId (an event's or a to-do's) marked. From: whoever
// asked (the panel whose notices page asked), for a page to tell a request meant for its own panel; null for any.
public sealed record AgendaReveal(DateOnly Day, AgendaView View, string? ItemId = null, object? From = null);

// Where an item added from a notice came from: enough to show "Outlook · 王敏" with the application's icon after the notice is
// gone, and the notice's Id to find it again (and the items it added) while it is still kept. Icon is the notice's IconRef, in
// the forms NoticeIcons reads.
public sealed record AgendaSource
{
    public required string NoticeId { get; init; }
    public string AppKey { get; init; } = "";
    public string AppName { get; init; } = "";
    // The notice's title: the sender of a chat or mail, or the subject where the application puts no sender there.
    public string? Sender { get; init; }
    public string? Icon { get; init; }
    internal JsonObject? Extra { get; init; }

    public static AgendaSource From(Notice notice) => new()
    {
        NoticeId = notice.Id, AppKey = notice.AppKey, AppName = notice.AppName.Trim(),
        Sender = string.IsNullOrWhiteSpace(notice.Title) ? null : notice.Title.Trim(), Icon = notice.IconRef
    };
}

// How an event repeats. Each time starts on a day the rule gives, at the first time's clock time, and lasts as long as it.
// Weekly: on the first day's weekday. Monthly: on the first day's day of the month, so a series from the 31st skips months
// without one. Yearly: on the first day's month and day (a 29 February one only in leap years). Weekdays: Monday to Friday.
public enum AgendaRepeat { None, Daily, Weekdays, Weekly, Monthly, Yearly }

// An event. A timed one runs from Start to End (End later than Start, any number of days later). An all-day one covers the days
// from Start's date to End's date, both included; both are kept at 00:00. Detail is the event's body ("正文"), any number of lines.
// A repeating one (Repeat) is a series: Start and End are its first time; it occurs on its first day and on every later day the
// rule gives, up to Until when there is one, except the days in Skipped (a time deleted alone). The planner shows each time as
// a copy of the series moved to its day (Occurrence), with the series' Id. A series from another calendar application may repeat
// by a rule the editor does not offer (Rule, with Repeat None), and may have times changed alone there (Changes): those show
// as they were changed. The planner reads both and writes them back, and changes neither.
public sealed record AgendaEvent
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required DateTime Start { get; init; }
    public required DateTime End { get; init; }
    public bool AllDay { get; init; }
    public string? Detail { get; init; }
    public AgendaSource? Source { get; init; }
    public DateTime Created { get; init; }
    public AgendaRepeat Repeat { get; init; }
    public DateOnly? Until { get; init; }
    public IReadOnlyList<DateOnly> Skipped { get; init; } = [];
    // How the series repeats when the rule is not one of Repeat's (Repeat is None then); null for the others.
    public AgendaRule? Rule { get; init; }
    // Times of the series changed alone in another calendar application, by the day each was due on (iCalendar RECURRENCE-ID).
    public IReadOnlyList<AgendaChange> Changes { get; init; } = [];
    // How many minutes before its start BrimDeck reminds of each time of the event; null: no reminder. 0 is at the start. An
    // all-day event's start is 00:00 of its first day, so its reminder may be later than that, a negative number: -540 is 09:00 of
    // the day itself, 900 is 09:00 of the day before (AgendaReminders).
    public int? Remind { get; init; }
    internal JsonObject? Extra { get; init; }

    // When BrimDeck reminds of this time of the event, or null when it does not.
    public DateTime? RemindAt => Remind is { } minutes ? Start.AddMinutes(-minutes) : null;

    public DateOnly FirstDay => DateOnly.FromDateTime(Start);
    // The last day the event shows on: an all-day event's last date; a timed one ending at exactly 00:00 does not reach that day.
    // For a series, the last day of its first time.
    public DateOnly LastDay => AllDay ? DateOnly.FromDateTime(End) : DateOnly.FromDateTime(End.TimeOfDay == TimeSpan.Zero ? End.AddDays(-1) : End);
    public int DayCount => LastDay.DayNumber - FirstDay.DayNumber + 1;
    // Whether this event (one time of it, for a series) shows on day.
    public bool Covers(DateOnly day) => day >= FirstDay && day <= LastDay;

    // Whether the event repeats, by one of Repeat's rules or by Rule.
    public bool Repeats => Repeat != AgendaRepeat.None || Rule is not null;

    // Whether a time of the event is due on day by its rule (a time changed alone may show on another day, Occurrences).
    public bool Occurs(DateOnly day)
    {
        if (!Repeats) return day == FirstDay;
        if (day < FirstDay || Until is { } until && day > until || Skipped.Contains(day)) return false;
        if (day == FirstDay) return true;
        if (Rule is { } rule) return rule.Matches(FirstDay, day);
        return Repeat switch
        {
            AgendaRepeat.Daily => true,
            AgendaRepeat.Weekdays => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
            AgendaRepeat.Weekly => day.DayOfWeek == FirstDay.DayOfWeek,
            AgendaRepeat.Monthly => day.Day == FirstDay.Day,
            AgendaRepeat.Yearly => day.Month == FirstDay.Month && day.Day == FirstDay.Day,
            _ => false
        };
    }

    // The time of the event due on day (call it for a day it Occurs on): the series moved there whole, or the time as it was
    // changed alone.
    public AgendaEvent Occurrence(DateOnly day)
    {
        if (Changes.Count > 0 && Change(day) is { } change)
            return this with { Title = change.Title, Detail = change.Detail, Start = change.Start, End = change.End, AllDay = change.AllDay, Remind = change.Remind };
        int days = day.DayNumber - FirstDay.DayNumber;
        return days == 0 ? this : this with { Start = Start.AddDays(days), End = End.AddDays(days) };
    }

    private AgendaChange? Change(DateOnly day)
    {
        foreach (var change in Changes) if (change.Day == day) return change;
        return null;
    }

    // The times of the event that show on any day from first to last, in order of their start.
    public IEnumerable<AgendaEvent> Occurrences(DateOnly first, DateOnly last)
    {
        if (!Repeats)
        {
            if (FirstDay <= last && LastDay >= first) yield return this;
            yield break;
        }
        var from = first.AddDays(-(DayCount - 1));
        if (from < FirstDay) from = FirstDay;
        var to = Until is { } until && last > until ? until : last;
        if (Changes.Count == 0)
        {
            for (var day = from; day <= to; day = day.AddDays(1))
                if (Occurs(day)) yield return Occurrence(day);
            yield break;
        }
        // A changed time shows where it was moved to, which may be outside the days its rule gives in the range.
        var times = new List<AgendaEvent>();
        for (var day = from; day <= to; day = day.AddDays(1))
            if (Change(day) is null && Occurs(day)) times.Add(Occurrence(day));
        foreach (var change in Changes)
            if (Occurs(change.Day) && Occurrence(change.Day) is var time && time.FirstDay <= last && time.LastDay >= first) times.Add(time);
        foreach (var time in times.OrderBy(each => each.Start)) yield return time;
    }

    // The day by its rule of the time that starts on day: day itself, or the day a time changed alone was due on. Null when no time
    // starts on day.
    public DateOnly? DueDay(DateOnly day)
    {
        if (Occurs(day) && (Change(day) is not { } change || DateOnly.FromDateTime(change.Start) == day)) return day;
        foreach (var each in Changes) if (DateOnly.FromDateTime(each.Start) == day && Occurs(each.Day)) return each.Day;
        return null;
    }

    // Whether the series has a time before day (to tell whether deleting the times from a day on leaves any).
    public bool OccursBefore(DateOnly day)
    {
        for (var at = FirstDay; at < day; at = at.AddDays(1)) if (Occurs(at)) return true;
        return false;
    }
}

// One time of a series as another calendar application changed it alone: the time due on Day (by the series' rule) has these
// title, body, times and reminder instead of the series'.
public sealed record AgendaChange
{
    public required DateOnly Day { get; init; }
    public required string Title { get; init; }
    public string? Detail { get; init; }
    public required DateTime Start { get; init; }
    public required DateTime End { get; init; }
    public bool AllDay { get; init; }
    public int? Remind { get; init; }
}

// A to-do. Day: the day it belongs to, or null for "长期" (no day); one not done by its day stays on it. DoneAt: when it was
// ticked, on the day whose list it was ticked on (AgendaBook.SetDone), null while open.
public sealed record AgendaTodo
{
    public required string Id { get; init; }
    public required string Text { get; init; }
    public DateOnly? Day { get; init; }
    public bool Done { get; init; }
    public DateTime? DoneAt { get; init; }
    public AgendaSource? Source { get; init; }
    public DateTime Created { get; init; }
    internal JsonObject? Extra { get; init; }

    // The day it was ticked on, for a done to-do without a day of its own.
    public DateOnly? DoneDay => Done && DoneAt is { } at ? DateOnly.FromDateTime(at) : null;
}

// A picture of a day's note. Key tells it from the others (the first 32 hex digits of its bytes' SHA-256), Type is its MIME type
// and Length its size in bytes. The picture itself is kept only in the note's file (an ATTACH of it), and read from there to be
// shown; one added and not written yet is in AgendaData.PictureBytes.
// Where the picture sits among the note's words. In a line, as a letter would be: Line, the line of the words (from 0), and Column,
// the number of letters of that line before it; a line of pictures only is an empty line of the words. With a Line and no Column
// (as kept before pictures could sit in lines) the picture is on a line of its own before that line of the words; with neither,
// on a line of its own after all the words. Width: its width as a part of the note's (0 to 1); null for the width a new picture
// takes (no wider than it is, nor than half the note).
public sealed record AgendaPicture(string Key, string Type, int Length, int? Line = null, double? Width = null, int? Column = null)
{
    public static string KeyOf(ReadOnlySpan<byte> bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..32].ToLowerInvariant();
    public static AgendaPicture Of(string type, byte[] bytes) => new(KeyOf(bytes), type, bytes.Length);
}

// A day's note: its words and its pictures, in order. Same: the same words and the same pictures in the same order.
public sealed record AgendaNote(string Text, IReadOnlyList<AgendaPicture> Pictures)
{
    public bool Blank => string.IsNullOrWhiteSpace(Text) && Pictures.Count == 0;
    public static bool Same(AgendaNote? a, AgendaNote? b)
        => a is null || b is null ? a is null && b is null : a.Text == b.Text && a.Pictures.SequenceEqual(b.Pictures);
}

// Everything kept: what AgendaStore reads and writes and AgendaBook holds. Notes are one text a day; a blank one is not kept.
// A day's note may have pictures too (NotePictures; a day may have pictures and no words). Extra keeps what a later version
// wrote that this one does not know, so saving here does not drop it.
public sealed class AgendaData
{
    public List<AgendaEvent> Events { get; init; } = [];
    public List<AgendaTodo> Todos { get; init; } = [];
    public Dictionary<DateOnly, string> Notes { get; init; } = [];
    public Dictionary<DateOnly, IReadOnlyList<AgendaPicture>> NotePictures { get; init; } = [];
    // The bytes of the pictures added and not written to the folder yet, by Key (and of the pictures of an imported file).
    public Dictionary<string, byte[]> PictureBytes { get; init; } = new(StringComparer.Ordinal);

    // The day's note, words and pictures; null when it has neither.
    public AgendaNote? Note(DateOnly day)
    {
        var text = Notes.GetValueOrDefault(day) ?? "";
        var pictures = NotePictures.GetValueOrDefault(day) ?? [];
        return string.IsNullOrWhiteSpace(text) && pictures.Count == 0 ? null : new AgendaNote(text, pictures);
    }

    public bool HasNote(DateOnly day) => Notes.ContainsKey(day) || NotePictures.ContainsKey(day);
    // The reminders up to this time were given (or BrimDeck was running and passed them): a later start gives only those after
    // it, the ones missed while BrimDeck was not running among them. Null before the first start that reminds.
    public DateTime? RemindedTo { get; init; }
    internal JsonObject? Extra { get; init; }
}

// Wall times as the file keeps them, and the minute every time is cut to.
public static class AgendaTime
{
    public const string MinuteFormat = "yyyy-MM-dd'T'HH:mm", SecondFormat = "yyyy-MM-dd'T'HH:mm:ss", DayFormat = "yyyy-MM-dd";
    public static DateTime Minute(DateTime time) => new(time.Year, time.Month, time.Day, time.Hour, time.Minute, 0, DateTimeKind.Unspecified);
    public static DateTime Second(DateTime time) => new(time.Year, time.Month, time.Day, time.Hour, time.Minute, time.Second, DateTimeKind.Unspecified);
    public static DateTime Midnight(DateOnly day) => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
    public static string Text(DateTime time) => time.ToString(time.Second == 0 ? MinuteFormat : SecondFormat, CultureInfo.InvariantCulture);
    public static string Text(DateOnly day) => day.ToString(DayFormat, CultureInfo.InvariantCulture);
    // "2026-11-22T14:00" or with seconds; also a bare date (00:00). Null for anything else, a time zone included.
    public static DateTime? Parse(string? text)
    {
        if (text is null) return null;
        if (DateTime.TryParseExact(text, [MinuteFormat, SecondFormat, DayFormat], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return DateTime.SpecifyKind(time, DateTimeKind.Unspecified);
        return null;
    }
    public static DateOnly? ParseDay(string? text)
        => text is not null && DateOnly.TryParseExact(text, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
}
