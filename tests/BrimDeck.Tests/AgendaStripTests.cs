using System.Globalization;
using System.Text.Json;
using BrimDeck.Core;
using BrimDeck.Core.Agenda;
using BrimDeck.Core.Notices;

// Planner collapsed strip (AgendaStrip), planner settings/habits (done to-dos, reminder defaults, snooze, notice time extraction), Sunday weeks, and Import.
static class AgendaStripTests
{
    private static DateTime T(string text) => DateTime.ParseExact(text, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    private static DateOnly D(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    // A Sunday.
    private static readonly DateTime Now = T("2026-11-22 14:20");
    private static readonly DateOnly Today = D("2026-11-22");
    private static readonly TimeZoneInfo China = TimeZoneInfo.CreateCustomTimeZone("Test/HabitChina", TimeSpan.FromHours(8), "Test China", "Test China");
    private static readonly DateTimeOffset Sunday = new(2026, 11, 22, 14, 18, 0, TimeSpan.FromHours(8));

    public static void Run(Action<string, bool> check)
    {
        string language = Loc.Language;
        try
        {
            Loc.Use(Loc.Chinese);
            Events(check);
            TodosAndNotes(check);
            Shown(check);
            Clip(check);
            Settings(check);
            CalendarAndImport(check);
            Habits(check);
        }
        finally { Loc.Use(language); }
    }

    private static AgendaEvent Add(AgendaBook book, string title, string start, string end, bool allDay = false, AgendaRepeat repeat = AgendaRepeat.None)
        => book.AddEvent(title, allDay ? T(start + " 00:00") : T(start), allDay ? T(end + " 00:00") : T(end), allDay, Now, repeat: repeat)
            ?? throw new InvalidOperationException("event refused: " + title);

    private static void Events(Action<string, bool> check)
    {
        var book = new AgendaBook();
        Add(book, "整理本周计划", "2026-11-22 10:00", "2026-11-22 11:00");
        Add(book, "和小林对设计稿", "2026-11-22 14:00", "2026-11-22 15:00");
        Add(book, "取快递", "2026-11-22 16:30", "2026-11-22 17:00");
        var running = AgendaStrip.EventAt(book.Events, Now);
        var later = AgendaStrip.EventAt(book.Events, T("2026-11-22 15:10"));
        var soon = AgendaStrip.EventAt(book.Events, T("2026-11-22 16:10"));
        var hour = AgendaStrip.EventAt(book.Events, T("2026-11-22 15:30"));
        check("Strip event: transitions Running -> Later (>1h) -> Soon (<=1h) -> none after last event",
            running is { State: AgendaStripState.Running, Event.Title: "和小林对设计稿" } && Math.Abs(running.Progress - 1.0 / 3) < 1e-9
            && later is { State: AgendaStripState.Later, Event.Title: "取快递" } && AgendaStrip.Time(later, T("2026-11-22 15:10")) == "16:30"
            && soon is { State: AgendaStripState.Soon } && hour is { State: AgendaStripState.Soon }
            && AgendaStrip.EventAt(book.Events, T("2026-11-22 15:29")) is { State: AgendaStripState.Later }
            && AgendaStrip.EventAt(book.Events, T("2026-11-22 17:00")) is null && AgendaStrip.EventAt(book.Events, T("2026-11-23 09:00")) is null);

        Add(book, "Alpha 测试截止", "2026-11-22", "2026-11-22", allDay: true);
        var night = new AgendaBook();
        Add(night, "值守", "2026-11-22 22:00", "2026-11-23 02:00");
        var both = new AgendaBook();
        Add(both, "长会", "2026-11-22 13:00", "2026-11-22 18:00");
        Add(both, "短会", "2026-11-22 14:00", "2026-11-22 14:30");
        var daily = new AgendaBook();
        Add(daily, "站会", "2026-11-20 09:30", "2026-11-20 09:45", repeat: AgendaRepeat.Daily);
        check("Strip event: all-day fallback, overnight running, earliest-ending tie-break, and repeating series",
            AgendaStrip.EventAt(book.Events, T("2026-11-22 17:30")) is { State: AgendaStripState.AllDay, Event.Title: "Alpha 测试截止" }
            && AgendaStrip.EventAt(book.Events, Now) is { State: AgendaStripState.Running }
            && AgendaStrip.EventAt(night.Events, T("2026-11-22 23:00")) is { State: AgendaStripState.Running }
            && AgendaStrip.EventAt(night.Events, T("2026-11-23 01:00")) is { State: AgendaStripState.Running }
            && AgendaStrip.EventAt(both.Events, Now) is { Event.Title: "短会" }
            && AgendaStrip.EventAt(daily.Events, T("2026-11-22 09:00")) is { State: AgendaStripState.Soon } s && s.Event.Start == T("2026-11-22 09:30"));

        check("Strip clock: NextChange ticks per minute for Running/Soon, at 1h boundary for Later, and at midnight when empty",
            AgendaStrip.NextChange(book.Events, Now) == T("2026-11-22 14:21")
            && AgendaStrip.NextChange(book.Events, T("2026-11-22 16:10")) == T("2026-11-22 16:11")
            && AgendaStrip.NextChange(book.Events, T("2026-11-22 15:10")) == T("2026-11-22 15:30")
            && AgendaStrip.NextChange(book.Events, T("2026-11-22 17:30")) == T("2026-11-23 00:00")
            && AgendaStrip.NextChange([], Now) == T("2026-11-23 00:00"));
    }

    private static void TodosAndNotes(Action<string, bool> check)
    {
        var book = new AgendaBook();
        book.AddTodo("交报告", D("2026-11-21"), Now);
        book.AddTodo("交房租", Today, Now);
        book.AddTodo("给小林回邮件", Today, Now);
        var done = book.AddTodo("订周末的车票", Today, Now)!; book.SetDone(done.Id, true, Now);
        book.AddTodo("整理书架", null, Now);
        book.AddTodo("准备周一的演示", D("2026-11-30"), Now);
        var late = new AgendaBook();
        late.AddTodo("写周报", D("2026-11-21"), Now);
        late.AddTodo("交报告", D("2026-11-20"), Now.AddMinutes(1));
        check("Strip to-dos: counts today + overdue excluding done/long-term/future, prefers today's text, else oldest overdue",
            AgendaStrip.TodosAt(book.Todos, Today) is { Open: 3, Overdue: 1, More: 2, Text: "交房租", OverdueDays: 0 }
            && AgendaStrip.TodosAt(late.Todos, Today) is { Open: 2, Overdue: 2, Text: "交报告", OverdueDays: 2, More: 1 }
            && AgendaStrip.TodosAt([], Today) is null && AgendaStrip.TodosAt(book.Todos.Where(t => t.Done), Today) is null);

        var noteBook = new AgendaBook();
        noteBook.SetNote(Today, "下午把周报发给老陈");
        noteBook.SetNote(D("2026-11-21"), "昨天的");
        check("Strip notes: collapses whitespace lines, drops blanks, and exposes today's note only",
            AgendaStrip.NoteOf("  本周重点：\n发版\r\n\n周报 \t体检 ") == "本周重点： 发版 周报 体检"
            && AgendaStrip.NoteOf("  \n ") is null && AgendaStrip.NoteOf(null) is null
            && AgendaStrip.Content(noteBook.Events, noteBook.Todos, noteBook.Notes, Now) is { Note: "下午把周报发给老陈", Event: null, Todos: null });
    }

    private static void Shown(Action<string, bool> check)
    {
        var book = new AgendaBook();
        Add(book, "和小林对设计稿", "2026-11-22 14:00", "2026-11-22 15:00");
        Add(book, "取快递", "2026-11-22 18:30", "2026-11-22 19:00");
        book.AddTodo("交房租", Today, Now);
        book.SetNote(Today, "下午把周报发给老陈");
        AgendaStripContent At(string time) => AgendaStrip.Content(book.Events, book.Todos, book.Notes, T(time));
        static bool Is(IReadOnlyList<AgendaStripKind> shown, params AgendaStripKind[] kinds) => shown.SequenceEqual(kinds);

        bool allMode = Is(AgendaStrip.Shown(At("2026-11-22 14:20"), AgendaStripMode.All, true, true, true), AgendaStripKind.Event, AgendaStripKind.Todo, AgendaStripKind.Note)
            && Is(AgendaStrip.Shown(At("2026-11-22 19:30"), AgendaStripMode.All, true, true, true), AgendaStripKind.Todo, AgendaStripKind.Note)
            && Is(AgendaStrip.Shown(At("2026-11-22 14:20"), AgendaStripMode.All, true, false, true), AgendaStripKind.Event, AgendaStripKind.Note);
        bool autoPriority = Is(AgendaStrip.Shown(At("2026-11-22 14:20"), AgendaStripMode.Auto, true, true, true), AgendaStripKind.Event)
            && Is(AgendaStrip.Shown(At("2026-11-22 17:40"), AgendaStripMode.Auto, true, true, true), AgendaStripKind.Event)
            && Is(AgendaStrip.Shown(At("2026-11-22 15:10"), AgendaStripMode.Auto, true, true, true), AgendaStripKind.Note);
        book.SetNote(Today, null);
        bool autoFallback = Is(AgendaStrip.Shown(At("2026-11-22 15:10"), AgendaStripMode.Auto, true, true, true), AgendaStripKind.Todo)
            && Is(AgendaStrip.Shown(At("2026-11-22 15:10"), AgendaStripMode.Auto, true, false, true), AgendaStripKind.Event)
            && AgendaStrip.Shown(At("2026-11-22 19:30"), AgendaStripMode.Auto, true, false, true).Count == 0;
        book.SetNote(Today, "下午把周报发给老陈");
        var desc = AgendaStrip.Describe(At("2026-11-22 14:20"), [AgendaStripKind.Event, AgendaStripKind.Todo, AgendaStripKind.Note], Now);
        check("Strip visibility: All order, Auto priority (running/soon -> note -> to-do -> later), toggles, and screen-reader summary",
            allMode && autoPriority && autoFallback
            && Is(AgendaStrip.Shown(At("2026-11-22 14:20"), AgendaStripMode.Auto, false, true, true), AgendaStripKind.Note)
            && AgendaStrip.Shown(At("2026-11-22 14:20"), AgendaStripMode.Auto, false, false, false).Count == 0
            && desc.Contains("和小林对设计稿") && desc.Contains("下午把周报发给老陈") && desc.Split('\n').Length == 3);
    }

    private static void Clip(Action<string, bool> check)
    {
        string twenty = "一二三四五六七八九十一二三四五六七八九十", forty = new('a', 40);
        check("Strip clip: CJK=2 / ASCII=1 / surrogate=2 units, exact-40 fit, ellipsis truncation without splitting surrogates or leaving trailing spaces",
            AgendaStrip.Units("abc") == 3 && AgendaStrip.Units("中文") == 4 && AgendaStrip.Units("a中，b") == 6 && AgendaStrip.Units("😀") == 2
            && AgendaStrip.Clip(twenty) == twenty && AgendaStrip.Clip(forty) == forty && AgendaStrip.MaxUnits == 40
            && AgendaStrip.Clip(twenty + "一") == twenty[..19] + "…" && AgendaStrip.Units(AgendaStrip.Clip(twenty + "一")) == 40
            && AgendaStrip.Clip(forty + "a") == new string('a', 38) + "…"
            && AgendaStrip.Clip("a" + twenty) == "a" + twenty[..18] + "…"
            && AgendaStrip.Clip(new string('a', 37) + " bcd") == new string('a', 37) + "…"
            && AgendaStrip.Clip(new string('a', 37) + "😀bc") == new string('a', 37) + "…"
            && AgendaStrip.Clip(new string('a', 36) + "😀bcd") == new string('a', 36) + "😀…"
            && AgendaStrip.Clip(new string('a', 37) + "😀b") == new string('a', 37) + "😀b");
    }

    private static void Settings(Action<string, bool> check)
    {
        var defaults = new DeckSettings();
        check("Planner settings: defaults and ShowsAgenda gating (page, style, kind switches)",
            !defaults.NotchAgenda && !defaults.CapsuleAgenda && defaults.AgendaStripMode == AgendaStripMode.Auto
            && defaults.AgendaWeekStart == AgendaWeekStart.Monday && defaults.AgendaEventMinutes == 60
            && defaults.AgendaRemind(false) == 15 && defaults.AgendaRemind(true) == -9 * 60 && defaults.AgendaSnoozeMinutes == 5
            && defaults.AgendaLeftTodos == AgendaLeftTodos.Stay && defaults.AgendaDoneTodos == AgendaDoneTodos.Stay && defaults.AgendaFromNotices
            && new DeckSettings { NotchAgenda = true }.ShowsAgenda(CompactStyle.Notch) && !new DeckSettings { NotchAgenda = true }.ShowsAgenda(CompactStyle.Line)
            && !new DeckSettings { AgendaPage = false, NotchAgenda = true }.ShowsAgenda(CompactStyle.Notch)
            && !new DeckSettings { CapsuleAgenda = true, AgendaStripEvents = false, AgendaStripTodos = false, AgendaStripNote = false }.ShowsAgenda(CompactStyle.Capsule));

        var odd = new DeckSettings
        {
            AgendaStripMode = (AgendaStripMode)9, AgendaStripEventForm = (AgendaStripEventForm)9, AgendaStripTodoForm = (AgendaStripTodoForm)9, AgendaWeekStart = (AgendaWeekStart)9,
            AgendaEventMinutes = 7, AgendaRemindTimed = -5, AgendaRemindAllDay = AgendaReminders.Largest + 1, AgendaSnoozeMinutes = 99, AgendaLeftTodos = (AgendaLeftTodos)9, AgendaDoneTodos = (AgendaDoneTodos)9
        };
        odd.Normalize();
        var saved = new DeckSettings
        {
            CapsuleAgenda = true, AgendaStripMode = AgendaStripMode.All, AgendaStripNote = false, AgendaStripEventForm = AgendaStripEventForm.Time, AgendaStripTodoForm = AgendaStripTodoForm.Text,
            AgendaWeekStart = AgendaWeekStart.Sunday, AgendaEventMinutes = 30, AgendaRemindTimed = null, AgendaRemindAllDay = 900, AgendaSnoozeMinutes = 15,
            AgendaLeftTodos = AgendaLeftTodos.Move, AgendaDoneTodos = AgendaDoneTodos.Hidden, AgendaFromNotices = false
        };
        var back = SettingsMigrations.Read(JsonSerializer.Serialize(saved));
        var older = SettingsMigrations.Read("""{"AppVersion":"1.3.0","NotchOrder":[4,0,3,1,2]}""");
        check("Planner settings: normalize bounds, round-trip/copy (including null reminder), legacy NotchOrder migration, and profile key partitioning",
            odd is { AgendaStripMode: AgendaStripMode.Auto, AgendaWeekStart: AgendaWeekStart.Monday, AgendaEventMinutes: 60, AgendaRemindTimed: null, AgendaRemindAllDay: null, AgendaSnoozeMinutes: 5 }
            && back is { CapsuleAgenda: true, AgendaStripMode: AgendaStripMode.All, AgendaWeekStart: AgendaWeekStart.Sunday, AgendaEventMinutes: 30, AgendaRemindTimed: null, AgendaRemindAllDay: 900, AgendaSnoozeMinutes: 15, AgendaLeftTodos: AgendaLeftTodos.Move, AgendaDoneTodos: AgendaDoneTodos.Hidden, AgendaFromNotices: false }
            && back.Copy().AgendaDoneTodos == AgendaDoneTodos.Hidden
            && !older.NotchAgenda && older.AgendaRemindTimed == 15 && older.NotchOrder[^2] == CompactPart.Agenda && older.NotchOrder[^1] == CompactPart.Weather
            && (int)CompactPart.Agenda == 9 && CompactParts.Default[^4] == CompactPart.Agenda
            && !Profiles.IsProfileKey(nameof(DeckSettings.AgendaStripMode)) && !Profiles.IsProfileKey(nameof(DeckSettings.AgendaFromNotices))
            && Profiles.IsProfileKey(nameof(DeckSettings.NotchAgenda)) && Profiles.IsProfileKey(nameof(DeckSettings.AgendaPage)));
    }

    private static void CalendarAndImport(Action<string, bool> check)
    {
        check("Planner calendar: Sunday week start, NewEventEnd (including cross-midnight and fallback), and default snooze",
            AgendaCalendar.WeekStart(Today, AgendaWeekStart.Sunday) == Today && AgendaCalendar.WeekStart(D("2026-11-21"), AgendaWeekStart.Sunday) == D("2026-11-15")
            && AgendaCalendar.FirstShown(2026, 11, AgendaWeekStart.Sunday) == D("2026-11-01")
            && AgendaCalendar.Weekdays(AgendaWeekStart.Sunday)[0] == DayOfWeek.Sunday
            && AgendaCalendar.NewEventEnd(T("2026-11-22 14:30"), 30) == T("2026-11-22 15:00") && AgendaCalendar.NewEventEnd(T("2026-11-22 14:30"), 7) == T("2026-11-22 15:30")
            && AgendaCalendar.NewEventEnd(T("2026-11-22 23:00"), 90) == T("2026-11-23 00:30")
            && AgendaReminders.SnoozeChoices.Contains(AgendaReminders.DefaultSnooze));

        var mine = new AgendaBook();
        var shared = Add(mine, "周会", "2026-11-23 10:00", "2026-11-23 11:00");
        var task = mine.AddTodo("交房租", Today, Now)!;
        mine.SetNote(Today, "甲"); mine.SetNote(D("2026-11-20"), "同一段");
        var other = new AgendaBook(mine.Snapshot());
        other.UpdateEvent(shared.Id, "周会（对方改过）", T("2026-11-23 10:00"), T("2026-11-23 12:00"), false, null);
        Add(other, "体检", "2026-11-25 08:00", "2026-11-25 09:00");
        other.AddTodo("买猫粮", null, Now); other.RemoveTodo(task.Id);
        other.SetNote(Today, "乙"); other.SetNote(D("2026-11-24"), "丙");
        int raised = 0; mine.Changed += () => raised++;
        var taken = mine.Import(other.Snapshot());
        var again = mine.Import(other.Snapshot());
        var fresh = new AgendaBook();
        var fullImport = fresh.Import(AgendaStore.Parse(AgendaStore.Serialize(other.Snapshot())));
        check("Import: adds missing items without overwriting local data, appends distinct notes idempotently, and imports full export",
            taken is { Events: 1, Todos: 1, Notes: 2, Any: true } && raised == 1
            && mine.FindEvent(shared.Id) is { Title: "周会" } && mine.FindTodo(task.Id) is not null
            && mine.Note(Today) == "甲\n乙" && mine.Note(D("2026-11-24")) == "丙" && mine.Note(D("2026-11-20")) == "同一段"
            && again is { Any: false } && raised == 1
            && fullImport is { Events: 2, Todos: 1, Notes: 3 } && fresh.FindEvent(shared.Id) is { Title: "周会（对方改过）" });
    }

    // Planner habits: ticked to-do placement, settings-driven reminder defaults, snooze clamping, and notice time-extraction toggle.
    private static void Habits(Action<string, bool> check)
    {
        var book = new AgendaBook();
        var first = book.AddTodo("交房租", Today, Now)!;
        book.AddTodo("给小林回邮件", Today, Now.AddMinutes(1));
        var third = book.AddTodo("订车票", Today, Now.AddMinutes(2))!;
        book.AddTodo("取快递", Today, Now.AddMinutes(3));
        var someday = book.AddTodo("整理书架", null, Now.AddMinutes(4))!;
        book.AddTodo("学吉他", null, Now.AddMinutes(5));
        book.SetDone(first.Id, true, Now); book.SetDone(third.Id, true, Now); book.SetDone(someday.Id, true, Now);
        var todos = book.TodosOf(Today, Today);
        static string Ids(IEnumerable<AgendaTodo> list) => string.Join(",", list.Select(todo => todo.Text));
        var stay = AgendaQuery.Arranged(todos, AgendaDoneTodos.Stay);
        var last = AgendaQuery.Arranged(todos, AgendaDoneTodos.Last);
        var hidden = AgendaQuery.Arranged(todos, AgendaDoneTodos.Hidden);
        check("Planner habits: AgendaDoneTodos (Stay/Last/Hidden) orders main and long-term independently without changing Open count",
            ReferenceEquals(stay, todos) && Ids(last.Main) == "给小林回邮件,取快递,交房租,订车票" && Ids(last.LongTerm) == "学吉他,整理书架"
            && Ids(hidden.Main) == "给小林回邮件,取快递" && Ids(hidden.LongTerm) == "学吉他"
            && last.Open == 2 && hidden.Open == 2);

        var parcel = book.AddEvent("取快递", T("2026-11-22 16:30"), T("2026-11-22 17:00"), false, Now, remind: 15)!;
        check("Planner habits: reminder switches respect custom settings defaults (including null) and snooze validates choices",
            AgendaReminders.Switched(30, true, new DeckSettings { AgendaRemindAllDay = 900 }) == 900
            && AgendaReminders.Switched(-9 * 60, false, new DeckSettings { AgendaRemindTimed = 60 }) == 60
            && AgendaReminders.Switched(15, true, new DeckSettings { AgendaRemindAllDay = null }) is null
            && AgendaReminders.Switched(null, true, new DeckSettings()) is null
            && AgendaReminders.SnoozeChoices.All(m => AgendaReminders.SnoozeMinutes(m) == m) && AgendaReminders.SnoozeMinutes(7) == AgendaReminders.DefaultSnooze
            && AgendaReminders.Notice(parcel, T("2026-11-22 16:15"), false, China, 15).Actions[1].Label.Contains("15"));

        static Notice Made(string title, string body, NoticeTiming? timing = null, bool call = false) => new()
        {
            AppKey = "windows:Outlook", AppName = "Outlook", Title = title, Body = body, CreatedAt = Sunday, ReceivedAt = Sunday, Timing = timing, Call = call
        };
        var meeting = Made("产品群", "周四下午三点开周会");
        var reminder = Made("周会", "会议室 A", new NoticeTiming { Kind = NoticeTimeKind.Event, StartsAt = Sunday.AddDays(1) });
        var time = NoticeAgenda.Read(meeting, China).Times[0];
        var ranged = NoticeAgenda.Read(Made("周会", "周四 15:00-16:30 开周会"), China).Times[0];
        check("Planner habits: findTimes=false skips body/calendar times while keeping codes and ignoring calls/blanks; DetailFor reflects custom duration only on open-ended times",
            NoticeAgenda.Read(meeting, China).Kind == NoticeAgendaKind.Times
            && NoticeAgenda.Read(meeting, China, findTimes: false) is { Kind: NoticeAgendaKind.Text, Times.Count: 0 }
            && NoticeAgenda.Read(reminder, China, findTimes: false).Kind == NoticeAgendaKind.Text
            && NoticeAgenda.Read(Made("GitHub", "你的验证码是 482913，10 分钟内有效"), China, findTimes: false).Kind == NoticeAgendaKind.Code
            && NoticeAgenda.Read(Made("王敏", "明天下午三点开会", call: true), China, findTimes: false).Kind == NoticeAgendaKind.None
            && NoticeAgenda.Read(Made("", " "), China, findTimes: false).Kind == NoticeAgendaKind.None
            && time.DetailFor(30) != time.Detail && time.DetailFor(60) == time.Detail && time.DetailFor(7) == time.Detail
            && ranged.Moment.End is not null && ranged.DetailFor(30) == ranged.Detail);
    }
}
