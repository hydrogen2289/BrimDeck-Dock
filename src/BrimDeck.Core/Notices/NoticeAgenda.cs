using BrimDeck.Core.Agenda;

namespace BrimDeck.Core.Notices;

// What the notices page offers for a notice besides its own buttons: its times to add to the planner, its verification code to
// copy, or nothing but its words, which can become today's to-do. None for an incoming call and for the notices whose time
// BrimDeck keeps itself (an alarm, a timer, a stopwatch, an event sent to be reminded of).
public enum NoticeAgendaKind { None, Times, Code, Text }

// A time the notice can be added to the planner at. FromReminder: the notice is itself a reminder of an event (a calendar
// application's), and this is its start and end rather than a time read from its words.
public sealed record NoticeAgendaTime(NoticeMoment Moment, bool FromReminder)
{
    // The strip's second line: where the time comes from and how long it is taken to last.
    public string Detail => FromReminder ? Loc.T("来自提醒", "From the reminder") : NoticeMoments.Detail(Moment);

    // The same, with a time without an end taken to last eventMinutes (DeckSettings.AgendaEventMinutes): "从正文认出 · 时长按 30 分钟".
    public string DetailFor(int eventMinutes)
    {
        if (FromReminder || Moment.AllDay || Moment.End is not null) return Detail;
        string where = Moment.InTitle ? Loc.T("从标题认出", "From the title") : Loc.T("从正文认出", "From the body");
        string length = AgendaText.Length(AgendaCalendar.EventLengths.Contains(eventMinutes) ? eventMinutes : AgendaCalendar.DefaultEventLength);
        return where + Loc.T($" · 时长按 {length}", $" · {length} assumed");
    }
}

// What was read from one revision of a notice. Times are in the order offered, without the past ones only once Open is asked.
public sealed record NoticeAgendaRead(NoticeAgendaKind Kind, IReadOnlyList<NoticeAgendaTime> Times)
{
    public static readonly NoticeAgendaRead None = new(NoticeAgendaKind.None, []);
}

// An event's title and body taken from a notice (NoticeAgenda.EventText). Confirm: the title is longer than a title should be
// (NoticeAgenda.TitleUnits), so "加入日程" opens the editor with it selected for the user to keep or replace, rather than adding at once.
public sealed record NoticeEventText(string Title, string? Body, bool Confirm);

public static class NoticeAgenda
{
    // The longest title taken as it is, counted as AgendaStrip.Units counts: forty Chinese characters or eighty letters.
    public const int TitleUnits = 80;
    // A timed moment without an end is offered until this long after its start, as NoticeMoments reads one written in the past.
    private static readonly TimeSpan StartGrace = TimeSpan.FromMinutes(10);

    // Reads the notice once per revision (the caller keeps the result): the reminder's own event first, then the times in its words
    // without one at the same moment. zone: the user's time zone, in which the reminder's start becomes wall time.
    // findTimes false (DeckSettings.AgendaFromNotices off): no time is looked for, neither a reminder's own nor one in the words, so
    // a notice that names one is a notice of words, which can still be added by hand; the verification code is found as before.
    public static NoticeAgendaRead Read(Notice notice, TimeZoneInfo zone, bool findTimes = true)
    {
        if (notice.Call) return NoticeAgendaRead.None;
        if (notice.Timing is { } timing && (timing.Native || timing.Kind is NoticeTimeKind.Alarm or NoticeTimeKind.Stopwatch or NoticeTimeKind.Countdown)) return NoticeAgendaRead.None;
        if (VerificationCode.Find(notice.Title, notice.Body) is not null) return new(NoticeAgendaKind.Code, []);
        if (!findTimes) return TodoText(notice).Length > 0 ? new(NoticeAgendaKind.Text, []) : NoticeAgendaRead.None;
        var times = new List<NoticeAgendaTime>();
        if (Reminder(notice.Timing, zone) is { } reminded) times.Add(new(reminded, true));
        foreach (var moment in NoticeMoments.Find(notice.Title, notice.Body, notice.CreatedAt == default ? notice.ReceivedAt : notice.CreatedAt, zone))
        {
            if (times.Count >= NoticeMoments.MaxCount) break;
            if (!times.Any(time => Same(time.Moment, moment))) times.Add(new(moment, false));
        }
        if (times.Count > 0) return new(NoticeAgendaKind.Times, times);
        return TodoText(notice).Length > 0 ? new(NoticeAgendaKind.Text, []) : NoticeAgendaRead.None;
    }

