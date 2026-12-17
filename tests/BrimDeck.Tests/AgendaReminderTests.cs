using System.Globalization;
using BrimDeck.Core;
using BrimDeck.Core.Agenda;
using BrimDeck.Core.Notices;

// Planner reminders (AgendaReminders): offset normalization, book/file persistence, due/next scheduling across series, and notice conversion.
static class AgendaReminderTests
{
    private static DateTime T(string text) => DateTime.ParseExact(text, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    private static DateOnly D(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static readonly DateTime Now = T("2026-11-22 14:20");

    public static void Run(string root, Action<string, bool> check)
    {
        string language = Loc.Language;
        try
        {
            Loc.Use(Loc.Chinese);
            ReminderOffsets(check);
            Book(check);
            File(Path.Combine(root, "agenda-remind"), check);
            Due(check);
            Notice(check);
        }
        finally { Loc.Use(language); }
    }

    private static void ReminderOffsets(Action<string, bool> check)
    {
        check("Reminders: custom offsets convert timed/all-day units, enforce bounds, decompose parts, and switch defaults",
            AgendaReminders.Custom(25, AgendaReminders.Unit.Minutes, false) == 25 && AgendaReminders.Custom(2, AgendaReminders.Unit.Hours, false) == 120
            && AgendaReminders.Custom(0, AgendaReminders.Unit.Days, true) == -9 * 60 && AgendaReminders.Custom(2, AgendaReminders.Unit.Days, true) == 2 * 24 * 60 - 9 * 60
            && AgendaReminders.Custom(29, AgendaReminders.Unit.Days, false) is null && AgendaReminders.Custom(-1, AgendaReminders.Unit.Minutes, false) is null
            && AgendaReminders.Normalize(-1, false) is null && AgendaReminders.Normalize(0, false) == 0 && AgendaReminders.Normalize(-9 * 60, true) == -9 * 60
            && AgendaReminders.Normalize(-24 * 60, true) is null && AgendaReminders.Normalize(AgendaReminders.Largest + 1, false) is null
            && AgendaReminders.Parts(120, false) == (2, AgendaReminders.Unit.Hours) && AgendaReminders.Parts(90, false) == (90, AgendaReminders.Unit.Minutes)
            && AgendaReminders.Parts(2 * 24 * 60 - 9 * 60, true) == (2, AgendaReminders.Unit.Days) && AgendaReminders.Parts(24 * 60, true) is null
            && AgendaReminders.Switched(15, true) == AgendaReminders.DefaultAllDay && AgendaReminders.Switched(-9 * 60, false) == AgendaReminders.DefaultTimed
            && AgendaReminders.Switched(null, true) is null);
    }

    private static void Book(Action<string, bool> check)
    {
        var book = new AgendaBook();
        var item = book.AddEvent("取快递", T("2026-11-22 16:30"), T("2026-11-22 17:00"), false, Now, remind: 15)!;
        var moved = book.UpdateEvent(item.Id, "取快递", T("2026-11-22 18:00"), T("2026-11-22 18:30"), false, null)!;
        var none = book.UpdateEvent(item.Id, "取快递", T("2026-11-22 18:00"), T("2026-11-22 18:30"), false, null, null, null)!;
        var todo = book.AddTodo("给小周回电话", D("2026-11-22"), Now)!;
        var made = book.TodoToEvent(todo.Id, null, T("2026-11-22 19:00"), null, false, remind: 10)!;
        var daily = book.AddEvent("站会", T("2026-11-23 09:30"), T("2026-11-23 10:00"), false, Now, repeat: AgendaRepeat.Daily, remind: 5)!;
        check("Reminders book: tracks RemindAt across updates/clears/conversions, rejects negative timed offsets, and finds series occurrences",
            item.Remind == 15 && item.RemindAt == T("2026-11-22 16:15") && moved.RemindAt == T("2026-11-22 17:45") && none.Remind is null
            && book.AddEvent("会", T("2026-11-23 10:00"), null, false, Now, remind: -30)!.Remind is null
            && made.Remind == 10 && book.EventToTodo(made.Id, D("2026-11-22")) is not null && book.FindEvent(made.Id) is null
            && AgendaReminders.Find(book.FindEvent(daily.Id), T("2026-11-25 09:30")) is { } found && found.RemindAt == T("2026-11-25 09:25")
            && AgendaReminders.Find(book.FindEvent(daily.Id), T("2026-11-25 10:30")) is null && AgendaReminders.Find(book.FindEvent(daily.Id), T("2026-11-22 09:30")) is null);

        var other = new AgendaBook { RemindedTo = T("2026-11-22 14:00") }; other.MergeLoaded(new AgendaData { RemindedTo = T("2026-11-22 13:00") });
        var later = new AgendaBook { RemindedTo = T("2026-11-22 12:00") }; later.MergeLoaded(new AgendaData { RemindedTo = T("2026-11-22 13:00") });
        var loaded = new AgendaBook { RemindedTo = T("2026-11-22 14:00") }; loaded.Load(new AgendaData());
        check("Reminders: MergeLoaded keeps later RemindedTo while Load takes the file value",
            other.RemindedTo == T("2026-11-22 14:00") && later.RemindedTo == T("2026-11-22 13:00") && loaded.RemindedTo is null);
    }

    private static void File(string folder, Action<string, bool> check)
    {
        Directory.CreateDirectory(folder);
        var store = new AgendaStore(folder);
        var book = new AgendaBook();
        book.AddEvent("取快递", T("2026-11-22 16:30"), T("2026-11-22 17:00"), false, Now, remind: 15);
        book.AddEvent("小周生日", T("2026-11-24 00:00"), null, true, Now, remind: -9 * 60);
        book.AddEvent("整理", T("2026-11-22 10:00"), T("2026-11-22 11:00"), false, Now);
        book.RemindedTo = T("2026-11-22 14:20").AddSeconds(5);
        store.Write(book.Snapshot());
        var again = store.Read(Now);
        check("Reminders file: round-trips remind offsets and remindedTo",
            again.State == AgendaReadState.Loaded && again.Data.Events.Select(e => e.Remind).SequenceEqual(new int?[] { 15, -540, null })
            && again.Data.RemindedTo == T("2026-11-22 14:20").AddSeconds(5) && AgendaStore.Serialize(again.Data) == AgendaStore.Serialize(book.Snapshot()));

        const string odd = """
            {
              "format": 1,
              "events": [
                { "id": "a", "title": "会", "start": "2026-11-22T10:00", "end": "2026-11-22T11:00", "remind": "soon" },
                { "id": "b", "title": "会", "start": "2026-11-22T10:00", "end": "2026-11-22T11:00", "remind": -20 },
                { "id": "c", "title": "会", "start": "2026-11-22T10:00", "end": "2026-11-22T11:00", "remind": 10, "repeat": "fortnightly" }
              ]
            }
            """;
        var read = AgendaStore.Parse(odd);
        var written = AgendaStore.Serialize(read);
        check("Reminders file: drops malformed/out-of-range reminders while keeping events and unknown repeat rules",
            read.Events.Count == 3 && read.Events[0].Remind is null && read.Events[1].Remind is null
            && read.Events[2].Remind == 10 && written.Contains("\"repeat\": \"fortnightly\"") && read.RemindedTo is null && !written.Contains("remindedTo"));
    }

    private static void Due(Action<string, bool> check)
    {
        var book = new AgendaBook();
        var parcel = book.AddEvent("取快递", T("2026-11-22 16:30"), T("2026-11-22 17:00"), false, Now, remind: 15)!;
        var plain = book.AddEvent("整理", T("2026-11-22 16:00"), T("2026-11-22 17:00"), false, Now)!;
        var daily = book.AddEvent("站会", T("2026-11-23 09:30"), T("2026-11-23 10:00"), false, Now, repeat: AgendaRepeat.Daily, remind: 0)!;
        book.SkipOccurrence(daily.Id, D("2026-11-24"));
        var birthday = book.AddEvent("小周生日", T("2026-11-25 00:00"), null, true, Now, remind: 24 * 60 - 9 * 60)!;
        var trip = book.AddEvent("出差", T("2026-12-10 08:00"), T("2026-12-12 18:00"), false, Now, remind: 3 * 24 * 60)!;

        var due = AgendaReminders.Due(book.Events, T("2026-11-22 16:00"), T("2026-11-22 16:15"));
        var morning = AgendaReminders.Due(book.Events, T("2026-11-23 00:00"), T("2026-11-26 12:00"));
        check("Reminders Due/Next: half-open (start, end], respects skipped occurrences, all-day 09:00, multi-day leads, and empty list",
            due.Count == 1 && due[0].Event.Id == parcel.Id && due[0].At == T("2026-11-22 16:15") && due.All(d => d.Event.Id != plain.Id)
            && AgendaReminders.Due(book.Events, T("2026-11-22 16:15"), T("2026-11-22 16:20")).Count == 0
            && morning.Where(d => d.Event.Id == daily.Id).Select(d => d.At).SequenceEqual([T("2026-11-23 09:30"), T("2026-11-25 09:30"), T("2026-11-26 09:30")])
            && morning.Select(d => d.At).SequenceEqual(morning.Select(d => d.At).Order())
            && morning.Single(d => d.Event.Id == birthday.Id).At == T("2026-11-24 09:00")
            && AgendaReminders.Due(book.Events, T("2026-12-07 07:00"), T("2026-12-07 09:00")).Any(d => d.Event.Id == trip.Id && d.At == T("2026-12-07 08:00"))
            && AgendaReminders.Next(book.Events, T("2026-11-22 16:15")) == T("2026-11-23 09:30") && AgendaReminders.Next(book.Events, Now) == T("2026-11-22 16:15")
            && AgendaReminders.Next(new AgendaBook().Events, Now) is null);

        // Regression: overlapping repeating all-day occurrences, 4-week lead boundary, and ancient series predating year 1.
        var series = new AgendaBook();
        var allDay = series.AddEvent("Repeated overnight", T("2026-11-22 00:00"), T("2026-11-25 00:00"), true, Now, repeat: AgendaRepeat.Daily, remind: -9 * 60)!;
        series.SkipOccurrence(allDay.Id, D("2026-11-23"));
        series.EndBefore(allDay.Id, D("2026-11-26"));
        var early = series.AddEvent("Four weeks ahead", T("2026-12-20 09:00"), null, false, Now, repeat: AgendaRepeat.Weekly, remind: AgendaReminders.Largest)!;
        var start = T("2026-11-22 09:00");
        var stop = T("2026-11-25 09:00");
        var repeated = AgendaReminders.Due(series.Events, start, stop);
        var ancient = new AgendaBook();
        ancient.AddEvent("Ancient series", DateTime.MinValue.AddHours(9), null, false, Now, repeat: AgendaRepeat.Daily, remind: AgendaReminders.Largest);
        check("Reminders series boundaries: overlapping all-day, 4-week lead boundaries, and DateTime.MinValue series",
            repeated.Select(r => (r.Event.Id, r.At)).SequenceEqual([(allDay.Id, T("2026-11-24 09:00")), (allDay.Id, stop)])
            && AgendaReminders.Next(series.Events, start) == repeated[0].At
            && AgendaReminders.Due(series.Events, start.AddSeconds(-1), start).Any(r => r.Event.Id == early.Id)
            && AgendaReminders.Next(series.Events, stop) == T("2026-11-29 09:00")
            && AgendaReminders.Next(ancient.Events, start) == start.AddDays(1));
    }

    private static void Notice(Action<string, bool> check)
    {
        var book = new AgendaBook();
        var parcel = book.AddEvent("取快递", T("2026-11-22 16:30"), T("2026-11-22 17:00"), false, Now, "菜鸟驿站", remind: 15)!;
        var birthday = book.AddEvent("小周生日", T("2026-11-23 00:00"), null, true, Now, remind: -9 * 60)!;
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        var input = AgendaReminders.Notice(parcel, T("2026-11-22 16:15"), false, zone);
        var allDay = AgendaReminders.Notice(birthday, T("2026-11-22 09:00"), true, zone);
        check("Reminders notice: produces persistent internal notice with timing, open/snooze actions, InstanceKey round-trip, and missed all-day",
            input is { Origin: NoticeOrigin.Internal, AppKey: "brimdeck:agenda", Title: "取快递", Body: "菜鸟驿站", IconRef: "glyph:calendar", Missed: false, Level: NoticeLevel.Persistent }
            && input.Timing is { Kind: NoticeTimeKind.Event, Native: false } timing
            && timing.StartsAt == new DateTimeOffset(T("2026-11-22 16:30"), TimeSpan.FromHours(8)) && NoticeClock.Alerting(timing) && NoticeClock.NextDue(timing) is null
            && input.Actions.Count == 2 && input.Actions[0] is { Key: AgendaReminders.OpenAction, Primary: true } && input.Actions[1].Key == AgendaReminders.SnoozeAction
            && AgendaReminders.Parse(input.InstanceKey) is { } key && key.Id == parcel.Id && key.Start == T("2026-11-22 16:30")
            && AgendaReminders.Parse("windows:x") is null && AgendaReminders.Parse("agenda:abc:soon") is null
            && allDay is { Timing: null, Level: NoticeLevel.Persistent, Missed: true });
    }
}
