using System.Globalization;
using System.Text;
using BrimDeck.Core;
using BrimDeck.Core.Agenda;

// Repeat rules of other calendar applications (AgendaRule) and times changed alone there (AgendaChange): shown, reminded,
// deleted one at a time or from a day on, and written back.
static class AgendaRuleTests
{
    private static DateTime T(string text) => DateTime.ParseExact(text, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    private static DateOnly D(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static readonly DateTime UtcNow = T("2026-12-09 02:30");
    private static readonly TimeZoneInfo China = TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r\n"));

    public static void Run(Action<string, bool> check)
    {
        var language = Loc.Language;
        try
        {
            Loc.Use(Loc.Chinese);
            Rules(check);
            Words(check);
            Files(check);
        }
        finally { Loc.Use(language); }
    }

    // The days of the times of a series from first that start on any day from first to last.
    private static List<DateOnly> Days(string rule, string first, string last)
    {
        var parsed = AgendaRule.Parse(rule)!.Value.Rule;
        var item = AgendaBook.Shape("r", "r", D(first).ToDateTime(new TimeOnly(9, 0)), D(first).ToDateTime(new TimeOnly(10, 0)), false, null, null, T("2026-12-01 00:00"), rule: parsed)!;
        return item.Occurrences(D(first), D(last)).Select(time => time.FirstDay).ToList();
    }

    private static void Rules(Action<string, bool> check)
    {
        check("Agenda rules: every other week on Monday and Wednesday, the second Tuesday, the last weekday, the last day, the second Sunday of March",
            Days("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE", "2026-12-07", "2026-12-31").SequenceEqual([D("2026-12-07"), D("2026-12-09"), D("2026-12-21"), D("2026-12-23")])
            && Days("FREQ=MONTHLY;BYDAY=2TU", "2026-12-08", "2027-02-28").SequenceEqual([D("2026-12-08"), D("2027-01-12"), D("2027-02-09")])
            && Days("FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1", "2026-12-31", "2027-02-28").SequenceEqual([D("2026-12-31"), D("2027-01-29"), D("2027-02-26")])
            && Days("FREQ=MONTHLY;BYMONTHDAY=-1", "2026-11-30", "2027-02-28").SequenceEqual([D("2026-11-30"), D("2026-12-31"), D("2027-01-31"), D("2027-02-28")])
            && Days("FREQ=YEARLY;BYMONTH=3;BYDAY=2SU", "2027-03-14", "2028-12-31").SequenceEqual([D("2027-03-14"), D("2028-03-12")])
            && Days("FREQ=DAILY;INTERVAL=3", "2026-12-01", "2026-12-10").SequenceEqual([D("2026-12-01"), D("2026-12-04"), D("2026-12-07"), D("2026-12-10")]));

        var counted = AgendaRule.Parse("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE;COUNT=3")!.Value;
        check("Agenda rules: COUNT gives the last day, parts the planner cannot follow are not read as a rule",
            counted.Count == 3 && counted.Rule.CountedUntil(D("2026-12-07"), 3) == D("2026-12-21") && counted.Rule.Text == "FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE"
            && AgendaRule.Parse("FREQ=YEARLY;BYWEEKNO=1") is null && AgendaRule.Parse("FREQ=HOURLY") is null && AgendaRule.Parse("FREQ=WEEKLY;BYDAY=2MO") is null
            && AgendaRule.Parse("FREQ=DAILY;COUNT=2;UNTIL=20261231") is null && AgendaRule.Parse("FREQ=DAILY;INTERVAL=0") is null);
    }

    private static string Says(string rule, string first) => AgendaText.Rule(AgendaRule.Parse(rule)!.Value.Rule, D(first));

    private static void Words(Action<string, bool> check)
    {
        bool chinese = Says("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE,FR", "2026-12-07") == "每两周的周一、三、五"
            && Says("FREQ=WEEKLY;BYDAY=WE,MO", "2026-12-07") == "每周一、三"
            && Says("FREQ=MONTHLY;BYDAY=2TU", "2026-12-08") == "每月第二个周二"
            && Says("FREQ=MONTHLY;BYDAY=-1FR", "2026-12-25") == "每月最后一个周五"
            && Says("FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1", "2026-12-31") == "每月最后一个工作日"
            && Says("FREQ=MONTHLY;BYMONTHDAY=1,15", "2026-12-01") == "每月 1、15 日"
            && Says("FREQ=MONTHLY;BYMONTHDAY=-1", "2026-11-30") == "每月最后一天"
            && Says("FREQ=MONTHLY;INTERVAL=3", "2026-12-08") == "每 3 个月的 8 日"
            && Says("FREQ=YEARLY;BYMONTH=3;BYDAY=2SU", "2027-03-14") == "每年 3月第二个周日"
            && Says("FREQ=DAILY;INTERVAL=2", "2026-12-08") == "每两天"
            && Says("FREQ=MONTHLY;BYMONTHDAY=1;BYSETPOS=1;BYDAY=MO", "2026-12-08") == "按自定义规则重复";
        Loc.Use(Loc.English);
        bool english = Says("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE", "2026-12-07") == "Every 2 weeks on Mon, Wed"
            && Says("FREQ=MONTHLY;BYDAY=2TU", "2026-12-08") == "Monthly on the 2nd Tue"
            && Says("FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1", "2026-12-31") == "Monthly on the last weekday"
            && Says("FREQ=YEARLY;BYMONTH=3;BYDAY=2SU", "2027-03-14") == "Yearly on the 2nd Sun of Mar";
        Loc.Use(Loc.Chinese);
        check("Agenda rules: the row says how a rule of another application repeats", chinese && english);
    }

    // A monthly series on the second Tuesday, with 12 January deleted alone and 9 February moved to 10 February 14:00.
    private const string Monthly = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Other//Calendar//EN
        BEGIN:VEVENT
        UID:monthly@example.com
        DTSTART:20261208T100000
        DTEND:20261208T110000
        RRULE:FREQ=MONTHLY;BYDAY=2TU;COUNT=6
        EXDATE:20270112T100000
        SUMMARY:月度复盘
        BEGIN:VALARM
        ACTION:DISPLAY
        TRIGGER:-PT15M
        END:VALARM
        END:VEVENT
        BEGIN:VEVENT
        UID:monthly@example.com
        RECURRENCE-ID:20270209T100000
        DTSTART:20270210T140000
        DTEND:20270210T153000
        SUMMARY:月度复盘（改到周三）
        END:VEVENT
        BEGIN:VEVENT
        UID:monthly@example.com
        RECURRENCE-ID:20270309T100000
        STATUS:CANCELLED
        DTSTART:20270309T100000
        DTEND:20270309T110000
        END:VEVENT
        END:VCALENDAR
        """;

    private static void Files(Action<string, bool> check)
    {
        var bytes = Bytes(Monthly);
        var read = AgendaIcsItems.Read(bytes, China, "f")!.Event!;
        var times = read.Occurrences(D("2026-12-01"), D("2027-06-30")).ToList();
        // Six times by COUNT: 8 Dec, 12 Jan (deleted), 9 Feb (moved to the 10th), 9 Mar (cancelled), 13 Apr, 11 May.
        bool shown = read is { Repeat: AgendaRepeat.None, Rule.Text: "FREQ=MONTHLY;BYDAY=2TU" } && read.Until == D("2027-05-11")
            && times.Select(time => time.Start).SequenceEqual([T("2026-12-08 10:00"), T("2027-02-10 14:00"), T("2027-04-13 10:00"), T("2027-05-11 10:00")])
            && times[1] is { Title: "月度复盘（改到周三）", Remind: 15, Rule: not null } && times[1].End == T("2027-02-10 15:30")
            && read.Skipped.Order().SequenceEqual([D("2027-01-12"), D("2027-03-09")])
            && AgendaQuery.Counts(new AgendaData { Events = { read } }, D("2027-02-09"), D("2026-12-09")).Events == 0
            && AgendaQuery.Counts(new AgendaData { Events = { read } }, D("2027-02-10"), D("2026-12-09")).Events == 1
            && AgendaQuery.Segments([read], D("2027-02-10")).Single().Event.Title == "月度复盘（改到周三）";
        var due = AgendaReminders.Due([read], T("2027-02-01 00:00"), T("2027-02-28 00:00"));
        bool reminded = due.Count == 1 && due[0].At == T("2027-02-10 13:45") && AgendaReminders.Find(read, T("2027-02-10 14:00"))?.Title == "月度复盘（改到周三）";

        // The index keeps the rule and the changed time.
        var indexed = AgendaStore.Event(AgendaStore.Node(read))!;
        bool index = indexed.Rule?.Text == read.Rule!.Text && indexed.Until == read.Until && indexed.Changes.SequenceEqual(read.Changes)
            && indexed.Occurrences(D("2026-12-01"), D("2027-06-30")).Select(time => time.Start).SequenceEqual(times.Select(time => time.Start));

        // Editing the series keeps its rule and the time changed alone, as they were written.
        var book = new AgendaBook(new AgendaData { Events = { read } });
        var renamed = book.UpdateEvent(read.Id, "月度复盘会", read.Start, read.End, false, null, AgendaRepeat.None, 15)!;
        var written = AgendaIcsItems.Write(AgendaFileItem.Of(renamed), bytes, China, UtcNow);
        bool edited = renamed.Rule == read.Rule && renamed.Changes.SequenceEqual(read.Changes)
            && written.Contains("RRULE:FREQ=MONTHLY;BYDAY=2TU;COUNT=6\r\n") && written.Contains("RECURRENCE-ID:20270209T100000\r\n")
            && written.Contains("SUMMARY:月度复盘（改到周三）\r\n") && written.Contains("SUMMARY:月度复盘会\r\n");

        // Deleting the moved time alone skips the day it was due on and removes its change from the file.
        var skipped = book.SkipOccurrence(read.Id, D("2027-02-10"))!;
        var afterSkip = AgendaIcsItems.Write(AgendaFileItem.Of(skipped), Bytes(written), China, UtcNow);
        bool skip = skipped.Skipped.Contains(D("2027-02-09")) && skipped.Changes.Count == 0 && !afterSkip.Contains("RECURRENCE-ID:20270209")
            && afterSkip.Contains("EXDATE:20270209T100000\r\n") && afterSkip.Contains("RRULE:FREQ=MONTHLY;BYDAY=2TU;COUNT=6\r\n")
            && AgendaIcsItems.Read(Bytes(afterSkip), China, "f")!.Event!.Occurrences(D("2027-02-01"), D("2027-02-28")).Count() == 0;

        // Deleting from 13 April on ends the rule there: UNTIL takes COUNT's place, the rule's parts stay.
        var ended = book.EndBefore(read.Id, D("2027-04-13"))!;
        var afterEnd = AgendaIcsItems.Write(AgendaFileItem.Of(ended), Bytes(afterSkip), China, UtcNow);
        var again = AgendaIcsItems.Read(Bytes(afterEnd), China, "f")!.Event!;
        bool end = ended.Until == D("2027-04-12") && afterEnd.Contains("RRULE:FREQ=MONTHLY;BYDAY=2TU;UNTIL=20270412T235959\r\n") && !afterEnd.Contains("COUNT=")
            && again.Occurrences(D("2026-12-01"), D("2027-12-31")).Select(time => time.FirstDay).SequenceEqual([D("2026-12-08")]);

        // Export and import keep the rule and the changed time, as a RECURRENCE-ID of its own.
        var exported = AgendaIcsItems.Export(new AgendaData { Events = { read } }, China, UtcNow);
        var imported = AgendaIcsItems.Import(Encoding.UTF8.GetBytes(exported), China).Events.Single();
        bool export = exported.Contains("RRULE:FREQ=MONTHLY;BYDAY=2TU;UNTIL=20270511T235959\r\n") && exported.Contains("RECURRENCE-ID:20270209T100000\r\n")
            && imported.Rule?.Text == read.Rule.Text && imported.Until == read.Until && imported.Changes.SequenceEqual(read.Changes)
            && imported.Skipped.Order().SequenceEqual(read.Skipped.Order());

        check("Agenda rules: a rule of another application and its times changed alone show, remind, keep through the index, edits, deletions and export",
            shown && reminded && index && edited && skip && end && export);
    }
}
