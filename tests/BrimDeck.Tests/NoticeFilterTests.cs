using BrimDeck.Core;
using BrimDeck.Core.Notices;

// The notices page's source filter, search, page focus, toolbar fit, search mark contrast, and incremental RowBatches.
internal static class NoticeFilterTests
{
    public static void Run(Action<string, bool> check)
    {
        Families(check);
        Matching(check);
        Hits(check);
        ListingAndFocus(check);
        FitAndMarks(check);
        Batches(check);
    }

    private static Notice Windows(string appId, string app, string title = "", string body = "") => new()
    {
        Origin = NoticeOrigin.Windows, AppId = appId, AppKey = NoticeKeys.Windows(appId), AppName = app, Title = title, Body = body, ReceivedAt = DateTimeOffset.Now
    };

    private static void Families(Action<string, bool> check)
    {
        var done = new Notice { Origin = NoticeOrigin.Cli, AppKey = "cli:Claude Code", AppName = "Claude Code", ReplaceKey = "agent-done:claude:s1", Title = "Done" };
        var ask = new Notice { Origin = NoticeOrigin.Cli, AppKey = "cli:Codex", AppName = "Codex", ReplaceKey = "agent:codex:s2", Title = "Run" };
        var wsl = new Notice { Origin = NoticeOrigin.Wsl, AppKey = "wsl:Ubuntu:Claude Code", AppName = "Claude Code", ReplaceKey = "agent:claude:s3" };
        var mailbox = new Notice { Origin = NoticeOrigin.Internal, AppKey = new BrimDeck.Core.Mail.MailAccount().AppKey, AppName = "QQ 邮箱" };
        var webMail = Windows("Chrome", "Gmail · Chrome"); webMail.Timing = new NoticeTiming { Kind = NoticeTimeKind.Mail };
        var reminder = Windows("Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows", "Outlook"); reminder.Timing = new NoticeTiming { Kind = NoticeTimeKind.Event };
        check("Filter: classifies Agents (hooks only; a tool's own Windows notification is an app's), Mail (mailbox + webmail, not calendar reminders), and Apps",
            NoticeFamilies.Of(done) == NoticeFamily.Agents && NoticeFamilies.Of(ask) == NoticeFamily.Agents && NoticeFamilies.Of(wsl) == NoticeFamily.Agents
            && NoticeFamilies.Of(Windows("ByteDance.Trae", "TRAE")) == NoticeFamily.Apps && NoticeFamilies.Of(Windows("AlibabaCloud.Qoder", "Qoder IDE")) == NoticeFamily.Apps
            && NoticeFamilies.Of(Windows("Some.Other.App", "Claude Code")) == NoticeFamily.Apps
            && NoticeFamilies.Of(new Notice { Origin = NoticeOrigin.Cli, AppId = "ByteDance.Trae", AppName = "x" }) == NoticeFamily.Apps
            && NoticeFamilies.Of(mailbox) == NoticeFamily.Mail && NoticeFamilies.Of(webMail) == NoticeFamily.Mail
            && NoticeFamilies.Of(reminder) == NoticeFamily.Apps && NoticeFamilies.In(done, NoticeFamily.All) && !NoticeFamilies.In(mailbox, NoticeFamily.Apps));

        var app = Windows("QQ", "QQ", "群", "消息");
        check("Filter: Shown offers only relevant families in order and Settle falls back to All when removed",
            NoticeFamilies.Shown([app], false, false).Count == 0
            && NoticeFamilies.Shown([app], true, false).SequenceEqual([NoticeFamily.All, NoticeFamily.Apps, NoticeFamily.Agents])
            && NoticeFamilies.Shown([app, done], false, false).Contains(NoticeFamily.Agents)
            && NoticeFamilies.Shown([app], false, true).SequenceEqual([NoticeFamily.All, NoticeFamily.Apps, NoticeFamily.Mail])
            && NoticeFamilies.Shown([app, mailbox, ask], false, false).SequenceEqual([NoticeFamily.All, NoticeFamily.Apps, NoticeFamily.Agents, NoticeFamily.Mail])
            && NoticeFamilies.Settle(NoticeFamily.Mail, [NoticeFamily.All, NoticeFamily.Apps, NoticeFamily.Agents]) == NoticeFamily.All
            && NoticeFamilies.Settle(NoticeFamily.Agents, [NoticeFamily.All, NoticeFamily.Apps, NoticeFamily.Agents]) == NoticeFamily.Agents);
    }

