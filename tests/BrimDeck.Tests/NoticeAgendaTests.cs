using BrimDeck.Core;
using BrimDeck.Core.Agenda;
using BrimDeck.Core.Notices;

// What the notices page offers for a notice (NoticeAgenda): kinds, reminder priority, expiry, added tracking, and event/todo text.
internal static class NoticeAgendaTests
{
    private static readonly TimeZoneInfo China = TimeZoneInfo.CreateCustomTimeZone("Test/AgendaChina", TimeSpan.FromHours(8), "Test China", "Test China");
    private static readonly DateTimeOffset Sunday = new(2026, 11, 22, 14, 18, 0, TimeSpan.FromHours(8));
    private static readonly DateTime Now = new(2026, 11, 22, 14, 20, 0);

    private static Notice Made(string title, string body, NoticeTiming? timing = null, bool call = false) => new()
    {
        AppKey = "windows:Outlook", AppName = "Outlook", Title = title, Body = body, CreatedAt = Sunday, ReceivedAt = Sunday, Timing = timing, Call = call
    };

    public static void Run(Action<string, bool> check)
    {
        string language = Loc.Language;
        Loc.Use(Loc.Chinese);
        try { Checks(check); }
        finally { Loc.Use(language); }
    }

    private static void Checks(Action<string, bool> check)
    {
        var meeting = Made("周会改到周四下午三点", "王敏：会议室改到 5 楼，请确认能否参加。");
        var read = NoticeAgenda.Read(meeting, China);
        check("Notice agenda: classifies Times, Code, Text, and skips empty/call/timer/native-event notices",
            read is { Kind: NoticeAgendaKind.Times, Times: [{ FromReminder: false, Moment.Start: var s }] } && s == new DateTime(2026, 11, 26, 15, 0, 0)
            && NoticeAgenda.Read(Made("GitHub", "你的验证码是 482913，10 分钟内有效"), China) is { Kind: NoticeAgendaKind.Code, Times.Count: 0 }
            && NoticeAgenda.Read(Made("产品群", "小周：好的，更新说明我来写"), China).Kind == NoticeAgendaKind.Text
            && NoticeAgenda.Read(Made("记得交周报", ""), China).Kind == NoticeAgendaKind.Text
            && NoticeAgenda.Read(Made("", " "), China).Kind == NoticeAgendaKind.None
            && NoticeAgenda.Read(Made("王敏", "明天下午三点开会", call: true), China).Kind == NoticeAgendaKind.None
            && new[] { NoticeTimeKind.Alarm, NoticeTimeKind.Stopwatch, NoticeTimeKind.Countdown }.All(k => NoticeAgenda.Read(Made("闹钟", "明天下午三点", new NoticeTiming { Kind = k, StartsAt = Sunday }), China).Kind == NoticeAgendaKind.None)
            && NoticeAgenda.Read(Made("站会", "明天上午十点", new NoticeTiming { Kind = NoticeTimeKind.Event, StartsAt = Sunday.AddDays(1), Native = true }), China).Kind == NoticeAgendaKind.None);

        var reminder = Made("评审会", "周四下午三点 · 3 号会议室", new NoticeTiming { Kind = NoticeTimeKind.Event, StartsAt = new DateTimeOffset(2026, 11, 26, 7, 0, 0, TimeSpan.Zero), EndsAt = new DateTimeOffset(2026, 11, 26, 8, 30, 0, TimeSpan.Zero) });
        var other = Made("评审会", "周五上午十点", new NoticeTiming { Kind = NoticeTimeKind.Event, StartsAt = new DateTimeOffset(2026, 11, 26, 7, 0, 0, TimeSpan.Zero) });
        var allDay = Made("年假", "", new NoticeTiming { Kind = NoticeTimeKind.Event, StartsAt = new DateTimeOffset(2026, 11, 25, 16, 0, 0, TimeSpan.Zero), EndsAt = new DateTimeOffset(2026, 11, 27, 16, 0, 0, TimeSpan.Zero) });
        var oneDay = Made("年假", "", new NoticeTiming { Kind = NoticeTimeKind.Event, StartsAt = new DateTimeOffset(2026, 11, 25, 16, 0, 0, TimeSpan.Zero), EndsAt = new DateTimeOffset(2026, 11, 26, 16, 0, 0, TimeSpan.Zero) });
        check("Notice agenda: puts reminder event first in wall time, dedups same text moment, and detects all-day spans",
            NoticeAgenda.Read(reminder, China).Times is [{ FromReminder: true, Moment: { AllDay: false } m1 }] && m1.Start == new DateTime(2026, 11, 26, 15, 0, 0) && m1.End == new DateTime(2026, 11, 26, 16, 30, 0)
            && NoticeAgenda.Read(other, China).Times is [{ FromReminder: true }, { FromReminder: false, Moment.Start: var s2 }] && s2 == new DateTime(2026, 11, 27, 10, 0, 0)
            && NoticeAgenda.Read(allDay, China).Times is [{ Moment: { AllDay: true } w }] && w.Start == new DateTime(2026, 11, 26) && w.End == new DateTime(2026, 11, 27)
            && NoticeAgenda.Read(oneDay, China).Times is [{ Moment: { AllDay: true, End: null } }]);

        var soonRead = NoticeAgenda.Read(Made("站会", "今天下午三点开站会"), China);
        var ranged = new NoticeMoment(new DateTime(2026, 11, 22, 15, 0, 0), new DateTime(2026, 11, 22, 17, 0, 0), false, false, 0, 0, "");
        var days = new NoticeMoment(new DateTime(2026, 11, 22), new DateTime(2026, 11, 23), true, false, 0, 0, "");
        check("Notice agenda: Open/Over enforces 10-minute grace window, range end, and all-day end",
            NoticeAgenda.Open(soonRead, new DateTime(2026, 11, 22, 15, 9, 0)).Times.Count == 1
            && NoticeAgenda.Open(soonRead, new DateTime(2026, 11, 22, 15, 10, 0)) is { Kind: NoticeAgendaKind.Text, Times.Count: 0 }
            && !NoticeAgenda.Over(ranged, new DateTime(2026, 11, 22, 16, 59, 0)) && NoticeAgenda.Over(ranged, new DateTime(2026, 11, 22, 17, 0, 0))
            && !NoticeAgenda.Over(days, new DateTime(2026, 11, 23, 23, 59, 0)) && NoticeAgenda.Over(days, new DateTime(2026, 11, 24)));

        var book = new AgendaBook();
        var two = Made("评审时间", "周四下午三点或者周五上午十点");
        var both = NoticeAgenda.Read(two, China).Times;
        var added = book.AddEvent(NoticeAgenda.EventText(two, both[0]).Title, both[0].Moment.Start, both[0].Moment.End, both[0].Moment.AllDay, Now, source: AgendaSource.From(two));
        var from = book.FromNotice(two.Id);
        bool firstAdded = both.Count == 2 && NoticeAgenda.Added(both[0].Moment, from)?.Id == added?.Id && NoticeAgenda.NotAdded(both, from) is [var left] && left == both[1];
        book.UpdateEvent(added!.Id, added.Title, new DateTime(2026, 11, 28, 9, 0, 0), null, false, null);
        bool movedReopens = NoticeAgenda.NotAdded(both, book.FromNotice(two.Id)).Count == 2;
        book.AddTodo("记一下", new DateOnly(2026, 11, 22), Now.AddMinutes(1), source: AgendaSource.From(two));
        check("Notice agenda: tracks added events/todos per notice and resolves Latest",
            firstAdded && movedReopens && NoticeAgenda.NotAdded(both, book.FromNotice(two.Id)).Count == 0
            && NoticeAgenda.Latest(book.FromNotice(two.Id)) is { Event: null, Todo.Text: "记一下" }
            && NoticeAgenda.Latest(book.FromNotice("none")) is { Event: null, Todo: null });

        var untitled = Made("", "周四下午三点开周会");
        var longTitle = NoticeAgenda.EventText(Made(new string('长', 60), ""), read.Times[0]);
        var mail = new Notice { AppKey = "brimdeck:mail", AppName = "邮箱", Origin = NoticeOrigin.Internal, Title = "王敏", Body = "下周二 14:00 版本规划会\n议程：通知识别。", CreatedAt = Sunday, ReceivedAt = Sunday, Timing = new NoticeTiming { Kind = NoticeTimeKind.Mail } };
        check("Notice agenda: extracts EventText and TodoText for standard apps and mail",
            NoticeAgenda.EventText(meeting, read.Times[0]) == new NoticeEventText("周会改到周四下午三点", "王敏：会议室改到 5 楼，请确认能否参加。", false)
            && NoticeAgenda.EventText(untitled, NoticeAgenda.Read(untitled, China).Times[0]) is { Title: "周四下午三点开周会", Body: null, Confirm: false }
            && NoticeAgenda.EventText(Made("", ""), read.Times[0]).Title == "Outlook"
            && longTitle.Title.EndsWith('…') && AgendaStrip.Units(longTitle.Title) <= NoticeAgenda.TitleUnits && !longTitle.Confirm
            && NoticeAgenda.EventText(mail, null) == new NoticeEventText("下周二 14:00 版本规划会", "议程：通知识别。", false)
            && NoticeAgenda.TodoText(mail) == "下周二 14:00 版本规划会" && NoticeAgenda.TodoText(meeting) == "周会改到周四下午三点");

        Notice Chat(string body, string app = "QQ") => new() { AppKey = "windows:" + app, AppName = app, Title = "小周", Body = body, CreatedAt = Sunday, ReceivedAt = Sunday };
        NoticeEventText Read(Notice notice) => NoticeAgenda.EventText(notice, NoticeAgenda.Read(notice, China).Times[0]);
        var longSentence = Read(Chat("小周：周四下午三点在 5 楼大会议室开评审会，请各位把各自负责部分的修改记录和还没有解决的问题整理好带过来"));
        check("Notice agenda: extracts chat sentence around moment in Chinese/English, strips time clauses, and flags long titles for confirm",
            Read(Chat("稿子我改完了。周五上午 10 点发给小林确认。确认后我再上传。")) == new NoticeEventText("周五上午 10 点发给小林确认", "稿子我改完了。确认后我再上传。", false)
            && Read(Chat("周六晚上，回家吃饭", "WeChat")) == new NoticeEventText("回家吃饭", null, false)
            && Read(Chat("Can we do lunch tomorrow at noon? I found a new place near the office.", "Teams")) == new NoticeEventText("Can we do lunch tomorrow at noon?", "I found a new place near the office.", false)
            && NoticeAgenda.Sentence("v1.2 发布在 3 点\n记得看", 9, 3) == new NoticeEventText("v1.2 发布在 3 点", "记得看", false)
            && longSentence is { Confirm: true, Body: null }
            && NoticeAgenda.EventText(Chat("好的，更新说明我来写"), null) == new NoticeEventText("好的，更新说明我来写", null, false)
            && NoticeAgenda.Untitled(new string('字', 50)) is { Confirm: true, Body.Length: 50 }
            && NoticeAgenda.TodoText(Chat("  小周：好的，   更新说明我来写\n第二行")) == "小周：好的， 更新说明我来写");
    }
}