    // The read as it stands at now (local wall time): the times not yet over; with none left, a notice of times is one of words.
    public static NoticeAgendaRead Open(NoticeAgendaRead read, DateTime now)
    {
        if (read.Kind != NoticeAgendaKind.Times) return read;
        var open = read.Times.Where(time => !Over(time.Moment, now)).ToList();
        if (open.Count == read.Times.Count) return read;
        return open.Count > 0 ? new(NoticeAgendaKind.Times, open) : new(NoticeAgendaKind.Text, []);
    }

    // Over: a timed moment once its end has passed (without one, a while after its start); a date once its last day has passed.
    public static bool Over(NoticeMoment moment, DateTime now)
    {
        if (moment.AllDay) return (moment.End ?? moment.Start).Date < now.Date;
        return (moment.End ?? moment.Start + StartGrace) <= now;
    }

    // The times not added yet, given what the notice already added. An event the user moved in the planner no longer has the
    // time it was added at; once the notice added as many items as it offers times, every time counts as added.
    public static IReadOnlyList<NoticeAgendaTime> NotAdded(IReadOnlyList<NoticeAgendaTime> times, AgendaFromNotice added)
    {
        if (added.Events.Count + added.Todos.Count >= times.Count) return [];
        return times.Where(time => Added(time.Moment, added) is null).ToList();
    }

    // The event the notice added at this time, if any.
    public static AgendaEvent? Added(NoticeMoment moment, AgendaFromNotice added)
        => added.Events.FirstOrDefault(item => item.AllDay == moment.AllDay && item.Start == AgendaTime.Minute(moment.Start));

    // What the notice added last (the strip shows it, and its "撤销" takes it away first): an event or a to-do.
    public static (AgendaEvent? Event, AgendaTodo? Todo) Latest(AgendaFromNotice added)
    {
        var item = added.Events.LastOrDefault(); var todo = added.Todos.LastOrDefault();
        if (item is not null && (todo is null || item.Created >= todo.Created)) return (item, null);
        return (null, todo);
    }

    // The title and body of an event added from the notice, by the kind of application it came from (NoticeGlyphs.App); time is the
    // time it is added at, null for a notice whose words named none.
    // - BrimDeck's own mail: the title (who sent it) is left for the source line; the subject, the body's first line, is the title
    //   and the preview the body.
    // - A chat application: the title is who sent it or the group, left for the source line; the message has no parts of its own.
    //   With a time read in it, the title is the sentence the time stands in (Sentence); without one, the message is the title when
    //   it is short enough, else the user chooses (Untitled).
    // - Any other application (a calendar's reminder, Outlook, the system): the notice's title and body.
    // A notice without words of its own is titled with the application's name.
    public static NoticeEventText EventText(Notice notice, NoticeAgendaTime? time)
    {
        string title = notice.Title ?? "", body = notice.Body ?? "";
        if (IsMail(notice))
        {
            int line = body.IndexOf('\n');
            string subject = Line(line < 0 ? body : body[..line]), rest = line < 0 ? "" : body[(line + 1)..].Trim();
            if (subject.Length > 0) return new(AgendaStrip.Clip(subject, TitleUnits), rest.Length > 0 ? rest : null, false);
        }
        bool chat = NoticeGlyphs.App(notice.AppKey, notice.AppName, notice.Origin) == NoticeGlyph.Chat;
        if (!chat && Line(title).Length > 0) return new(AgendaStrip.Clip(Line(title), TitleUnits), body.Trim().Length > 0 ? body.Trim() : null, false);
        if (body.Trim().Length == 0) return new(Line(title).Length > 0 ? AgendaStrip.Clip(Line(title), TitleUnits) : Line(notice.AppName), null, false);
        if (time is { FromReminder: false, Moment: { InTitle: false, Length: > 0 } moment } && moment.Index + moment.Length <= body.Length)
            return Sentence(body, moment.Index, moment.Length);
        return Untitled(body);
    }

    // Words with no title of their own and no time to go by (a chat message without a time, a to-do turned into an event): whole as
    // the title when they fit in TitleUnits; else the title is for the user to choose (Confirm), the first TitleUnits offered, and
    // the body keeps the words whole.
    public static NoticeEventText Untitled(string text)
    {
        string whole = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (AgendaStrip.Units(whole) <= TitleUnits) return new(whole, null, false);
        return new(AgendaStrip.Clip(whole, TitleUnits), text.Trim(), true);
    }

