using BrimDeck.Core;
using BrimDeck.Core.Notices;

// Windows notification attribution (WindowsNoticeApps), replacement pairing (NoticeReplacements), and center sync (NoticeHub.SyncWindows).
internal static class NoticeWindowsAppTests
{
    private static readonly DateTimeOffset WinT0 = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    public static void Run(Action<string, bool> check)
    {
        string language = Loc.Language;
        Loc.Use(Loc.Chinese);
        try
        {
            Names(check);
            WebAppsAndSites(check);
            CategoriesAndCalls(check);
            Replacements(check);
            SyncWindows(check);
        }
        finally { Loc.Use(language); }
    }

    private static WindowsNoticeApps.Identity Who(string appId, string? display, params string[] texts) => WindowsNoticeApps.Identify(new(appId, display, null, texts));

    private static void Names(Action<string, bool> check)
    {
        var hostile = Who("Evil", "Bad\u202Ename\u0007" + new string('x', 400), "t");
        var lines = Who("QQ", "QQ", "群聊", "第一行", "第二行");
        check("Windows names: resolves display/registered/known/Squirrel/exe/tray/unknown app names and strips hostile chars",
            Who("QQ", "QQ", "Alice", "hello").AppName == "QQ"
            && WindowsNoticeApps.Identify(new("Google.Play.Games", "Google.Play.Games", "Google Play Games", ["t"])).AppName == "Google Play Games"
            && Who("NotifyIconGeneratedAumid_14992917314978067803", null, "t").AppName == "托盘程序"
            && Who("NotifyIconGeneratedAumid_1", "Tailscale", "t").AppName == "Tailscale"
            && Who(@"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe", null, "t").AppName == "powershell"
            && Who("", null, "Question", "Body") is { AppName: "未知应用", AppKey: NoticeKeys.UnknownWindowsApp } && !NoticeKeys.OnAppList(NoticeKeys.UnknownWindowsApp)
            && Who("BiliBiliPC", "", "t").AppName == "哔哩哔哩" && Who("com.squirrel.Discord.Discord", null, "t").AppName == "Discord"
            && hostile.AppName.Length == 256 && !hostile.AppName.Contains('\u202E') && !hostile.AppName.Contains('\u0007')
            && lines is { Title: "群聊", Body: "第一行\n第二行", AppKey: "windows:QQ" });
    }

    private static void WebAppsAndSites(Action<string, bool> check)
    {
        var whatsapp = Who("Microsoft.MicrosoftEdge.Stable_8wekyb3d8bbwe!https://web.whatsapp.com/", "Microsoft Edge", "Bob", "See you", "web.whatsapp.com");
        var tab = Who("Chrome", "Google Chrome", "New mail", "From Dan", "mail.google.com");
        var shortChrome = Who("Chrome", "Google Chrome", "Done", "example.com");
        var other = Who("QQ", "QQ", "Title", "Body", "example.com");
        check("Web apps: extracts Edge web app and Chrome tab sites while ignoring non-browsers and non-hosts",
            WindowsNoticeApps.WebAppSite("Microsoft.MicrosoftEdge.Stable_8wekyb3d8bbwe!CgdEZWZhdWx0EgAQ https://web.whatsapp.com/") == "web.whatsapp.com"
            && WindowsNoticeApps.WebAppSite("Other.App_123!https://web.whatsapp.com/") is null
            && whatsapp is { AppName: "WhatsApp", Title: "Bob", Body: "See you" }
            && tab is { AppName: "Gmail · Google Chrome", AppKey: "windows:Chrome|mail.google.com", Body: "From Dan" }
            && shortChrome is { AppKey: "windows:Chrome", Body: "example.com" }
            && other is { AppKey: "windows:QQ", Body: "Body\nexample.com" });

        check("Sites & hosts: validates hostnames strictly and classifies mail/calendar sites without suffix spoofing",
            WindowsNoticeApps.Host("Web.WhatsApp.com") == "web.whatsapp.com" && WindowsNoticeApps.Host("127.0.0.1") is null
            && WindowsNoticeApps.Host("localhost") is null && WindowsNoticeApps.Host("a..b") is null && WindowsNoticeApps.Host("例子.com") is null
            && WindowsNoticeApps.SiteName("app.slack.com") == "Slack" && WindowsNoticeApps.SiteName("notslack.com") == "notslack.com"
            && WindowsNoticeApps.SiteOf("windows:Chrome|mail.google.com", "Chrome") == "mail.google.com"
            && WindowsNoticeApps.IsMailSite("mail.google.com") && WindowsNoticeApps.IsCalendarSite("calendar.google.com")
            && !WindowsNoticeApps.IsMailSite("evilmail.google.com.example"));
    }

