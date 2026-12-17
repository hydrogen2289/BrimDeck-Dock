using BrimDeck.Core.Notices;

// Replaying a toast's own activation (ToastActivation): persisted launch survival (b8c62a9c), link validation,
// activation decisions, XML parsing (incl. XXE refusal), and notification id extraction.
internal static class ToastActivationTests
{
    private const string App = "TelegramMessengerLLP.TelegramDesktop";

    internal static void Run(Action<string, bool> check)
    {
        Kept(check);
        SchemesAndPlans(check);
        ParsingAndIds(check);
    }

    // Regression b8c62a9c: toast launch links persist with the notice across updates and NoticeHistory reloads.
    private static void Kept(Action<string, bool> check)
    {
        var t0 = new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
        var link = new ToastLaunch("ntqq-notification://externalCommand?subcmd=openExternalWindow;peerUid=1;peerName=A B;", "protocol");
        NoticeInput Input(string key, ToastLaunch? launch) => new() { Origin = NoticeOrigin.Windows, AppKey = "windows:QQ", AppName = "QQ", AppId = "QQ", InstanceKey = key, Title = "群", Body = "消息", Launch = launch };
        var hub = new NoticeHub();
        var notice = hub.Receive(Input("windows:QQ:7:1", link), t0).Notice!;
        hub.Receive(Input("windows:QQ:7:1", null) with { Body = "又一条" }, t0.AddSeconds(5));
        bool keptAcrossNull = notice.Launch == link;
        var newer = link with { Launch = link.Launch + "x=1;" };
        hub.Receive(Input("windows:QQ:7:1", newer) with { Body = "第三条" }, t0.AddSeconds(9));

        var folder = Path.Combine(Path.GetTempPath(), "brimdeck-toast-" + Guid.NewGuid().ToString("N"));
        try
        {
            var history = new NoticeHistory(folder, new NoticeHistory.PlainProtector());
            var plain = new Notice { AppKey = "cli:a", Title = "x", ReceivedAt = t0, UpdatedAt = t0 };
            history.Save([notice, plain], []);
            check("Toast launch: validates/trims launch, preserves across updates, and persists through NoticeHistory",
                ToastActivation.Kept(new ToastLaunch("  tg://x  ", " protocol ")) == new ToastLaunch("tg://x", "protocol")
                && ToastActivation.Kept(new ToastLaunch("a\nb", "")) is null && ToastActivation.Kept(new ToastLaunch(new string('a', ToastActivation.MaxLaunch + 1), "")) is null
                && keptAcrossNull && notice.Launch == newer
                && history.Load(out var back, out _) == NoticeHistoryState.Loaded
                && back.Single(n => n.Id == notice.Id).Launch == newer && back.Single(n => n.Id == plain.Id).Launch is null);
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    private static void SchemesAndPlans(Action<string, bool> check)
    {
        // As Windows notification center opens a toast link: any valid URI scheme (including spaces/symbols in QQ links), no control chars.
        (string Text, bool Opens)[] table =
        [
            ("  https://example.com/a?b=c  ", true), ("tg://resolve?domain=durov", true), ("ms-settings:privacy", true),
            ("ntqq-notification://externalCommand?subcmd=openExternalWindow;peerUid=721185120;peerName=More Code|源头{站} 交流群^`<测>;chatType=2;", true),
            ("tg://" + new string('a', 2000), true),
            ("", false), ("not a uri", false), (@"C:\Windows\System32\calc.exe", false), (@"\\host\share\x.exe", false),
            ("tg:", false), ("1http://x", false), ("t://x", false), ("scheme_with_underscore://x", false),
            ("tg://a\tb", false), ("tg://a\nb", false), ("tg://x\u0000y", false), ("tg://x\u007fy", false),
            ("tg://" + new string('a', 3000), false)
        ];
        check("Toast ProtocolUri: accepts valid schemes (including QQ group symbols) and refuses non-URIs, control chars, and >2000 chars",
            table.All(row => (ToastActivation.ProtocolUri(row.Text) is not null) == row.Opens)
            && ToastActivation.ProtocolUri("  tg://resolve?domain=x  ") == "tg://resolve?domain=x"
            && ToastActivation.ProtocolUri(null) is null);

        static ToastLaunch T(string launch, string type = "") => new(launch, type);
        check("Toast Decide: handles off/empty, protocol links, packaged foreground args, and rejects desktop/background/unsafe inputs",
            ToastActivation.Decide(false, T("tg://x", "protocol"), App, true).Kind == ToastActivationKind.Fallback
            && ToastActivation.Decide(true, null, App, true).Kind == ToastActivationKind.Fallback
            && ToastActivation.Decide(true, T("tg://resolve?domain=x", "protocol"), App, false) is { Kind: ToastActivationKind.Protocol, Uri: "tg://resolve?domain=x" }
            && ToastActivation.Decide(true, T("ms-settings:privacy", "protocol"), App, true).Kind == ToastActivationKind.Protocol
            && ToastActivation.Decide(true, T("C:\\x.exe", "protocol"), App, true).Kind == ToastActivationKind.Fallback
            && ToastActivation.Decide(true, T("a b \"c\" & d", " FOREGROUND "), App, true) is { Kind: ToastActivationKind.PackageLaunch, Arguments: "a b \"c\" & d" }
            && ToastActivation.Decide(true, T("x=1"), App, false).Kind == ToastActivationKind.Fallback
            && ToastActivation.Decide(true, T("x=1", "background"), App, true).Kind == ToastActivationKind.Fallback
            && ToastActivation.Decide(true, T("dismiss", "system"), App, true).Kind == ToastActivationKind.Fallback
            && ToastActivation.Decide(true, T("x=1"), "-evil", true).Kind == ToastActivationKind.Fallback
            && ToastActivation.Decide(true, T("a\r\nb"), App, true).Kind == ToastActivationKind.Fallback
            && ToastActivation.Decide(true, T(new string('a', ToastActivation.MaxLaunch + 1)), App, true).Kind == ToastActivationKind.Fallback);
    }

    private static void ParsingAndIds(Action<string, bool> check)
    {
        check("Toast XML & Ids: parses root launch/activationType, refuses XXE/DOCTYPE and non-toast XML, and extracts notification id",
            ToastActivation.ParseToast("""<toast launch="action=open&amp;peer=7" activationType="protocol"><visual><binding template="ToastGeneric"><text>hi</text></binding></visual></toast>""")
                is { Launch: "action=open&peer=7", ActivationType: "protocol" }
            && ToastActivation.ParseToast("""<toast><actions><action launch="x" arguments="y"/></actions></toast>""") is { Launch: "" }
            && ToastActivation.ParseToast("<notoast launch=\"x\"/>") is null && ToastActivation.ParseToast("not xml") is null && ToastActivation.ParseToast(null) is null
            && ToastActivation.ParseToast("""<!DOCTYPE toast [<!ENTITY x "y">]><toast launch="&x;"/>""") is null
            && ToastActivation.NotificationId($"windows:{App}:42:638000000000000000", App) == 42
            && ToastActivation.NotificationId("windows:Other:42:1", App) is null && ToastActivation.NotificationId($"windows:{App}:-1:1", App) is null);
    }
}