    // A message with a time read at index (length long): the title is the sentence the time stands in, the time left in it, and the
    // body the other sentences in their order. Only punctuation is read, no words of any language, so it works alike in every one:
    // sentences end at a line's end and at 。！？!? (a "." only before a space or the end); the clauses of a sentence are parted by
    // ，,；;：:. Where the time is a clause of its own ("明天下午 3 点，在 5 楼开评审会"), that clause is left out of the title. Taken out of
    // the middle of a clause it would leave the clause broken ("明天 3 点前把稿子发我" read as "明天 3 点" leaves "前把稿子发我"), and
    // mending that takes a list of words for each language. A title longer than TitleUnits is for the user to confirm.
    public static NoticeEventText Sentence(string text, int index, int length)
    {
        int start = index;
        while (start > 0 && !EndsSentence(text, start - 1)) start--;
        int end = index + length;
        while (end < text.Length && !EndsSentence(text, end)) end++;
        // The sentence's own mark goes with it; a line's end does not.
        if (end < text.Length && text[end] != '\n') end++;
        string sentence = text[start..end];
        int from = index - start, to = from + length;
        // The clause the time stands in, and whether it says nothing else.
        int clauseStart = from;
        while (clauseStart > 0 && !PartsClause(sentence[clauseStart - 1])) clauseStart--;
        int clauseEnd = to;
        while (clauseEnd < sentence.Length && !PartsClause(sentence[clauseEnd])) clauseEnd++;
        if (clauseEnd < sentence.Length) clauseEnd++;
        string rest = sentence[..clauseStart] + sentence[clauseEnd..];
        bool alone = Bare(sentence[clauseStart..clauseEnd]) == Bare(sentence[from..to]) && Bare(rest).Length > 0;
        string title = (alone ? rest : sentence).Trim().Trim('，', ',', '；', ';', '：', ':', ' ').TrimEnd('。', '.').Trim();
        title = string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        // The other sentences as they were written; where the two parts met there is a line's end, a space, or nothing after a wide
        // mark ("。").
        string before = text[..start].TrimEnd(), after = text[end..].TrimStart();
        string between = text[before.Length..start] + text[end..(text.Length - after.Length)];
        string gap = before.Length == 0 || after.Length == 0 ? "" : between.Contains('\n') ? "\n" : AgendaStrip.Units(before[^1].ToString()) == 2 ? "" : " ";
        string body = (before + gap + after).Trim();
        return new(title, body.Length > 0 ? body : null, AgendaStrip.Units(title) > TitleUnits);
    }

    private static bool EndsSentence(string text, int at) => text[at] switch
    {
        '\n' or '。' or '！' or '？' or '!' or '?' or '｡' => true,
        '.' => at + 1 >= text.Length || char.IsWhiteSpace(text[at + 1]),
        _ => false
    };

    private static bool PartsClause(char c) => c is '，' or ',' or '；' or ';' or '：' or ':';

    // The letters and figures of a text, without spaces and marks, for telling whether a clause is the time alone.
    private static string Bare(string text) => new(text.Where(char.IsLetterOrDigit).ToArray());

    // The words of a to-do made from the notice, by the kind of application as EventText: the subject of BrimDeck's mail; the
    // message's first line from a chat application (or one without a title); the title from any other. Empty when there is none.
    public static string TodoText(Notice notice)
    {
        string body = Line(notice.Body);
        if (IsMail(notice) && body.Length > 0) return body;
        bool chat = NoticeGlyphs.App(notice.AppKey, notice.AppName, notice.Origin) == NoticeGlyph.Chat;
        string title = Line(notice.Title);
        if (!chat && title.Length > 0) return title;
        return body.Length > 0 ? body : title;
    }

    // BrimDeck's own mail (MailNotices): its title is who sent it, its body the subject and the preview.
    private static bool IsMail(Notice notice) => notice.Origin == NoticeOrigin.Internal && notice.Timing?.Kind == NoticeTimeKind.Mail;

    // The start and end of an event the notice reminds of, as wall time in the zone. Starting and ending at midnight days apart,
    // it is all day, its end the last day itself (as NoticeMoment keeps one).
    private static NoticeMoment? Reminder(NoticeTiming? timing, TimeZoneInfo zone)
    {
        if (timing is not { Kind: NoticeTimeKind.Event, StartsAt: { } starts }) return null;
        var start = AgendaTime.Minute(TimeZoneInfo.ConvertTime(starts, zone).DateTime);
        DateTime? end = timing.EndsAt is { } ends && AgendaTime.Minute(TimeZoneInfo.ConvertTime(ends, zone).DateTime) is var local && local > start ? local : null;
        if (start.TimeOfDay == TimeSpan.Zero && end is { } last && last.TimeOfDay == TimeSpan.Zero)
            return new NoticeMoment(start, last.AddDays(-1) is var final && final > start ? final : null, true, false, 0, 0, "");
        return new NoticeMoment(start, end, false, false, 0, 0, "");
    }

    private static bool Same(NoticeMoment a, NoticeMoment b) => a.AllDay == b.AllDay && AgendaTime.Minute(a.Start) == AgendaTime.Minute(b.Start);

    private static string Line(string? text) => NoticeText.Summary(text ?? "");
}