    private static void CategoriesAndCalls(Action<string, bool> check)
    {
        check("Categories: separates chat/mail (Message), coding agents (Task), and system/utilities (Info)",
            WindowsNoticeApps.Category("QQ") == NoticeCategory.Message && WindowsNoticeApps.Category("Microsoft.YourPhone_8wekyb3d8bbwe!App") == NoticeCategory.Message
            && WindowsNoticeApps.Category("Claude_pzs8sxrjxfjjc!Claude") == NoticeCategory.Task && WindowsNoticeApps.Category("Anysphere.Cursor") == NoticeCategory.Task
            && WindowsNoticeApps.Category("Windows.Defender.SecurityCenter") == NoticeCategory.Info && WindowsNoticeApps.Category("Microsoft.YourPhone_8wekyb3d8bbwe!YourPhoneSetup") == NoticeCategory.Info);

        check("Calls: detects ringing calls across chat/phone apps and rejects missed calls, future calls, lower lines, and non-chat apps",
            Who("QQ", "QQ", "Alice", "邀请你进行语音通话").Call && Who("MSTeams_8wekyb3d8bbwe!MSTeams", "Microsoft Teams", "Bob", "is calling you").Call
            && Who("com.squirrel.Discord.Discord", null, "Dan", "Incoming Call").Call
            && Who("Microsoft.YourPhone_8wekyb3d8bbwe!App", "手机连接", "来电：妈妈", "").Call
            && !Who("QQ", "QQ", "Alice", "未接来电").Call && !Who("QQ", "QQ", "家人群", "来电了").Call
            && !Who("MSTeams_8wekyb3d8bbwe!MSTeams", "Microsoft Teams", "Bob", "I'll be calling you later").Call
            && !Who("QQ", "QQ", "Alice", "看看这个\n邀请你进行语音通话").Call
            && !Who("Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows", "Outlook", "Incoming call", "x").Call);

        var hub = new NoticeHub();
        var call = hub.Receive(WinInput("c1", "windows:QQ", "Alice", "邀请你进行语音通话") with { Call = true }, WinT0);
        bool startedCall = call is { Present: true, Notice: { Priority: NoticePriority.High, Call: true } };
        var ended = hub.Receive(WinInput("c2", "windows:QQ", "Alice", "通话已结束") with { Replaces = "c1" }, WinT0.AddSeconds(20));
        check("Calls in Hub: elevates priority unless sender lowered it, clears Call on replacement, and serializes Call",
            startedCall
            && ended is { Receipt: NoticeReceipt.Updated, Notice: { Call: false, Priority: NoticePriority.Normal } }
            && new NoticeHub().Receive(WinInput("c", "windows:QQ", "A") with { Call = true, PriorityHint = NoticePriority.Low }, WinT0).Notice!.Priority == NoticePriority.Low
            && System.Text.Json.JsonSerializer.Deserialize<Notice>(System.Text.Json.JsonSerializer.Serialize(new Notice { Call = true }))!.Call);
    }

    private static NoticeInput WinInput(string instance, string app, string title, string body = "b") => new()
    {
        Origin = NoticeOrigin.Windows, AppKey = app, AppName = app, InstanceKey = instance, Title = title, Body = body
    };