    private static void Matching(Action<string, bool> check)
    {
        var notice = Windows("ByteDance.Trae", "TRAE", "任务完成 · 运行命令", "两步都完成了：命令 echo hello");
        notice.Context = "D:\\Projects\\BrimDeck";
        var code = Windows("Microsoft.YourPhone", "手机连接", "短信", "您的验证码是 482193，5 分钟内有效");
        var (_, hiddenBody, _, _) = NoticeSearch.Words(code, true);
        check("Search: splits/dedups terms, matches all terms across fields, and excludes hidden verification codes",
            NoticeSearch.Terms("  trae  Build\ttrae ").SequenceEqual(["trae", "Build"]) && NoticeSearch.Terms("   ").Count == 0
            && NoticeSearch.Matches(notice, ["运行命令", "ECHO", "trae", "brimdeck"], false) && !NoticeSearch.Matches(notice, ["trae", "invoice"], false)
            && !NoticeSearch.Matches(code, ["482193"], true) && NoticeSearch.Matches(code, ["482193"], false)
            && !hiddenBody.Contains("482193") && hiddenBody.Contains('•'));
    }

    private static void Hits(Action<string, bool> check)
    {
        bool Wide(string _) => true;
        Func<string, bool> Chars(int count) => text => text.Length <= count;
        IReadOnlyList<string> trae = ["trae"];

        var titled = NoticeSearch.Hit("Trae 国际版使用体验", "“开发调优”中有新话题", "论坛", "", trae, Wide);
        string longBody = "你好，感谢注册我们的服务，请先完成邮箱验证再继续使用。欢迎使用 TRAE，你的账号已经开通，可以开始了";
        var deep = NoticeSearch.Hit("字节跳动", longBody, "Mail", "", trae, Chars(20));
        var app = NoticeSearch.Hit("任务完成 · 运行命令并提问", "两步都完成了：命令 echo hello", "TRAE", "", trae, Wide);
        var context = NoticeSearch.Hit("已完成", "测试通过", "Claude Code", "D:\\Projects\\BrimDeck", ["brimdeck"], Wide);
        var untitled = NoticeSearch.Hit("", "", "Backup Tool", "", ["backup"], Wide);
        var cut = NoticeSearch.Hit("x", new string('字', 400) + " trae", "App", "", trae, Wide, max: 160);
        check("Search hits: marks title/deep snippet/app/context/untitled previews, caps length, and merges overlapping marks",
            titled.TitleMarks.SequenceEqual([new TextMark(0, 4)]) && titled.PreviewMarks.Count == 0
            && deep.Preview.StartsWith(NoticeSearch.Ellipsis) && deep.Preview.Substring(deep.PreviewMarks[0].Start, 4) == "TRAE"
            && app.Preview == "TRAE · 两步都完成了：命令 echo hello" && app.PreviewMarks.SequenceEqual([new TextMark(0, 4)])
            && context.Preview.StartsWith("D:\\Projects\\BrimDeck · ") && context.PreviewMarks.Count == 1
            && untitled is { Title: "Backup Tool", Preview: "Backup Tool", TitleMarks.Count: 1, PreviewMarks.Count: 1 }
            && cut.Preview.Length <= 160
            && NoticeSearch.Marks("Trae trae TRAE", ["tra", "rae"]).SequenceEqual([new TextMark(0, 4), new TextMark(5, 4), new TextMark(10, 4)]));
    }

