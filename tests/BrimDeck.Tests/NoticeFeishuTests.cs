using BrimDeck.Core;
using BrimDeck.Core.Notices;

// Feishu banners (FeishuBanners), placement bounds, taskbar flash coalescing, NeverClosed keys (1c1090b4),
// and the mandatory non-blocking window-call static guard (NoWaiting).
internal static class NoticeFeishuTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 21, 0, 0, TimeSpan.Zero);

    public static void Run(Action<string, bool> check)
    {
        string language = Loc.Language;
        Loc.Use(Loc.Chinese);
        try { BannersAndPlacement(check); FlashAndSetting(check); NoWaiting(check); }
        finally { Loc.Use(language); }
    }

    private static FeishuPart L(string name) => new("Text", "Label", name);

    private static FeishuPart[] Banner(string first, string third) =>
        [L(first), L(""), L(third), new("Button", "LabelButton", ""), new("Button", "ImageButton", ""), new("Pane", "View", ""), new("Edit", "Textfield", ""), new("Button", "LabelButton", "")];

    private static void BannersAndPlacement(Action<string, bool> check)
    {
        var (kind, input) = FeishuBanners.Read(Banner("  豆包工作 ", " 你好 "), "k1");
        FeishuPart[] tray = [L("消息"), new("Button", "IgnoreButtonView", "全部忽略"), new("Pane", "ScrollView", "")];
        check("Feishu banners: reads trimmed chat messages, skips update/tray/empty windows, and retries NotReady banners",
            kind == FeishuWindowKind.Banner && input is { AppKey: FeishuBanners.AppKey, AppName: "飞书", Title: "豆包工作", Body: "你好", Category: NoticeCategory.Message, Call: false }
            && FeishuBanners.Read(Banner("8.9.2", "新版本已就绪，重新启动生效"), "k") is (FeishuWindowKind.Other, null)
            && FeishuBanners.Read(Banner("8.9.2 版本群", "已发布"), "k").Kind == FeishuWindowKind.Banner
            && FeishuBanners.Read(Banner("用户546325", " "), "k") is (FeishuWindowKind.NotReady, null)
            && FeishuBanners.Read(tray, "k") is (FeishuWindowKind.Other, null) && FeishuBanners.Read([], "k").Kind == FeishuWindowKind.Other);

        // Regression 1c1090b4: banner/flash/DingTalk message notices are never marked closed by source; calls & Windows toasts can be.
        var hint = NoticeAppWindows.Hint(FeishuBanners.StartMenuId, null);
        check("Feishu identity, placement & NeverClosed (1c1090b4): filters Feishu/Lark exes, corner/size bounds, and NeverClosed keys",
            WindowsNoticeList.IsAppId(FeishuBanners.StartMenuId) && hint.Matches(@"D:\Programs\Feishu\app\Feishu.exe") && hint.Matches(@"C:\Lark\Lark.exe") && !hint.Matches(@"D:\file_search_host.exe")
            && FeishuBanners.IsProgram("Feishu.exe") && FeishuBanners.IsProgram("LARK.EXE") && !FeishuBanners.IsProgram("FeishuUpdate.exe")
            && NoticeKeys.NeverClosed("feishu:msg:3:638999") && NoticeKeys.NeverClosed("flash:feishu:ab12cd34:2") && NoticeKeys.NeverClosed("dingtalk:msg:1:638999")
            && !NoticeKeys.NeverClosed("dingtalk:call:1:638999") && !NoticeKeys.NeverClosed("windows:QQ:5")
            && FeishuBanners.MaySize(360, 80) && !FeishuBanners.MaySize(1316, 1197) && !FeishuBanners.MaySize(360, 30)
            && FeishuBanners.InCorner(12, 12) && !FeishuBanners.InCorner(95, 134));
    }

    private static void FlashAndSetting(Action<string, bool> check)
    {
        var now = T0;
        var filter = new ChatFlashFilter(_ => @"D:\Programs\Feishu\app\Feishu.exe", _ => false, () => now);
        var first = filter.OnFlash(1);
        bool one = first is { AppKey: FeishuBanners.AppKey, Title: "飞书" };
        foreach (double at in new[] { 1.06, 2.12, 3.72 }) { now = T0.AddSeconds(at); one &= filter.OnFlash(1)!.InstanceKey == first!.InstanceKey; }
        now = T0.AddSeconds(15);
        var defaults = new DeckSettings(); defaults.Normalize();
        check("Feishu flash & defaults: coalesces burst, splits later message, skips foreground, and defaults to flash",
            one && filter.OnFlash(1)!.InstanceKey != first!.InstanceKey
            && new ChatFlashFilter(_ => "Feishu.exe", _ => true, () => T0).OnFlash(1) is null
            && defaults.NoticeRule(FeishuBanners.AppKey) is { ReadContent: false, Enabled: true } && defaults.NoticeReceives(FeishuBanners.AppKey));
    }

    // Safety guard (2026-11-26 UI hang on suspended app windows): enumerating windows must never call blocking Win32 APIs.
    private static void NoWaiting(Action<string, bool> check)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BrimDeck.sln"))) dir = dir.Parent;
        if (dir is null) { check("The source tree is found for the window calls", false); return; }
        string Code(string name) => string.Join('\n', File.ReadAllText(Path.Combine(dir.FullName, "src", "BrimDeck", "Native", name)).Split('\n').Select(line => line.Split("//")[0]));
        var waits = new System.Text.RegularExpressions.Regex(@"\bGetWindowTextLength\b|\bGetWindowText\b|\bSendMessage\b");
        string[] files = ["FeishuWatch.cs", "AppWindowSystem.cs", "MediaAppWindows.cs", "ProcessWindows.cs", "NoticeSenderIds.cs", "RunningApps.cs"];
        var offending = files.Where(file => waits.IsMatch(Code(file))).ToList();
        check("Window calls: native window enumerators never call blocking GetWindowText/SendMessage or synchronous ShowWindow"
            + (offending.Count > 0 ? " (" + string.Join(", ", offending) + ")" : ""),
            offending.Count == 0 && !System.Text.RegularExpressions.Regex.IsMatch(Code("FeishuWatch.cs"), @"\bShowWindow\("));
    }
}