    private static void Replacements(Action<string, bool> check)
    {
        var (added, removed) = NoticeReplacements.Pair(
            [WinInput("new1", "windows:QQ", "Alice", "3 条新消息"), WinInput("new2", "windows:QQ", "Bob")],
            [new("old1", "windows:QQ", "Alice"), new("old2", "windows:Teams", "Bob")]);
        var (untitled, kept) = NoticeReplacements.Pair([WinInput("n", "windows:A", "")], [new("o", "windows:A", "")]);
        var (twice, _) = NoticeReplacements.Pair([WinInput("n1", "windows:A", "T"), WinInput("n2", "windows:A", "T")], [new("o", "windows:A", "T")]);
        check("Replacements Pair: matches same-app/same-title one-to-one and never pairs untitled notices",
            added[0].Replaces == "old1" && added[1].Replaces is null && removed.SequenceEqual(["old2"])
            && untitled[0].Replaces is null && kept.SequenceEqual(["o"]) && twice[0].Replaces == "o" && twice[1].Replaces is null);

        var hub = new NoticeHub();
        var first = hub.Receive(WinInput("old", "windows:QQ", "Alice", "hi"), WinT0);
        var merged = hub.Receive(WinInput("new", "windows:QQ", "Alice", "2 条新消息") with { Replaces = "old" }, WinT0.AddSeconds(3));
        var foreign = hub.Receive(WinInput("x", "windows:Other", "Alice") with { Replaces = "new" }, WinT0.AddSeconds(4));

        var delayed = new NoticeHub();
        var delayedOld = delayed.Receive(WinInput("old-direct", "windows:QQ", "Alice", "earlier"), WinT0);
        var deliveredNew = delayed.Receive(WinInput("new-direct", "windows:QQ", "Alice", "latest"), WinT0.AddSeconds(1));
        var mergedDelayed = delayed.Receive(WinInput("new-direct", "windows:QQ", "Alice", "latest") with { Replaces = "old-direct" }, WinT0.AddSeconds(5));

        var otherSource = new NoticeHub();
        var wslOld = WinInput("old-wsl", "wsl:distro:app", "same") with { Origin = NoticeOrigin.Wsl, Distro = "distro" };
        var wslNew = WinInput("new-wsl", "wsl:distro:app", "same") with { Origin = NoticeOrigin.Wsl, Distro = "distro" };
        otherSource.Receive(wslOld, WinT0); otherSource.Receive(wslNew, WinT0.AddSeconds(1));
        otherSource.Receive(wslNew with { Replaces = "old-wsl" }, WinT0.AddSeconds(2));
        check("Replacements Hub: merges immediate/delayed Windows replacements without crossing apps or non-Windows sources",
            merged is { Receipt: NoticeReceipt.Updated, Present: true } && merged.Notice == first.Notice && first.Notice!.InstanceKey == "new"
            && foreign.Receipt == NoticeReceipt.Accepted && hub.Notices.Count == 2
            && mergedDelayed.Receipt == NoticeReceipt.Updated && delayed.Notices.Count == 1 && delayed.Find(delayedOld.Notice!.Id) is null
            && otherSource.Notices.Count == 2);

        // Deleted or cleared row must not resurface when a delayed Redelivery merge arrives.
        var deleted = new NoticeHub();
        var deletedOld = deleted.Receive(WinInput("old-gone", "windows:QQ", "Alice", "earlier"), WinT0);
        deleted.MarkAllViewed();
        var deletedNew = deleted.Receive(WinInput("new-gone", "windows:QQ", "Alice", "latest"), WinT0.AddSeconds(1));
        deleted.Delete(deletedNew.Notice!.Id);
        var resend = deleted.Receive(WinInput("new-gone", "windows:QQ", "Alice", "latest") with { Replaces = "old-gone", Redelivery = true }, WinT0.AddSeconds(5));
        var cleared = new NoticeHub();
        cleared.Receive(WinInput("old-cleared", "windows:QQ", "Alice", "earlier"), WinT0);
        cleared.Receive(WinInput("new-cleared", "windows:QQ", "Alice", "latest"), WinT0.AddSeconds(1));
        cleared.Clear(WinT0.AddSeconds(2));
        var afterClear = cleared.Receive(WinInput("new-cleared", "windows:QQ", "Alice", "latest") with { Replaces = "old-cleared", Redelivery = true }, WinT0.AddSeconds(5));
        check("Replacements Hub: delayed Redelivery never resurfaces user-deleted or cleared rows",
            resend is { Receipt: NoticeReceipt.Duplicate, Present: false, Notice: null } && deleted.Notices.Count == 1
            && deletedOld.Notice!.Body == "earlier" && deletedOld.Notice.Viewed && !deletedOld.Notice.SourcePresent
            && afterClear.Receipt == NoticeReceipt.Duplicate && cleared.Notices.Count == 0);
    }

