using BrimDeck.Core;
using BrimDeck.Core.Notices;

// Bringing WeChat forward from its taskbar flash notice (ChatRestore): strict weixin:// allow-list, decision rules,
// and registry/launcher call safety with fakes (nothing is launched).
internal static class NoticeChatRestoreTests
{
    private sealed class FakeRegistry(bool registered, bool throws = false) : IProtocolRegistry
    {
        public readonly List<string> Asked = [];
        public bool IsRegistered(string scheme) { Asked.Add(scheme); if (throws) throw new InvalidOperationException(); return registered; }
    }

    private sealed class FakeLauncher(bool result = true, bool throws = false) : IProtocolLauncher
    {
        public readonly List<string> Launched = [];
        public bool Launch(string uri) { Launched.Add(uri); if (throws) throw new InvalidOperationException(); return result; }
    }

    private static Notice Flash(string id = "wechat", NoticeOrigin origin = NoticeOrigin.Windows) => new() { AppKey = "flash:" + id, Origin = origin, InstanceKey = $"flash:{id}:1" };

    public static void Run(Action<string, bool> check)
    {
        Allow(check);
        Decisions(check);
        Calls(check);
    }

    private static void Allow(Action<string, bool> check)
    {
        string[] refused =
        [
            "weixin:///", "weixin://x", "weixin://?a=1", "weixin:", "WEIXIN://", " weixin://", "weixin://\n", "weixin://\0",
            "weixin://@evil.exe", "wechat://", "https://weixin.qq.com", "file:///C:/Windows/notepad.exe", @"C:\Windows\notepad.exe",
            "ms-settings:", "javascript:alert(1)", "", " ", "weixin://" + new string('a', 100_000)
        ];
        bool anyRowRestores = refused.Append(null!).Any(uri => ChatRestore.Decide(Flash(), true, true, [new("wechat", "微信", "WeChat", ["Weixin.exe"], true, uri)]).Kind == ChatRestoreKind.Restore);
        check("Restore allow-list: permits only exact constant weixin:// and refuses all variants, injections, and null",
            ChatRestore.IsAllowed("weixin://") && ChatRestore.WeChatUri == "weixin://"
            && !ChatRestore.IsAllowed(null) && refused.All(uri => !ChatRestore.IsAllowed(uri)) && !anyRowRestores);
    }

    private static void Decisions(Action<string, bool> check)
    {
        var input = new ChatFlashFilter(_ => "Weixin.exe", _ => false, () => DateTimeOffset.UnixEpoch).OnFlash(1);
        check("Restore decisions: restores only enabled registered Windows WeChat flash notices and never embeds notice text",
            ChatRestore.Decide(Flash(), true, true) is { Kind: ChatRestoreKind.Restore, Uri: "weixin://" }
            && ChatFlashApps.All.Where(app => app.RestoreUri is not null).Select(app => app.Id).SequenceEqual(["wechat"])
            && input is not null && ChatRestore.Decide(new Notice { AppKey = input.AppKey, Origin = input.Origin }, true, true).Kind == ChatRestoreKind.Restore
            && ChatRestore.Decide(new Notice { AppKey = "flash:wechat", Origin = NoticeOrigin.Windows, Title = "weixin://evil", Body = "?x=1" }, true, true).Uri == "weixin://"
            && ChatRestore.Decide(Flash(), false, true) == ChatRestoreDecision.Fallback
            && ChatRestore.Decide(Flash(), true, false) == ChatRestoreDecision.Fallback
            && ChatRestore.Decide(Flash("feishu"), true, true).Kind == ChatRestoreKind.Fallback
            && ChatRestore.Decide(Flash("WECHAT"), true, true).Kind == ChatRestoreKind.Fallback
            && ChatRestore.Decide(Flash(), true, true, [new("wechat", "微信", "WeChat", ["Weixin.exe"], false, ChatRestore.WeChatUri)]).Kind == ChatRestoreKind.Fallback
            && ChatRestore.Decide(new Notice { AppKey = "windows:Weixin", Origin = NoticeOrigin.Windows }, true, true).Kind == ChatRestoreKind.Fallback
            && ChatRestore.Decide(Flash(origin: NoticeOrigin.Wsl), true, true).Kind == ChatRestoreKind.Fallback
            && ChatRestore.Decide(null, true, true).Kind == ChatRestoreKind.Fallback);
    }

    private static void Calls(Action<string, bool> check)
    {
        var reg = new FakeRegistry(true); var launch = new FakeLauncher();
        bool ok = ChatRestore.TryRestore(Flash(), true, reg, launch) && launch.Launched.SequenceEqual(["weixin://"]) && reg.Asked.SequenceEqual(["weixin"]);

        var offReg = new FakeRegistry(true); var offLaunch = new FakeLauncher();
        bool skippedOff = !ChatRestore.TryRestore(Flash(), false, offReg, offLaunch) && offReg.Asked.Count == 0 && offLaunch.Launched.Count == 0
            && !ChatRestore.TryRestore(new Notice { AppKey = "windows:x", Origin = NoticeOrigin.Windows }, true, offReg, offLaunch)
            && !ChatRestore.TryRestore(Flash("qq"), true, offReg, offLaunch) && offReg.Asked.Count == 0;

        var unregLaunch = new FakeLauncher();
        var regThrowLaunch = new FakeLauncher();
        var failLaunch = new FakeLauncher(result: false);
        var throwLaunch = new FakeLauncher(throws: true);
        check("Restore calls: launches constant once on match, skips registry/launch when ineligible, and swallows failures safely",
            ok && skippedOff
            && !ChatRestore.TryRestore(Flash(), true, new FakeRegistry(false), unregLaunch) && unregLaunch.Launched.Count == 0
            && !ChatRestore.TryRestore(Flash(), true, new FakeRegistry(true, throws: true), regThrowLaunch) && regThrowLaunch.Launched.Count == 0
            && !ChatRestore.TryRestore(Flash(), true, new FakeRegistry(true), failLaunch) && failLaunch.Launched.Count == 1
            && !ChatRestore.TryRestore(Flash(), true, new FakeRegistry(true), throwLaunch) && throwLaunch.Launched.Count == 1);
    }
}
