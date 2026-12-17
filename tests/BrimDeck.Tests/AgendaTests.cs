using System.Globalization;
using BrimDeck.Core;
using BrimDeck.Core.Agenda;
using BrimDeck.Core.Notices;

// Planner core data (BrimDeck.Core.Agenda) & DatePickerMotion: multi-day/cross-year segments, overlap columns, to-dos, month marks,
// mutations, recurrences, conversions, agenda.json persistence/recovery/migration, calendar layout, and date range picker logic.
static class AgendaTests
{
    private static DateTime T(string text) => DateTime.ParseExact(text, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    private static DateOnly D(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static readonly DateTime Now = T("2026-11-22 14:20");
    private static readonly DateOnly Today = D("2026-11-22");

    public static void Run(string root, Action<string, bool> check)
    {
        string language = Loc.Language;
        try
        {
            Loc.Use(Loc.Chinese);
            Segments(check);
            Columns(check);
            Todos(check);
            Marks(check);
            Changes(check);
            Conversions(check);
            Repeats(Path.Combine(root, "agenda-repeat"), check);
            Files(Path.Combine(root, "agenda"), check);
            CalendarAndPage(check);
            DatePicker(check);
        }
        finally { Loc.Use(language); }
    }

    private static AgendaEvent Event(AgendaBook book, string title, string start, string end, bool allDay = false, int createdMinute = 0)
        => book.AddEvent(title, allDay ? T(start + " 00:00") : T(start), allDay ? T(end + " 00:00") : T(end), allDay, Now.AddMinutes(createdMinute))
            ?? throw new InvalidOperationException("event refused: " + title);

    private static void Segments(Action<string, bool> check)
    {
        var book = new AgendaBook();
        var trip = Event(book, "出差上海", "2026-11-23 20:00", "2026-11-25 12:00");
        var duty = Event(book, "发布值守", "2026-11-23 22:00", "2026-11-24 02:00");
        var birthday = Event(book, "小周生日", "2026-11-24", "2026-11-24", allDay: true);
        Event(book, "站会", "2026-11-24 09:00", "2026-11-24 09:30");
        var late = Event(book, "晚间", "2026-11-22 20:00", "2026-11-23 00:00");

        var first = book.Segments(D("2026-11-23")).Single(s => s.Event == trip);
        var middle = book.Segments(D("2026-11-24")).Single(s => s.Event == trip);
        var last = book.Segments(D("2026-11-25")).Single(s => s.Event == trip);
        var yesterday = book.Segments(D("2026-11-24")).Single(s => s.Event == duty);
        check("Agenda segments: multi-day splits into first/middle(all-day)/last/overnight with accurate DayIndex and excludes outside days",
            first is { AllDay: false, FromEarlier: false, ContinuesLater: true, DayIndex: 1, DayCount: 3 } && first.Start == T("2026-11-23 20:00") && first.End == T("2026-11-24 00:00")
            && middle is { AllDay: true, FromEarlier: true, ContinuesLater: true, DayIndex: 2, DayCount: 3 }
            && last is { AllDay: false, FromEarlier: true, ContinuesLater: false, DayIndex: 3 } && last.Start == T("2026-11-25 00:00") && last.End == T("2026-11-25 12:00")
            && yesterday is { FromEarlier: true, DayCount: 2, AllDay: false } && yesterday.Start == T("2026-11-24 00:00") && yesterday.End == T("2026-11-24 02:00")
            && book.Segments(D("2026-11-26")).Count == 0 && book.Segments(D("2026-11-22")).All(s => s.Event != trip));

        var lateSegment = book.Segments(D("2026-11-22")).Single(s => s.Event == late);
        var tie = new AgendaBook();
        Event(tie, "B", "2026-11-22 10:00", "2026-11-22 12:00", createdMinute: 1);
        Event(tie, "A", "2026-11-22 10:00", "2026-11-22 11:00", createdMinute: 2);
        Event(tie, "C", "2026-11-22 10:00", "2026-11-22 11:00", createdMinute: 0);
        check("Agenda segments: 00:00 end formats as 24:00 without leaking to next day; ordering puts all-day first then start/end/created",
            book.Segments(D("2026-11-23")).All(s => s.Event != late) && late.DayCount == 1
            && !lateSegment.ContinuesLater && AgendaText.Clock(lateSegment.End, lateSegment.Day) == "24:00"
            && book.Segments(D("2026-11-24")).Select(s => s.Event.Title).SequenceEqual(["出差上海", "小周生日", "发布值守", "站会"])
            && tie.Segments(Today).Select(s => s.Event.Title).SequenceEqual(["C", "A", "B"]));

        var span = new AgendaBook();
        var overnight = Event(span, "跨月", "2026-11-30 22:00", "2026-12-01 01:00");
        var year = Event(span, "跨年", "2026-12-31 20:00", "2027-01-02 10:00");
        var holiday = Event(span, "假期", "2026-11-24", "2026-11-26", allDay: true);
        var whole = Event(span, "整天", "2026-11-22 00:00", "2026-11-23 00:00");
        var dec = span.Segments(D("2026-12-01")).Single();
        var ny = span.Segments(D("2027-01-01")).Single(s => s.Event == year);
        check("Agenda segments: cross-month, cross-year, multi-day all-day, and exact 24h timed events",
            dec.Start == T("2026-12-01 00:00") && dec.End == T("2026-12-01 01:00") && overnight.DayCount == 2
            && ny is { AllDay: true, DayIndex: 2, DayCount: 3 } && span.Segments(D("2027-01-02")).Single().End == T("2027-01-02 10:00")
            && holiday.DayCount == 3 && span.Segments(D("2026-11-25")).Single() is { AllDay: true, DayIndex: 2, FromEarlier: true, ContinuesLater: true }
            && span.Segments(D("2026-11-27")).Count == 0 && span.Segments(Today).Single(s => s.Event == whole).AllDay && whole.DayCount == 1);
    }

    private static void Columns(Action<string, bool> check)
    {
        var book = new AgendaBook();
        Event(book, "第四季度产品评审会", "2026-11-24 09:30", "2026-11-24 11:30");
        Event(book, "面试", "2026-11-24 11:00", "2026-11-24 12:00");
        Event(book, "站会", "2026-11-24 09:00", "2026-11-24 09:30");
        Event(book, "设计走查", "2026-11-24 10:30", "2026-11-24 12:30");
        Event(book, "供应商电话", "2026-11-24 10:00", "2026-11-24 11:00");
        Event(book, "和财务核对 10 月报销", "2026-11-24 13:30", "2026-11-24 14:00");
        Event(book, "小周生日", "2026-11-24", "2026-11-24", allDay: true);
        var segments = book.Segments(D("2026-11-24")).Reverse().ToList();
        var placed = AgendaQuery.Columns(segments, TimeSpan.FromMinutes(30));
        (int, int) At(string title) { var p = placed.Single(p => p.Segment.Event.Title == title); return (p.Column, p.Columns); }
        check("Agenda columns: excludes all-day, packs overlapping clusters reusing freed columns, and keeps touching events full width",
            placed.Count == 6 && placed.Select(p => p.Segment).SequenceEqual(segments.Where(s => !s.AllDay))
            && At("第四季度产品评审会") == (0, 3) && At("供应商电话") == (1, 3) && At("设计走查") == (2, 3) && At("面试") == (1, 3)
            && At("站会") == (0, 1) && At("和财务核对 10 月报销") == (0, 1));

        var shortOne = new AgendaBook();
        Event(shortOne, "短", "2026-11-22 09:00", "2026-11-22 09:10");
        Event(shortOne, "后", "2026-11-22 09:20", "2026-11-22 10:00");
        var chain = new AgendaBook();
        Event(chain, "A", "2026-11-22 09:00", "2026-11-22 10:00");
        Event(chain, "B", "2026-11-22 09:30", "2026-11-22 10:30");
        Event(chain, "C", "2026-11-22 10:00", "2026-11-22 11:00");
        var overnight = new AgendaBook();
        Event(overnight, "夜", "2026-11-21 22:00", "2026-11-22 02:00");
        Event(overnight, "早", "2026-11-22 01:00", "2026-11-22 03:00");
        check("Agenda columns: minimum display duration causes side-by-side placement, overlap chains reuse columns, and overnight starts at 00:00",
            AgendaQuery.Columns(shortOne.Segments(Today), TimeSpan.FromMinutes(30)).Select(p => (p.Column, p.Columns)).SequenceEqual([(0, 2), (1, 2)])
            && AgendaQuery.Columns(shortOne.Segments(Today), TimeSpan.Zero).All(p => p.Column == 0 && p.Columns == 1)
            && AgendaQuery.Columns(chain.Segments(Today), TimeSpan.FromMinutes(30)).Select(p => (p.Column, p.Columns)).SequenceEqual([(0, 2), (1, 2), (0, 2)])
            && AgendaQuery.Columns(overnight.Segments(Today), TimeSpan.FromMinutes(30)).Select(p => (p.Column, p.Columns)).SequenceEqual([(0, 2), (1, 2)]));
    }

    private static void Todos(Action<string, bool> check)
    {
        var book = new AgendaBook();
        int minute = 0;
        AgendaTodo Add(string text, string? day) => book.AddTodo(text, day is null ? null : D(day), Now.AddMinutes(minute++))!;
        var mine = Add("今天的", "2026-11-22");
        var leftYesterday = Add("昨天没做完", "2026-11-21");
        var leftEarlier = Add("前天没做完", "2026-11-20");
        var doneYesterday = Add("昨天做完", "2026-11-21"); book.SetDone(doneYesterday.Id, true, T("2026-11-21 18:00"));
        var later = Add("下周的", "2026-11-30");
        var someday = Add("换显示器支架", null);
        var somedayDone = Add("今天做完的长期", null); book.SetDone(somedayDone.Id, true, T("2026-11-22 09:00"));
        var somedayOld = Add("前天做完的长期", null); book.SetDone(somedayOld.Id, true, T("2026-11-20 09:00"));
        var earlierTicked = Add("前天的，今天勾掉", "2026-11-20"); book.SetDone(earlierTicked.Id, true, T("2026-11-22 10:00"));
        var somedayAhead = Add("在后天的页面勾掉的长期", null); book.SetDone(somedayAhead.Id, true, T("2026-11-22 11:30"), D("2026-11-24"));

        var today = book.TodosOf(Today, Today);
        check("Agenda to-dos: scopes daily/past/future lists, shows long-term ticked only on done day, and classifies overdue",
            today.Main.SequenceEqual([mine]) && today.Open == 1 && book.Counts(Today, Today).OpenTodos == 1
            && today.LongTerm.SequenceEqual([someday, book.FindTodo(somedayDone.Id)!])
            && book.TodosOf(D("2026-11-20"), Today).LongTerm.Contains(book.FindTodo(somedayOld.Id)!)
            && !book.TodosOf(D("2026-11-21"), Today).LongTerm.Any(t => t.Id == somedayOld.Id)
            && book.FindTodo(somedayAhead.Id)!.DoneAt == T("2026-11-24 11:30") && !today.LongTerm.Any(t => t.Id == somedayAhead.Id)
            && book.TodosOf(D("2026-11-24"), Today).LongTerm.Any(t => t.Id == somedayAhead.Id)
            && book.TodosOf(D("2026-11-20"), Today).Main.SequenceEqual([leftEarlier, book.FindTodo(earlierTicked.Id)!])
            && book.TodosOf(D("2026-11-30"), Today).Main.SequenceEqual([later])
            && AgendaQuery.Overdue(leftEarlier, Today) && !AgendaQuery.Overdue(book.FindTodo(earlierTicked.Id)!, Today) && !AgendaQuery.Overdue(mine, Today) && !AgendaQuery.Overdue(someday, Today));

        int changes = 0;
        book.Changed += () => changes++;
        check("Agenda to-dos: MoveToToday moves only past unfinished items once and updates today's open count",
            book.MoveToToday(Today) == 2 && changes == 1
            && book.FindTodo(leftYesterday.Id)!.Day == Today && book.FindTodo(leftEarlier.Id)!.Day == Today
            && book.FindTodo(earlierTicked.Id)!.Day == D("2026-11-20")
            && book.MoveToToday(Today) == 0 && changes == 1 && book.Counts(Today, Today).OpenTodos == 3);
    }

    private static void Marks(Action<string, bool> check)
    {
        var book = new AgendaBook();
        Event(book, "出差上海", "2026-11-23 20:00", "2026-11-25 12:00");
        Event(book, "发布值守", "2026-11-23 22:00", "2026-11-24 02:00");
        Event(book, "周会", "2026-11-26 15:00", "2026-11-26 16:00");
        Event(book, "露营", "2026-11-28", "2026-11-29", allDay: true);
        Event(book, "跨月", "2026-11-30 20:00", "2026-12-01 08:00");
        Event(book, "上旬", "2026-11-03 10:00", "2026-11-03 11:00");
        book.AddTodo("五号的", D("2026-11-05"), Now);
        book.AddTodo("十二号的", D("2026-11-12"), Now);
        var done = book.AddTodo("十三号做完", D("2026-11-13"), Now)!; book.SetDone(done.Id, true, Now);
        book.SetNote(D("2026-11-12"), "便签");
        var marks = book.Marks(D("2026-10-26"), 42);
        AgendaDayMark M(string day) => marks.Single(m => m.Day == D(day));
        var week = book.Marks(D("2026-11-24"), 7);
        check("Agenda marks: marks single-day events, open to-dos, notes, merged vs adjacent spans, partial-window spans, and counts",
            marks.Count == 42 && marks[0].Day == D("2026-10-26") && marks[^1].Day == D("2026-12-06")
            && M("2026-11-03") is { Events: true, DayEvents: true } && M("2026-11-23") is { Events: true, DayEvents: false, InSpan: true, SpanStart: true, SpanEnd: false }
            && M("2026-11-24") is { InSpan: true, SpanStart: false, SpanEnd: false } && M("2026-11-25") is { InSpan: true, SpanStart: false, SpanEnd: true }
            && M("2026-11-28").SpanStart && M("2026-11-29").SpanEnd && M("2026-11-30").SpanStart && !M("2026-11-29").SpanStart
            && M("2026-11-05").OpenTodos && !M("2026-11-13").OpenTodos && M("2026-11-12").Note
            && week[0] is { InSpan: true, SpanStart: false }
            && book.Counts(D("2026-11-24"), Today).Events == 2 && book.Counts(D("2026-11-12"), Today) == new AgendaCounts(0, 1, true));

        // Regression: full week of daily events plus daily overnight shift keeps span continuing across both ends.
        var full = new AgendaBook();
        full.AddEvent("Daily appointment", T("2026-10-01 12:00"), null, false, Now, repeat: AgendaRepeat.Daily);
        full.AddEvent("Daily overnight shift", T("2026-10-01 20:00"), T("2026-10-02 08:00"), false, Now, repeat: AgendaRepeat.Daily);
        var middle = full.Marks(D("2026-11-22"), 7);
        check("Agenda marks: daily single-day plus daily overnight series continues spans across the entire week",
            middle.All(mark => mark is { DayEvents: true, Events: true, InSpan: true, SpanStart: false, SpanEnd: false })
            && full.Counts(middle[0].Day, Today).Events == 3);
    }

    private static void Changes(Action<string, bool> check)
    {
        var book = new AgendaBook();
        int changes = 0;
        book.Changed += () => changes++;
        bool refused = book.AddEvent("  ", T("2026-11-22 10:00"), null, false, Now) is null
            && book.AddEvent("会", T("2026-11-22 10:00"), T("2026-11-22 10:00"), false, Now) is null
            && book.AddEvent("会", T("2026-11-22 00:00"), T("2026-11-21 00:00"), true, Now) is null && changes == 0;
        var hour = book.AddEvent(" 周会 ", T("2026-11-22 15:00").AddSeconds(42), null, false, Now, detail: "  ")!;
        bool firstRevision = book.Revision == 1 && changes == 1;
        var allDay = book.AddEvent("假期", T("2026-11-24 13:00"), T("2026-11-25 09:00"), true, Now)!;
        check("Agenda events: rejects invalid inputs, defaults 1h trimmed/minute-truncated, and strips times from all-day",
            refused && firstRevision && hour.Start == T("2026-11-22 15:00") && hour.End == T("2026-11-22 16:00") && hour.Title == "周会" && hour.Detail is null
            && allDay.Start == T("2026-11-24 00:00") && allDay.End == T("2026-11-25 00:00") && allDay.DayCount == 2);

        var source = AgendaSource.From(new Notice { Id = "n1", AppKey = "windows:Microsoft.Outlook", AppName = "Outlook", Title = " 王敏 ", IconRef = "aumid:outlook" });
        var meeting = book.AddEvent("评审", T("2026-11-26 15:00"), T("2026-11-26 16:00"), false, Now, "5 楼", source)!;
        var moved = book.UpdateEvent(meeting.Id, "评审会", T("2026-11-26 16:00"), T("2026-11-26 17:30"), false, "6 楼");
        int before = changes;
        check("Agenda update: preserves id/source/created, rejects invalid edits without raising Changed, and handles no-op/missing",
            source is { NoticeId: "n1", AppKey: "windows:Microsoft.Outlook", AppName: "Outlook", Sender: "王敏", Icon: "aumid:outlook" }
            && moved is { Title: "评审会", Detail: "6 楼" } && moved.Source == source && moved.Created == meeting.Created
            && book.UpdateEvent(meeting.Id, "评审会", T("2026-11-26 18:00"), T("2026-11-26 17:00"), false, null) is null
            && book.UpdateEvent(meeting.Id, "评审会", T("2026-11-26 16:00"), T("2026-11-26 17:30"), false, "6 楼") == moved && changes == before
            && book.UpdateEvent("none", "x", Now, null, false, null) is null);

        var todo = book.AddTodo("回邮件", Today, Now, source: source)!;
        var ticked = book.SetDone(todo.Id, true, T("2026-11-22 15:01"))!;
        var unticked = book.SetDone(todo.Id, false, T("2026-11-22 15:02"))!;
        var removed = book.RemoveEvent(meeting.Id)!;
        check("Agenda to-dos, notes, notice links and restore",
            ticked is { Done: true } && ticked.DoneAt == T("2026-11-22 15:01") && unticked is { Done: false, DoneAt: null, DoneDay: null }
            && book.SetTodoText(todo.Id, " 回复邮件 ")!.Text == "回复邮件" && book.SetTodoText(todo.Id, " ") is null && book.AddTodo(" \n ", Today, Now) is null
            && book.SetTodoDay(todo.Id, null)!.Day is null && book.SetTodoDay(todo.Id, Today)!.Day == Today
            && book.SetNote(Today, "每天就记一段话") && !book.SetNote(Today, "每天就记一段话") && book.SetNote(Today, " \n") && book.Note(Today) is null
            && book.FindEvent(meeting.Id) is null && book.Restore(removed) && !book.Restore(removed)
            && book.FromNotice("n1") is { Any: true, Events.Count: 1, Todos.Count: 1 }
            && book.RemoveFromNotice("n1") == 2 && !book.FromNotice("n1").Any
            && book.RemoveEvent("none") is null && book.RemoveTodo("none") is null);

        var early = new AgendaBook();
        var kept = early.AddTodo("先加的", Today, Now)!;
        early.SetNote(Today, "这里写的");
        var file = new AgendaData();
        file.Todos.Add(new AgendaTodo { Id = kept.Id, Text = "文件里的旧版本", Created = Now });
        file.Todos.Add(new AgendaTodo { Id = "other", Text = "文件里的", Created = Now });
        file.Events.Add(new AgendaEvent { Id = "e", Title = "文件里的日程", Start = T("2026-11-22 09:00"), End = T("2026-11-22 10:00"), Created = Now });
        file.Notes[Today] = "文件里的便签";
        file.Notes[D("2026-11-21")] = "昨天的便签";
        early.MergeLoaded(file);
        check("Agenda MergeLoaded keeps in-memory edits and merges non-conflicting items from disk",
            early.FindTodo(kept.Id)!.Text == "先加的" && early.FindTodo("other") is not null && early.FindEvent("e") is not null
            && early.Note(Today) == "这里写的" && early.Note(D("2026-11-21")) == "昨天的便签");
    }

    private static void Repeats(string folder, Action<string, bool> check)
    {
        var book = new AgendaBook();
        var standUp = book.AddEvent("站会", T("2026-11-23 09:30"), T("2026-11-23 10:00"), false, Now, repeat: AgendaRepeat.Daily)!;
        var weekdays = book.AddEvent("早会", T("2026-11-22 08:00"), T("2026-11-22 08:15"), false, Now, repeat: AgendaRepeat.Weekdays)!;
        var weekly = book.AddEvent("周会", T("2026-11-24 15:00"), T("2026-11-24 16:00"), false, Now, repeat: AgendaRepeat.Weekly)!;
        var monthly = book.AddEvent("月结", T("2027-01-31 10:00"), T("2027-01-31 11:00"), false, Now, repeat: AgendaRepeat.Monthly)!;
        var yearly = book.AddEvent("纪念日", T("2028-02-29 00:00"), T("2028-02-29 00:00"), true, Now, repeat: AgendaRepeat.Yearly)!;
        bool At(AgendaEvent item, string day, string start) => book.Segments(D(day)).Any(s => s.Event.Id == item.Id && s.Start == T(day + " " + start));
        check("Agenda repeats: Daily, Weekdays (skips Sat/Sun), Weekly, Monthly (31st skips short months), Yearly (Feb 29 leap years)",
            At(standUp, "2026-11-23", "09:30") && At(standUp, "2027-03-01", "09:30") && !At(standUp, "2026-11-22", "09:30")
            && At(weekdays, "2026-11-22", "08:00") && At(weekdays, "2026-11-27", "08:00") && !At(weekdays, "2026-11-28", "08:00") && At(weekdays, "2026-11-30", "08:00")
            && At(weekly, "2026-12-01", "15:00") && !At(weekly, "2026-11-25", "15:00")
            && book.Segments(D("2027-02-28")).All(s => s.Event.Id != monthly.Id) && At(monthly, "2027-03-31", "10:00")
            && book.Segments(D("2029-02-28")).All(s => s.Event.Id != yearly.Id) && book.Segments(D("2032-02-29")).Single(s => s.Event.Id == yearly.Id).AllDay);
        foreach (var id in new[] { weekdays.Id, weekly.Id, monthly.Id, yearly.Id }) book.RemoveEvent(id);

        var night = book.AddEvent("值班", T("2026-11-23 22:00"), T("2026-11-24 02:00"), false, Now, repeat: AgendaRepeat.Daily)!;
        var nightParts = book.Segments(D("2026-11-25")).Where(s => s.Event.Id == night.Id).ToList();
        var marks = book.Marks(D("2026-11-16"), 14);
        check("Agenda repeats: daily overnight produces two segments per day after start and continuous span marks",
            nightParts.Count == 2 && nightParts[0] is { FromEarlier: true } && nightParts[1] is { ContinuesLater: true }
            && book.Counts(D("2026-11-25"), Today).Events == 3
            && marks.Where(m => m.Day >= D("2026-11-23")).All(m => m.Events && m.InSpan) && marks.Single(m => m.Day == D("2026-11-23")).SpanStart);
        book.RemoveEvent(night.Id);

        var skipped = book.SkipOccurrence(standUp.Id, D("2026-11-25"))!;
        var ended = book.EndBefore(standUp.Id, D("2026-11-27"))!;
        var moved = book.UpdateEvent(standUp.Id, "站会", T("2026-11-23 09:45"), T("2026-11-23 10:15"), false, null)!;
        bool keptRule = !At(standUp, "2026-11-25", "09:45") && At(standUp, "2026-11-26", "09:45") && !At(standUp, "2026-11-27", "09:45")
            && book.SkipOccurrence(standUp.Id, D("2026-11-20")) is null
            && moved.Repeat == AgendaRepeat.Daily && moved.Until == D("2026-11-26") && moved.Skipped.SequenceEqual([D("2026-11-25")]);
        var once = book.UpdateEvent(standUp.Id, "站会", T("2026-11-23 09:45"), T("2026-11-23 10:15"), false, null, AgendaRepeat.None)!;
        book.UpdateEvent(standUp.Id, "站会", T("2026-11-23 09:45"), T("2026-11-23 10:15"), false, null, AgendaRepeat.Daily);
        bool removedAll = book.EndBefore(standUp.Id, D("2026-11-23")) is null && book.FindEvent(standUp.Id) is null;
        var two = book.AddEvent("培训", T("2026-11-23 14:00"), T("2026-11-23 15:00"), false, Now, repeat: AgendaRepeat.Daily)!;
        book.EndBefore(two.Id, D("2026-11-25")); book.SkipOccurrence(two.Id, D("2026-11-23"));
        bool removedLast = book.SkipOccurrence(two.Id, D("2026-11-24")) is null && book.FindEvent(two.Id) is null;
        var todo = book.AddTodo("周报", Today, Now)!;
        check("Agenda repeats: SkipOccurrence, EndBefore, UpdateEvent preserving rule, clearing repeat, and removing exhausted series",
            skipped.Skipped.SequenceEqual([D("2026-11-25")]) && ended.Until == D("2026-11-26") && keptRule
            && once is { Repeat: AgendaRepeat.None, Until: null, Skipped.Count: 0 } && removedAll && removedLast
            && book.TodoToEvent(todo.Id, null, T("2026-11-27 17:00"), null, false, repeat: AgendaRepeat.Weekly) is { Repeat: AgendaRepeat.Weekly });

        Directory.CreateDirectory(folder);
        var store = new AgendaStore(folder);
        var series = book.AddEvent("站会", T("2026-11-23 09:30"), T("2026-11-23 10:00"), false, Now, repeat: AgendaRepeat.Weekdays)!;
        book.SkipOccurrence(series.Id, D("2026-11-26")); book.SkipOccurrence(series.Id, D("2026-11-24")); book.EndBefore(series.Id, D("2026-12-31"));
        store.Write(book.Snapshot());
        var back = store.Read(Now).Data.Events.Single(item => item.Id == series.Id);
        var unknown = AgendaStore.Parse("""{ "format": 1, "events": [ { "id": "e1", "title": "双周会", "start": "2026-11-23T10:00", "end": "2026-11-23T11:00", "repeat": "biweekly", "until": null, "skipped": [] } ] }""");
        check("Agenda repeats: serializes repeat/until/skipped cleanly and preserves unknown future repeat rules",
            back is { Repeat: AgendaRepeat.Weekdays } && back.Until == D("2026-12-30")
            && back.Skipped.Order().SequenceEqual([D("2026-11-24"), D("2026-11-26")])
            && AgendaStore.Serialize(store.Read(Now).Data) == AgendaStore.Serialize(book.Snapshot())
            && unknown.Events.Single().Repeat == AgendaRepeat.None && AgendaStore.Serialize(unknown).Contains("\"repeat\": \"biweekly\""));
    }

    private static void Conversions(Action<string, bool> check)
    {
        var book = new AgendaBook();
        var source = new AgendaSource { NoticeId = "n9", AppName = "QQ", Sender = "产品群" };
        var todo = book.AddTodo("给小周回更新说明", Today, Now, source: source)!;
        bool refused = book.TodoToEvent(todo.Id, null, T("2026-11-22 15:00"), T("2026-11-22 14:00"), false) is null && book.FindTodo(todo.Id) is not null;
        var item = book.TodoToEvent(todo.Id, null, T("2026-11-22 15:00"), null, false)!;
        bool toEvent = book.FindTodo(todo.Id) is null && item.Id == todo.Id && item.Source == source && item.End == T("2026-11-22 16:00")
            && book.FromNotice("n9").Events.Single() == item && book.FromNotice("n9").Todos.Count == 0;
        var back = book.EventToTodo(item.Id, Today)!;
        bool backToTodo = book.Events.Count == 0 && back.Id == item.Id && back.Day == Today && back.Source == source;
        var allDay = book.TodoToEvent(back.Id, null, T("2026-11-24 00:00"), T("2026-11-25 00:00"), true)!;
        check("Agenda conversions: to-do <-> event preserves id/source/notice link, supports all-day/long-term, and rejects invalid times",
            refused && toEvent && backToTodo
            && allDay is { AllDay: true, DayCount: 2 } && book.EventToTodo(allDay.Id, null)!.Day is null
            && book.TodoToEvent("none", null, Now, null, false) is null && book.EventToTodo("none", Today) is null);
    }

    private static void Files(string folder, Action<string, bool> check)
    {
        Directory.CreateDirectory(folder);
        var store = new AgendaStore(folder);
        bool emptyOk = store.Read(Now) is { State: AgendaReadState.Empty, Writable: true } r && r.Data.Events.Count == 0;

        var book = new AgendaBook();
        book.AddEvent("出差上海", T("2026-11-23 20:00"), T("2026-11-25 12:00"), false, Now, "虹桥", new AgendaSource { NoticeId = "n1", AppKey = "windows:Outlook", AppName = "Outlook", Sender = "王敏" });
        book.AddEvent("小周生日", T("2026-11-24 00:00"), null, true, Now);
        var todo = book.AddTodo("整理宣传视频素材", D("2026-11-30"), Now)!;
        book.SetDone(book.AddTodo("订会议室", Today, Now)!.Id, true, T("2026-11-22 09:15").AddSeconds(7));
        book.SetNote(Today, "第一行\n第二行 \"引号\"");
        store.Write(book.Snapshot());
        var again = store.Read(Now);
        check("Agenda file: atomic write and exact JSON round-trip for events, to-dos, and notes",
            emptyOk && !File.Exists(store.FilePath + ".tmp") && again.State == AgendaReadState.Loaded
            && AgendaStore.Serialize(again.Data) == AgendaStore.Serialize(book.Snapshot())
            && again.Data.Events[0] == book.Events[0] && again.Data.Todos.Single(t => t.Id == todo.Id) == todo && again.Data.Notes[Today] == book.Note(Today));

        const string future = """
            {
              "format": 7,
              "reminders": [ { "at": "2026-11-22T09:00" } ],
              "events": [
                { "id": "e1", "title": "会", "start": "2026-11-22T10:00", "end": "2026-11-22T11:00", "color": "#FF0000",
                  "source": { "notice": "n1", "appName": "Outlook", "avatar": "x.png" } },
                { "id": "e2", "start": "2026-11-22T10:00", "end": "2026-11-22T11:00" },
                { "id": "e3", "title": "坏开始", "start": "明天", "end": "2026-11-22T11:00" },
                { "id": "e4", "title": "倒着", "start": "2026-11-22T12:00", "end": "2026-11-22T11:00" },
                { "id": "e5", "title": "没结束", "start": "2026-11-22T12:00" },
                { "id": "e6", "title": "时区", "start": "2026-11-22T12:00+08:00", "end": "2026-11-22T13:00" },
                { "id": "e1", "title": "重复", "start": "2026-11-22T10:00", "end": "2026-11-22T11:00" },
                { "title": "没有 id", "start": "2026-11-23", "end": "2026-11-23", "allDay": true },
                "不是对象",
              ],
              "todos": [
                { "id": "t1", "text": "好的", "day": "2026-11-22", "priority": 2 },
                { "id": "t2", "text": "坏日期", "day": "11/22" },
                { "id": "t3", "text": "  " },
                { "id": "t4", "text": "长期", "day": null, "done": true }
              ],
              "notes": { "2026-11-22": "便签", "bad": "x", "2026-11-21": "   ", "2026-11-20": 5 }
            }
            """;
        var parsed = AgendaStore.Parse(future);
        var written = AgendaStore.Serialize(parsed);
        var reparsed = new AgendaBook(AgendaStore.Parse(written));
        reparsed.UpdateEvent("e1", "会议", T("2026-11-22 10:00"), T("2026-11-22 11:00"), false, null);
        check("Agenda file: drops malformed items individually and preserves unknown future fields across edits",
            parsed.Events.Count == 2 && parsed.Events[0].Id == "e1" && parsed.Events[1] is { Title: "没有 id", AllDay: true }
            && parsed.Todos.Select(t => t.Id).SequenceEqual(["t1", "t4"]) && parsed.Todos[1] is { Done: true, DoneAt: not null }
            && parsed.Notes.Count == 1 && parsed.Notes[Today] == "便签"
            && written.Contains("\"reminders\"") && written.Contains("\"avatar\": \"x.png\"") && written.Contains("\"priority\": 2")
            && AgendaStore.Serialize(reparsed.Snapshot()).Contains("\"color\": \"#FF0000\""));

        // Migration: legacy due day moves unfinished to-dos to due day and ticked to-dos to done day, and is not re-written.
        var older = AgendaStore.Parse("""
            { "format": 1, "todos": [
              { "id": "a", "text": "长期但有截止", "day": null, "due": "2026-11-30" },
              { "id": "b", "text": "有日期也有截止", "day": "2026-11-18", "due": "2026-11-26" },
              { "id": "c", "text": "已经勾掉", "day": "2026-11-18", "due": "2026-11-26", "done": true, "doneAt": "2026-11-22T10:00" },
              { "id": "d", "text": "没有截止", "day": "2026-11-18" }
            ] }
            """);
        check("Agenda migration: legacy due day converts to to-do day (or done day) and is omitted on save",
            older.Todos.Select(t => t.Day).SequenceEqual([D("2026-11-30"), D("2026-11-26"), Today, D("2026-11-18")])
            && !AgendaStore.Serialize(older).Contains("\"due\""));

        File.WriteAllText(store.FilePath, "{ \"events\": [ { \"id\": ");
        var broken = store.Read(T("2026-11-22 14:20"));
        File.WriteAllText(store.FilePath, "[1, 2]");
        var second = store.Read(T("2026-11-22 14:20"));
        File.WriteAllText(store.FilePath, "{\"events\":[], \"events\":[]}");
        var dupKey = store.Read(T("2026-11-22 14:21"));
        store.Write(book.Snapshot());
        AgendaRead locked;
        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) locked = store.Read(Now);
        check("Agenda file safety: corrupt/duplicate-key files rotate to .broken backups without overwriting; locked files stay untouched",
            broken is { State: AgendaReadState.Recovered, Writable: true, KeptAs: "agenda.broken-20261122-142000.json" }
            && second is { State: AgendaReadState.Recovered, KeptAs: "agenda.broken-20261122-142000-2.json" }
            && dupKey.State == AgendaReadState.Recovered
            && locked is { State: AgendaReadState.Unavailable, Writable: false } && File.Exists(store.FilePath) && store.Read(Now).State == AgendaReadState.Loaded);
    }

    private static void CalendarAndPage(Action<string, bool> check)
    {
        var back = System.Text.Json.JsonSerializer.Deserialize<DeckSettings>(System.Text.Json.JsonSerializer.Serialize(new DeckSettings { AgendaPage = false, AgendaWidth = 900, AgendaView = AgendaView.Note, AgendaBlocks = true, LastPage = DeckPage.Agenda }))!;
        var older = SettingsMigrations.Read("""{"AppVersion":"1.3.0","PageOrder":[5,0,1,2,3,4]}""");
        check("Agenda page settings: enum/opening, round-trip/copy, and pre-Agenda PageOrder migration",
            (int)DeckPage.Agenda == 6 && (int)DefaultDeckPage.Agenda == 8 && DeckPages.Opening(DefaultDeckPage.Agenda) == DeckPage.Agenda
            && !back.AgendaPage && back.AgendaWidth == 900 && back.AgendaView == AgendaView.Note && back.AgendaBlocks && back.Copy().AgendaView == AgendaView.Note
            && older.AgendaPage && older.PageOrder[^1] == DeckPage.Agenda && older.PageOrder[0] == DeckPage.Notices);

        var book = new AgendaBook();
        Event(book, "站会", "2026-11-24 09:00", "2026-11-24 09:30");
        Event(book, "夜里", "2026-11-26 22:00", "2026-11-27 02:00");
        Event(book, "晚饭", "2026-11-28 20:00", "2026-11-28 21:00");
        Event(book, "早班", "2026-12-01 07:30", "2026-12-01 08:00");
        Event(book, "午夜后", "2026-12-02 00:30", "2026-12-02 01:00");
        check("Agenda calendar: week start, panel layout modes, NewEventStart, and OpeningMinute bounds",
            AgendaCalendar.WeekStart(Today) == D("2026-11-16") && AgendaCalendar.FirstShown(2026, 11) == D("2026-10-26")
            && AgendaCalendar.LayoutFor(760, 276) == AgendaLayout.Wide && AgendaCalendar.LayoutFor(460, 230) == AgendaLayout.Narrow && AgendaCalendar.LayoutFor(440, 155) == AgendaLayout.Short
            && AgendaCalendar.NewEventStart(Today, Now) == T("2026-11-22 14:30") && AgendaCalendar.NewEventStart(Today, T("2026-11-22 23:40")) == T("2026-11-22 23:00")
            && AgendaCalendar.NewEventStart(D("2026-11-25"), Now) == T("2026-11-25 09:00")
            && AgendaCalendar.OpeningMinute([]) == 8 * 60 && AgendaCalendar.OpeningMinute(book.Segments(D("2026-11-24"))) == 8 * 60
            && AgendaCalendar.OpeningMinute(book.Segments(D("2026-12-01"))) == 6 * 60 && AgendaCalendar.OpeningMinute(book.Segments(D("2026-11-28"))) == 14 * 60
            && AgendaCalendar.OpeningMinute(book.Segments(D("2026-11-27"))) == 0 && AgendaCalendar.OpeningMinute(book.Segments(D("2026-12-02"))) == 0);
    }

    // Date range picker (DatePickerMotion): calendar grid bounds, marker transitions, range bands, validation, and month direction.
    private static void DatePicker(Action<string, bool> check)
    {
        var october = new DateTime(2026, 10, 1);
        DateTime start = new(2026, 10, 5), end = new(2026, 10, 12);
        check("Date picker grid: Monday-aligned start, cell/row/col mapping, and out-of-grid bounds",
            DatePickerMotion.FirstShown(october) == new DateTime(2026, 9, 28) && DatePickerMotion.FirstShown(new DateTime(2026, 6, 15)) == new DateTime(2026, 6, 1)
            && DatePickerMotion.CellOf(october, new DateTime(2026, 10, 24)) == 26 && DatePickerMotion.Column(26) == 5 && DatePickerMotion.Row(26) == 3
            && DatePickerMotion.CellOf(october, new DateTime(2026, 9, 27)) == -1 && DatePickerMotion.CellOf(october, new DateTime(2026, 11, 8, 15, 0, 0)) == 41 && DatePickerMotion.CellOf(october, new DateTime(2026, 11, 9)) == -1);
        check("Date picker behavior: marker glide/stay/appear/hide, range bands, inverted-range error, and month direction",
            DatePickerMotion.Plan(10, 20, true) == MarkerMove.Glide && DatePickerMotion.Plan(10, 10, true) == MarkerMove.Stay
            && DatePickerMotion.Plan(-1, 12, true) == MarkerMove.Appear && DatePickerMotion.Plan(10, 20, false) == MarkerMove.Appear
            && DatePickerMotion.Plan(10, -1, true) == MarkerMove.Hide
            && DatePickerMotion.Band(new DateTime(2026, 10, 8), start, end) == BandPart.Full
            && DatePickerMotion.Band(start, start, end) == BandPart.Leading && DatePickerMotion.Band(end, start, end) == BandPart.Trailing
            && DatePickerMotion.Band(start, start, start) == BandPart.None && DatePickerMotion.Band(new DateTime(2026, 10, 8), end, start) == BandPart.None
            && DatePickerMotion.ShowsError(end, start) && !DatePickerMotion.ShowsError(start, end) && !DatePickerMotion.ShowsError(start, start.AddHours(5))
            && DatePickerMotion.Direction(october, new DateTime(2026, 11, 3)) == 1 && DatePickerMotion.Direction(october, new DateTime(2025, 12, 1)) == -1
            && DatePickerMotion.Direction(october, new DateTime(2026, 10, 30)) == 0 && DatePickerMotion.Direction(new DateTime(2025, 12, 1), new DateTime(2026, 1, 1)) == 1);
    }
}