    // Combined with NoticePageFocusTests.cs: filtering, page focus settlement, and scroll offset.
    private static void ListingAndFocus(Action<string, bool> check)
    {
        var today = DateTime.Today;
        Notice At(string id, DateTime local, string app, string title, string? replace = null) => new() { Id = id, ReceivedAt = new DateTimeOffset(local), AppName = app, Title = title, ReplaceKey = replace, Origin = NoticeOrigin.Cli };
        var appToday = At("app", today.AddHours(11), "QQ", "产品群");
        var agentToday = At("agent", today.AddHours(10), "Claude Code", "已完成", "agent-done:claude:s1");
        var agentOld = At("agent-old", today.AddDays(-2).AddHours(9), "Codex", "release 构建", "agent-done:codex:s2");
        Notice[] notices = [appToday, agentToday, agentOld];
        var none = new HashSet<string>();
        var unreadIds = new HashSet<string> { "agent", "agent-old" };
        List<string> Ids(NoticeListFilter filter, IReadOnlySet<string>? unread = null) => notices.Where(n => NoticePageFocus.Listed(n, filter, unread ?? none)).Select(n => n.Id).ToList();

        check("Listing: combines family, search, and unread filters across all days",
            Ids(new(false, NoticeFamily.Agents)).SequenceEqual(["agent", "agent-old"])
            && Ids(new(false, Query: "release")).SequenceEqual(["agent-old"])
            && Ids(new(false, NoticeFamily.Apps, "release")).Count == 0
            && Ids(new(true, Query: "已完成"), none).Count == 0
            && Ids(new(true, Query: "已完成"), unreadIds).SequenceEqual(["agent"])
            && Ids(new(true), unreadIds).SequenceEqual(["agent", "agent-old"])
            && Ids(new(true, NoticeFamily.Apps), unreadIds).Count == 0);

        int Row(Notice notice) => Array.IndexOf(notices, notice);
        int Deep(Notice notice) => notice.Id == "agent" ? NoticePageFocus.PageRows : Row(notice);
        var all = new NoticeListFilter(false);
        var unreadOnly = new NoticeListFilter(true);
        check("PageFocus: keeps first-page selection, clears deep/hidden/deleted selection, lets opened-for override filters, and computes scroll offset",
            NoticePageFocus.Settle(notices, "agent", null, all, none, Row).Picked == "agent"
            && NoticePageFocus.Settle(notices, "agent", null, all, none, Deep).Picked is null
            && NoticePageFocus.Settle(notices, "app", null, new(false, NoticeFamily.Agents), none, Row) is { Picked: null, Filter.Family: NoticeFamily.Agents }
            && NoticePageFocus.Settle(notices, "app", null, unreadOnly, unreadIds, Row) is { Picked: null, Filter.UnreadOnly: true }
            && NoticePageFocus.Settle(notices, "deleted", null, all, none, Row).Picked is null
            && NoticePageFocus.Settle(notices, "app", "app", new(false, NoticeFamily.Agents, "release"), none, Row) is { Picked: "app", Filter: { Family: NoticeFamily.All, Query: "" } }
            && NoticePageFocus.Settle(notices, "app", "app", unreadOnly, none, Row) is { Picked: "app", Filter.UnreadOnly: false }
            && NoticePageFocus.Settle(notices, "agent", "agent", new(false, NoticeFamily.Agents, "已完成"), none, Row).Filter is { Family: NoticeFamily.Agents, Query: "已完成" }
            && NoticePageFocus.Settle(notices, "agent", "agent", all, none, Deep).Picked == "agent"
            && NoticePageFocus.Offset(100, 50, 200, 24) == 0 && NoticePageFocus.Offset(600, 50, 200, 24) > 0);
    }

    private static void FitAndMarks(Action<string, bool> check)
    {
        double[] labels = [23, 23, 32, 23];
        check("ToolbarFit: shows names when wide and hides filter when crowded for clock",
            NoticeToolbarFit.Fit(760, 28, 718, labels).Form == NoticeFilterForm.Text
            && NoticeToolbarFit.Fit(440, 80, 398, labels).Form == NoticeFilterForm.None);

        var looks = PanelThemes.BuiltIns.SelectMany(theme => theme.File.Night is null ? new[] { (theme, false) } : [(theme, false), (theme, true)]);
        var failures = new List<string>();
        foreach (var (theme, night) in looks)
        {
            var palette = PanelThemes.Resolve(theme, night);
            var fill = NoticeSearch.MarkFill(palette);
            var grounds = palette.SurfaceStops.Concat(new[] { "hover", "fillSelected", "pressed" }.Select(key => palette[key].Over(palette.Surface)));
            double lowest = grounds.Min(ground => ThemeColor.Contrast(palette["textPrimary"], fill.Over(ground)));
            if (lowest < PanelThemes.TextContrast - .01) failures.Add($"{theme.Id}{(night ? " (night)" : "")}: {lowest:0.00}");
            if (fill.A <= NoticeSearch.MarkFloor) failures.Add($"{theme.Id}{(night ? " (night)" : "")}: mark at its floor");
        }
        check("Search marks: keep 4.5:1 contrast on every row fill across all built-in themes"
            + (failures.Count > 0 ? ": " + string.Join("; ", failures) : ""), failures.Count == 0);
    }

    // Merged from RowBatchesTests.cs: cancelling a partly built list prevents queued rows from leaking.
    private static void Batches(Action<string, bool> check)
    {
        var queue = new Queue<Action>();
        int[] rows = [1, 2, 3, 4];
        var oldRows = new List<int>();
        var old = new RowBatches<int>(rows, (_, row) => oldRows.Add(row), queue.Enqueue, 2);
        old.Start(1);
        bool firstImmediate = oldRows.SequenceEqual([1]);
        old.Cancel();

        var displayed = new List<int>();
        var current = new RowBatches<int>(rows, (_, row) => displayed.Add(row), queue.Enqueue, 2);
        current.Start(1);
        while (queue.TryDequeue(out var pass)) pass();
        check("RowBatches: renders initial row immediately and cancelled list receives no further queued rows",
            firstImmediate && displayed.SequenceEqual(rows) && oldRows.SequenceEqual([1]));
    }
}