    // Merged from NoticeWindowsSyncTests.cs: syncing list with Windows notification center.
    private static void SyncWindows(Action<string, bool> check)
    {
        var now = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
        NoticeInput Center(string app, uint id, int minutesAgo, string title) => new()
        {
            Origin = NoticeOrigin.Windows, AppKey = "windows:" + app, AppName = app, AppId = app,
            InstanceKey = $"windows:{app}:{id}:{now.AddMinutes(-minutesAgo).UtcTicks}", Title = title, CreatedAt = now.AddMinutes(-minutesAgo),
            Capabilities = NoticeCapabilities.OpenApp
        };
        var hub = new NoticeHub(key => key == "windows:Muted.App" ? new NoticeAppRule { Key = key, Enabled = false } : null);
        var kept = Center("Mail", 1, 30, "kept");
        var gone = Center("Mail", 2, 20, "gone");
        hub.Receive(kept, now.AddMinutes(-30));
        hub.Receive(gone, now.AddMinutes(-20));
        hub.Receive(new NoticeInput { Origin = NoticeOrigin.Windows, AppKey = "flash:wechat", AppName = "微信", InstanceKey = "flash:wechat:1", Title = "flash" }, now.AddMinutes(-15));
        hub.Receive(new NoticeInput { Origin = NoticeOrigin.Cli, AppKey = "cli:build", AppName = "build", InstanceKey = "cli:1", Title = "cli" }, now.AddMinutes(-14));
        hub.Receive(new NoticeInput { Origin = NoticeOrigin.Wsl, AppKey = "wsl:Ubuntu:x", AppName = "x", Distro = "Ubuntu", InstanceKey = "wsl:Ubuntu:s:1", Title = "wsl" }, now.AddMinutes(-13));
        hub.SourceRemoved(kept.InstanceKey);
        int changes = 0; hub.Changed += () => changes++;

        var missing = Center("Chat", 7, 40, "missing");
        var muted = Center("Muted.App", 8, 5, "muted");
        var (removed, added) = hub.SyncWindows([kept, missing, muted, missing], now);
        var titles = hub.Notices.Select(n => n.Title).ToList();
        bool firstSync = removed.Count == 1 && !titles.Contains("gone") && hub.FindInstance(kept.InstanceKey) is { SourcePresent: true }
            && added == 1 && titles.Count(t => t == "missing") == 1 && !titles.Contains("muted")
            && new[] { "flash", "cli", "wsl" }.All(titles.Contains)
            && hub.FindInstance(missing.InstanceKey) is { } addedNotice && addedNotice.ReceivedAt == now.AddMinutes(-40) && addedNotice.UpdatedAt == now
            && changes == 1;

        changes = 0;
        var again = hub.SyncWindows([kept, missing], now);
        bool idempotent = again is { Removed.Count: 0, Added: 0 } && changes == 0;
        var empty = hub.SyncWindows([], now);
        check("SyncWindows: reconciles center notices (add/remove/restore/respect disabled), preserves non-center sources, and is idempotent",
            firstSync && idempotent
            && empty.Removed.Count == 2 && !hub.Notices.Any(NoticeHub.FromWindowsCenter) && hub.Notices.Count == 3);
    }
}
