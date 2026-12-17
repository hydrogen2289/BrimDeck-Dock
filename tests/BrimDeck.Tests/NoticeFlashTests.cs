using BrimDeck.Core;
using BrimDeck.Core.Notices;

// Taskbar flash filtering/coalescing, installed-path lookup, and UIA call-window parsing for WeChat, Feishu, and DingTalk.
internal static class NoticeFlashTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 15, 9, 0, 0, TimeSpan.Zero);

    public static void Run(Action<string, bool> check)
    {
        string language = Loc.Language;
        Loc.Use(Loc.Chinese);
        try { DecisionsAndCoalescing(check); TableAndSetting(check); WeChatCall(check); FeishuCall(check); DingTalk(check); }
        finally { Loc.Use(language); }
    }

    private sealed class World
    {
        public DateTimeOffset Now = T0;
        public readonly Dictionary<nint, string?> Images = new() { [10] = "Weixin.exe", [11] = "WeChat.exe", [20] = "notepad.exe", [30] = "QQ.exe" };
        public readonly HashSet<nint> Front = [];
        public ChatFlashFilter Filter(IReadOnlyList<ChatFlashApp>? apps = null) => new(handle => Images.GetValueOrDefault(handle), Front.Contains, () => Now, null, apps);
    }

    private static void DecisionsAndCoalescing(Action<string, bool> check)
    {
        var world = new World();
        var notice = world.Filter().OnFlash(10);
        world.Front.Add(10);
        var enabledQq = world.Filter([new ChatFlashApp("qq", "QQ", "QQ", ["QQ.exe"], true)]);
        check("Flash decisions: matches WeChat case-insensitively with no payload, ignores unknown/disabled/foreground windows",
            notice is { AppKey: "flash:wechat", Origin: NoticeOrigin.Windows, Category: NoticeCategory.Message, Picture: null, IconRef: null, Actions.Count: 0 }
            && world.Filter().OnFlash(11)?.AppKey == "flash:wechat"
            && new ChatFlashFilter(_ => @"C:\Program Files\Tencent\WEIXIN.EXE", _ => false, () => T0).OnFlash(1)?.AppKey == "flash:wechat"
            && world.Filter().OnFlash(20) is null && world.Filter().OnFlash(99) is null && world.Filter().OnFlash(30) is null
            && world.Filter().OnFlash(10) is null && enabledQq.OnFlash(30) is { AppKey: "flash:qq", Title: "QQ" });

        var cw = new World();
        var filter = cw.Filter();
        var first = filter.OnFlash(10)!;
        cw.Now = T0.AddSeconds(4.9);
        var sameRound = filter.OnFlash(11)!;
        cw.Now = T0.AddSeconds(100);
        var nextRound = filter.OnFlash(10)!;
        cw.Now = T0.AddSeconds(105);
        var after5s = filter.OnFlash(10)!;
        cw.Now = T0.AddMinutes(-1);
        var clockBack = filter.OnFlash(10)!;
        var hub = new NoticeHub();
        var arrived = hub.Receive(first, T0);
        var merged = hub.Receive(sameRound, T0.AddSeconds(5));
        var restarted = cw.Filter().OnFlash(10)!;
        check("Flash coalescing: groups bursts within window, splits after 5s/clock-back/restart, and hub merges bursts",
            first.InstanceKey == sameRound.InstanceKey && nextRound.InstanceKey != first.InstanceKey
            && after5s.InstanceKey != nextRound.InstanceKey && clockBack.InstanceKey != after5s.InstanceKey
            && arrived is { Receipt: NoticeReceipt.Accepted, Present: true } && merged is { Receipt: NoticeReceipt.Updated, Present: false }
            && hub.Receive(nextRound, T0.AddMinutes(4)).Present && restarted.InstanceKey != first.InstanceKey);

        // Two WeChats (each its own process) flashing within one round are two notices; each copy still groups its own bursts.
        var copies = new World();
        var pids = new Dictionary<nint, int> { [10] = 100, [11] = 200 };
        var two = new ChatFlashFilter(handle => copies.Images.GetValueOrDefault(handle), copies.Front.Contains, () => copies.Now, process: handle => pids[handle]);
        var a1 = two.OnFlash(10)!;
        copies.Now = T0.AddSeconds(1);
        var b1 = two.OnFlash(11)!;
        copies.Now = T0.AddSeconds(2);
        var a2 = two.OnFlash(10)!;
        copies.Now = T0.AddSeconds(30);
        var a3 = two.OnFlash(10)!;
        check("Flash coalescing: each running copy of an application gets notices of its own, with keys that never collide",
            a1.InstanceKey == a2.InstanceKey && b1.InstanceKey != a1.InstanceKey && a3.InstanceKey != a1.InstanceKey && a3.InstanceKey != b1.InstanceKey);
    }

    private static void TableAndSetting(Action<string, bool> check)
    {
        var wechat = ChatFlashApps.All.First(app => app.Id == "wechat");
        var defaults = new DeckSettings(); defaults.Normalize();
        string folder = Path.Combine(Path.GetTempPath(), "BrimDeck-FlashTests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(folder);
            store.Save(new DeckSettings { NoticeAppsListed = true, NoticeApps = [] });
            check("Flash table & settings: validates catalog, parses InstalledPath safely, and respects user removal",
                ChatFlashApps.All.Where(a => a.Enabled).Select(a => a.Id).SequenceEqual(["wechat", "feishu", "dingtalk"])
                && ChatFlashApps.Find(@"D:\x\Weixin.exe")?.Id == "wechat" && ChatFlashApps.Find(null) is null
                && ChatFlashApps.InstalledPath(wechat, [null, "\"D:\\Tencent\\Weixin\\Weixin.exe\""]) == @"D:\Tencent\Weixin\Weixin.exe"
                && ChatFlashApps.InstalledPath(wechat, [@"C:\Program Files\Tencent\WeChat\WeChat.exe,0"]) == @"C:\Program Files\Tencent\WeChat\WeChat.exe"
                && ChatFlashApps.InstalledPath(wechat, [@"\\server\share\Weixin.exe", "Weixin.exe", @"D:\x\..\Weixin.exe"]) is null
                && defaults.NoticeReceives("flash:wechat") && defaults.NoticeRule(DingTalkPopups.AppKey) is { ReadContent: false }
                && !store.Load().NoticeReceives("flash:wechat"));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    private static void WeChatCall(Action<string, bool> check)
    {
        static PopupText T(string className, string id, string name) => new(className, name, id);
        PopupText[] Window(string tips) => [T("mmui::XHBoxView", "voip_caller_view", "泡泡" + tips), T("mmui::XTextView", WeChatCalls.CallerId, "泡泡"), T("mmui::VOIPAnimateTextView", WeChatCalls.TipsId, tips)];
        check("WeChat call: parses voice/video calls stripping dots, handles fallback title, filters exe/class, and offers no chat reply",
            WeChatCalls.Read(WeChatCalls.CallClass, "微信", Window("邀请你语音通话.."), "wechatcall:1") is { Title: "泡泡", Body: "邀请你语音通话", Call: true, AppKey: WeChatRows.AppKey }
            && WeChatCalls.Read(WeChatCalls.CallClass, "微信", Window("邀请你视频通话."), "k") is { Body: "邀请你视频通话", Call: true }
            && WeChatCalls.Read(WeChatCalls.CallClass, "微信", [T("mmui::VOIPAnimateTextView", WeChatCalls.TipsId, "邀请你语音通话")], "k") is { Title: "微信" }
            && WeChatCalls.Read(WeChatCalls.CallClass, "微信", [T("mmui::XTextView", WeChatCalls.CallerId, "泡泡"), T("mmui::VOIPAnimateTextView", WeChatCalls.TipsId, "..")], "k") is null
            && WeChatCalls.Watched("WEIXIN.EXE", WeChatCalls.CallClass) && !WeChatCalls.Watched("WeChatAppEx.exe", WeChatCalls.CallClass)
            && WeChatRows.ChatOf(new Notice { AppKey = WeChatRows.AppKey, Title = "泡泡", InstanceKey = "wechatcall:1:2" }) is null);
    }

    private static void FeishuCall(Action<string, bool> check)
    {
        static PopupText L(string name) => new("Label", name);
        static PopupText B(string name) => new("LabelButton", name, Button: true);
        PopupText[] video = [new("RoundImageButton", "", Button: true), L("用户546325"), L("邀請你進行視訊通話"), B("拒絕"), B("視訊接聽"), B("語音接聽")];
        check("Feishu call: parses traditional/simplified call windows, requires invitation+decline, and filters Feishu/Lark class",
            FeishuCalls.Read(FeishuCalls.WindowClass, "飛書會議", video, "feishu:call:1") is { Title: "用户546325", Body: "邀請你進行視訊通話", Call: true, AppKey: FeishuBanners.AppKey }
            && FeishuCalls.Read(FeishuCalls.WindowClass, "飞书会议", [L("小周"), L("邀请你进行语音通话"), B("拒绝"), B("接听")], "k") is { Title: "小周", Call: true }
            && FeishuCalls.Read(FeishuCalls.WindowClass, "飛書會議", [L("用户546325"), L("邀請你進行視訊通話")], "k") is null
            && FeishuCalls.Watched("Feishu.exe", FeishuCalls.WindowClass) && FeishuCalls.Watched("LARK.EXE", FeishuCalls.WindowClass)
            && !FeishuCalls.Watched("chrome.exe", FeishuCalls.WindowClass)
            && FeishuCalls.Accept.Contains("視訊接聽") && FeishuCalls.Voice.Contains("語音接聽") && !FeishuCalls.Accept.Intersect(FeishuCalls.Voice).Any());
    }

    private static void DingTalk(Action<string, bool> check)
    {
        static PopupText Q(string name) => new("QLabel", name);
        static PopupText A(string name) => new("dtguitoolkit::AutoAdjustLabel", name);
        var call = DingTalkPopups.Read(DingTalkPopups.CallClass, "语音通话", [Q("语音通话"), Q("余昊"), Q("邀请你语音通话"), Q("挂断"), Q("接听")], "k3");
        var meeting = DingTalkPopups.Read(DingTalkPopups.MeetingClass, "钉钉视频会议", [A("余昊 邀请你加入"), A("余昊"), A("余昊,余昊_1126"), Q("接听"), Q("拒绝")], "k4");
        check("DingTalk calls: parses voice call & meeting invitations, rejects non-invitations, and watches tblive.exe only",
            call is { Title: "余昊", Body: "邀请你语音通话", Call: true }
            && meeting is { Title: "余昊", Body: "钉钉视频会议 · 余昊,余昊_1126", Call: true }
            && DingTalkPopups.Read(DingTalkPopups.CallClass, "语音通话", [Q("语音通话"), Q("挂断")], "k") is null
            && DingTalkPopups.Watched("TBLIVE.EXE", DingTalkPopups.CallClass) && DingTalkPopups.Watched("tblive.exe", DingTalkPopups.MeetingClass)
            && !DingTalkPopups.Watched("DingTalk.exe", DingTalkPopups.CallClass));

        // DingTalk flashes continuously until read with up to ~3.2s pauses; splits after DingTalkQuiet (4s).
        var now = T0;
        var filter = new ChatFlashFilter(_ => @"D:\DingDing\DingTalk.exe", _ => false, () => now);
        var first = filter.OnFlash(1)!;
        bool one = first is { AppKey: DingTalkPopups.AppKey, Title: "钉钉" };
        double start = 0;
        foreach (double still in new[] { 2.09, 3.17, 1.58 })
        {
            foreach (double at in new[] { 1.06, 2.12 }) { now = T0.AddSeconds(start + at); one &= filter.OnFlash(1)!.InstanceKey == first.InstanceKey; }
            start += 2.12 + still; now = T0.AddSeconds(start); one &= filter.OnFlash(1)!.InstanceKey == first.InstanceKey;
        }
        now = now.AddSeconds(4.1);
        check("DingTalk flash: merges continuous flashing into one notice and starts new notice after 4s quiet gap",
            one && filter.OnFlash(1)!.InstanceKey != first.InstanceKey);
    }
}
