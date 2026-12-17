using System.Text;
using BrimDeck.Core;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;

// brim's command line ("brim <object> <action>"), what it adds to the protocol (buttons, waiting for an answer, a slot, a
// backlight color, notices kept off the list), CommandPath registry PATH handling, and what BrimDeck's core makes of them.
internal static class BrimCliTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);

    public static void Run(Action<string, bool> check)
    {
        Commands(check);
        Options(check);
        Json(check);
        Wire(check);
        Intake(check);
        Hub(check);
        Buttons(check);
        Coordinator(check);
        ListAndRemove(check);
        PathRegistry(check);
    }

    // brim notify list, remove, and close or remove by the id list gives.
    private static void ListAndRemove(Action<string, bool> check)
    {
        check("List/Remove CLI: parses list/remove/close flags, ignores BRIM_SOURCE on list, and validates targets",
            Brim("notify", "list") is { Kind: NotifyCommandKind.List, JsonOutput: false, Message: { Type: NoticeTypes.List, AppName: null } }
            && Brim("notify", "list", "--json", "-s", "ci") is { Kind: NotifyCommandKind.List, JsonOutput: true, Message.AppName: "ci" }
            && BrimCommandLine.Parse(["notify", "list"], "Claude Code").Message?.AppName is null
            && Brim("notify", "remove", "deploy", "-s", "ci") is { Kind: NotifyCommandKind.Send, Message: { Type: NoticeTypes.Remove, ReplaceId: "deploy", AppName: "ci" } }
            && Brim("notify", "remove", "--notice", "abc").Message is { Type: NoticeTypes.Remove, NoticeId: "abc", ReplaceId: null }
            && Brim("notify", "close", "--notice", "abc").Message is { Type: NoticeTypes.Notify, Stop: true, NoticeId: "abc" }
            && Brim("notify", "remove").Kind == NotifyCommandKind.Error && Brim("notify", "remove", "k", "--notice", "abc").Kind == NotifyCommandKind.Error
            && NoticeProtocol.Validate(new NoticeMessage { Type = NoticeTypes.Remove }) == "no-target"
            && NoticeProtocol.Validate(new NoticeMessage { Type = NoticeTypes.Remove, NoticeId = "a" }) is null);

        var hub = new NoticeHub();
        var mine = hub.Receive(Input("Deploying", "-k", "deploy", "-s", "ci", "--context", "main"), T0).Notice!;
        var other = hub.Receive(Input("Tests passed", "-s", "ci"), T0.AddSeconds(1)).Notice!;
        var app = hub.Receive(new NoticeInput { Origin = NoticeOrigin.Windows, AppKey = "windows:QQ", AppName = "QQ", InstanceKey = "windows:QQ:7:1", Title = "Alice", Body = "Code 482913 is your verification code" }, T0.AddSeconds(2)).Notice!;
        var unlisted = hub.Receive(Input("Switched", "--no-history"), T0.AddSeconds(3)).Notice!;
        var cli = NoticeEntries.Of(hub.Notices, all: false, null, codes: false, _ => false, n => n == other);
        var all = NoticeEntries.Of(hub.Notices, all: true, null, codes: true, n => n == app, _ => false);
        check("List entries: respects CLI scope, hides unlisted notices, masks verification codes when requested, and checks Reachable",
            cli is [{ Title: "Tests passed", Waiting: true, Origin: "cli" }, { Title: "Deploying", Key: "deploy", Context: "main", Source: "ci", Unread: true }]
            && !cli.Any(e => e.Id == unlisted.Id)
            && all.Count == 3 && all[0] is { Origin: "windows", Source: "QQ", Shown: true } first && !first.Body.Contains("482913")
            && NoticeEntries.Of(hub.Notices, true, "qq", false, _ => false, _ => false) is [{ Body: var body }] && body.Contains("482913")
            && !NoticeEntries.Reachable(app, false) && NoticeEntries.Reachable(app, true) && NoticeEntries.Reachable(mine, false));

        var big = Enumerable.Range(0, 40).Select(i => new NoticeEntry { Id = "n" + i.ToString("D2"), Title = "t", Body = new string('x', 3000), ReceivedAt = T0.AddSeconds(-i) }).ToList();
        var pages = new List<NoticeMessage>();
        string? cursor = null;
        do { var page = NoticeProtocol.ListPage(big, cursor, NoticeScopes.Cli, "e"); pages.Add(page); cursor = page.Cursor; } while (cursor is not null && pages.Count < 50);
        var firstPage = NoticeProtocol.ListPage(big, null, NoticeScopes.Cli, null);
        big.RemoveAt(1);
        var resumed = NoticeProtocol.ListPage(big, firstPage.Cursor, NoticeScopes.Cli, null);
        check("List pagination: splits into valid frames in order and survives mid-iteration removals or bad cursors",
            pages.Count > 1 && pages.All(p => NoticeProtocol.Fits(p) && p is { EventId: "e", Scope: NoticeScopes.Cli })
            && pages.SelectMany(p => p.Notices!).Select(e => e.Id).SequenceEqual(Enumerable.Range(0, 40).Select(i => "n" + i.ToString("D2")))
            && resumed.Notices![0].Id == "n" + firstPage.Notices!.Count.ToString("D2")
            && NoticeProtocol.ListPage(big, "garbage", NoticeScopes.Cli, null).Notices![0].Id == "n00");

        var byOtherSource = NoticeIntake.FromPipe(Brim("notify", "remove", "deploy").Message!, T0);
        var closeApp = hub.Receive(NoticeIntake.FromPipe(Brim("notify", "close", "--notice", app.Id).Message!, T0), T0.AddSeconds(4));
        var closeMine = hub.Receive(NoticeIntake.FromPipe(Brim("notify", "close", "--notice", mine.Id).Message!, T0), T0.AddSeconds(5));
        check("Remove/Close targeting: key matches own source only; close by id closes CLI notice and leaves app notice alone",
            hub.Target(byOtherSource) is null && hub.Target(NoticeIntake.FromPipe(Brim("notify", "remove", "deploy", "-s", "ci").Message!, T0)) == mine
            && hub.Target(NoticeIntake.FromPipe(Brim("notify", "remove", "--notice", app.Id).Message!, T0)) == app
            && closeApp is { Receipt: NoticeReceipt.Filtered, Reason: "no-timer" } && app.SourcePresent
            && closeMine is { Receipt: NoticeReceipt.Updated } && closeMine.Notice == mine && !mine.SourcePresent);
    }

    private static NotifyCommand Brim(params string[] args) => BrimCommandLine.Parse(args);

    private static void Commands(Action<string, bool> check)
    {
        var close = Brim("notify", "close", "deploy", "-s", "ci");
        var old = NotifyCommandLine.Parse(["close", "deploy", "-s", "ci"]);
        check("brim: notify send/close, BRIM_SOURCE precedence, and wire equivalence with brim-notify",
            Brim("notify", "send", "Done", "All tests passed") is { Kind: NotifyCommandKind.Send, Message: { Title: "Done", Body: "All tests passed", AppName: BrimCommandLine.DefaultSource, Origin: "cli" } }
            && BrimCommandLine.Parse(["notify", "send", "x"], "Claude Code").Message?.AppName == "Claude Code"
            && BrimCommandLine.Parse(["notify", "send", "x", "-s", "ci"], "Claude Code").Message?.AppName == "ci"
            && Encoding.UTF8.GetString(NoticeProtocol.Serialize(close.Message!)) == Encoding.UTF8.GetString(NoticeProtocol.Serialize(old.Message!)));

        check("brim: timer, stopwatch, event, run, status, help, version and unknown verb errors",
            Brim("timer", "start", "25m", "Tea").Message is { Kind: NoticeTimes.Countdown, Title: "Tea", InMs: 25 * 60_000 }
            && Brim("timer", "stop", "tea").Message is { Stop: true, ReplaceId: "tea" }
            && Brim("stopwatch", "start", "Build").Message?.Kind == NoticeTimes.Stopwatch && Brim("stopwatch", "stop", "b").Message?.Stop == true
            && Brim("event", "add", "Weekly", "--at", "15:00").Message?.Kind == NoticeTimes.Event && Brim("event", "remove", "weekly").Message is { Stop: true, ReplaceId: "weekly" }
            && Brim("run", "--", "make", "test") is { Kind: NotifyCommandKind.Run, Program: ["make", "test"] }
            && Brim("status", "--json") is { Kind: NotifyCommandKind.Status, JsonOutput: true }
            && Brim().Kind == NotifyCommandKind.Help && Brim("--version").Kind == NotifyCommandKind.Version
            && Brim("Done").Kind == NotifyCommandKind.Error && Brim("timer", "pause").Kind == NotifyCommandKind.Error
            && NotifyCommandLine.Parse(["Done"]).Message is { Title: "Done", AppName: "brim-notify" });
    }

    private static void Options(Action<string, bool> check)
    {
        check("Options: parses levels (names/numbers) and maps every level alias",
            Brim("notify", "send", "x", "-l", "0").Message?.Level == "silent" && Brim("notify", "send", "x", "-l", "1").Message?.Level == "plain"
            && Brim("notify", "send", "x", "-l", "2").Message?.Level == "flash" && Brim("notify", "send", "x", "-l", "3").Message?.Level == "persistent"
            && Brim("notify", "send", "x", "-l", "4").Kind == NotifyCommandKind.Error
            && NoticeKeys.Level("flash") == NoticeLevel.Glow && NoticeKeys.Level("lively") == NoticeLevel.Glow && NoticeKeys.Level("4") == NoticeLevel.Auto);

        var full = Brim("notify", "send", "x", "-k", "job", "--context", "repo · main", "--slot", "Music", "--glow", "#e5c890", "--image", @"C:\a.png", "--timeout", "5m", "--no-history");
        check("Options: parses metadata flags, --icon none, -r/--key aliases, and refuses invalid slot/color/timeout",
            full.Message is { ReplaceId: "job", Context: "repo · main", Slot: "music", Glow: "#E5C890", Picture: @"C:\a.png", TimeoutMs: 300_000, History: false, Wait: null }
            && Brim("notify", "send", "x", "--icon", "none").Message is { HideIcon: true, Icon: null }
            && Brim("notify", "send", "x", "-r", "a").Message?.ReplaceId == "a" && Brim("notify", "send", "x", "--key=b").Message?.ReplaceId == "b"
            && Brim("notify", "send", "x", "--slot", "left").Kind == NotifyCommandKind.Error && Brim("notify", "send", "x", "--glow", "red").Kind == NotifyCommandKind.Error
            && Brim("notify", "send", "x", "--timeout", "2h").Kind == NotifyCommandKind.Error && Brim("notify", "send", "x", "--timeout", "0s").Kind == NotifyCommandKind.Error);

        var buttons = Brim("notify", "send", "Run?", "--action", "allow=Allow", "--action", "deny=Deny it", "--copy", "Copy=a=b", "--open", "Docs=https://example.com/x");
        check("Options: buttons preserve order, infer Wait only for reply actions, and reject malformed or misplaced flags",
            buttons.Message is { Wait: true, Actions: [{ Key: "allow", Style: NoticeActionTypes.Primary }, { Key: "deny", Style: null }, { Type: NoticeActionTypes.Copy, Value: "a=b" }, { Type: NoticeActionTypes.Open, Value: "https://example.com/x" }] }
            && Brim("notify", "send", "Code", "--copy", "Copy=482913").Message is { Wait: null, Actions.Count: 1 }
            && Brim("notify", "send", "Code", "--copy", "Copy=482913", "--wait").Message?.Wait == true
            && Brim("notify", "send", "x", "--action", "allow").Kind == NotifyCommandKind.Error && Brim("notify", "send", "x", "--copy", "Copy=").Kind == NotifyCommandKind.Error
            && Brim("timer", "start", "5m", "--wait").Kind == NotifyCommandKind.Error && Brim("stopwatch", "start", "--slot", "music").Kind == NotifyCommandKind.Error);
    }

    private static void Json(Action<string, bool> check)
    {
        var send = Brim("notify", "send", "--json", "-", "-l", "3");
        var file = NoticeProtocol.Deserialize("""{"title":"From file","body":"b","appName":"Hook","level":"plain","distro":"Ubuntu","nativeId":"7","stop":true,"actions":[{"key":"ok","label":"OK"}]}"""u8)!;
        var whole = NotifyCommandLine.Combine(file, send.Message!, "brim");
        var copyOnly = NotifyCommandLine.Combine(NoticeProtocol.Deserialize("""{"title":"t","actions":[{"key":"c","label":"Copy","type":"copy","value":"1"}]}"""u8)!, new NoticeMessage(), "brim");
        check("JSON: CLI overrides file, drops privileged fields, infers Wait, and rejects empty notices",
            send is { Kind: NotifyCommandKind.Send, JsonInput: "-" }
            && whole is { Title: "From file", Body: "b", AppName: "Hook", Level: "persistent", Distro: null, NativeId: null, Stop: null, Origin: "cli", Wait: true }
            && copyOnly is { Wait: null, AppName: "brim" }
            && NotifyCommandLine.Combine(NoticeProtocol.Deserialize("""{"level":"plain"}"""u8)!, new NoticeMessage(), "brim") is null
            && NotifyCommandLine.Combine(NoticeProtocol.Deserialize("{}"u8)!, new NoticeMessage { Title = "t" }, "brim") is { Title: "t" });
    }

    // What is piped in or read from a file in the PC's code page rather than UTF-8. Run after MailTests: reading such bytes
    // registers the code pages for the whole process, which would hide a mail watch that forgot to.
    public static void Input(Action<string, bool> check)
    {
        byte[] gbk = [.. "{\"title\":\""u8, 0xB2, 0xE2, 0xCA, 0xD4, .. "\"}"u8];
        byte[] utf8 = Encoding.UTF8.GetBytes("{\"title\":\"测试\"}");
        check("Input: UTF-8 is returned unchanged while non-UTF-8 GBK bytes decode via PC code page (skipping 0 and 65001)",
            ReferenceEquals(InputText.Utf8(utf8, [936]), utf8) && ReferenceEquals(InputText.Utf8(utf8, file: true), utf8)
            && InputText.Utf8(gbk, [0, 65001, 936]).SequenceEqual(utf8)
            && NoticeProtocol.Deserialize(InputText.Utf8(gbk, [936]))?.Title == "测试");
        check("Input: undecodable bytes or empty code page list stay unchanged",
            InputText.Utf8([0x7B, 0x81], [936]) is [0x7B, 0x81] && ReferenceEquals(InputText.Utf8(gbk, []), gbk));
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        // Representative double-byte (GBK 936) and single-byte (Windows-1252) code pages.
        foreach (var (page, words) in new[] { (936, "测试"), (1252, "café") })
        {
            string json = "{\"title\":\"" + words + "\"}";
            byte[] bytes = Encoding.GetEncoding(page).GetBytes(json);
            check($"Input: code page {page} decodes to UTF-8", !System.Text.Unicode.Utf8.IsValid(bytes) && InputText.Utf8(bytes, [page]).SequenceEqual(Encoding.UTF8.GetBytes(json)));
        }
    }

    private static void Wire(Action<string, bool> check)
    {
        string Text(NoticeMessage message) => Encoding.UTF8.GetString(NoticeProtocol.Serialize(message));
        var plain = Text(new NoticeMessage { Title = "t" });
        var sent = new NoticeMessage { Title = "t", Slot = "music", Glow = "#E5C890", Context = "c", Wait = true, TimeoutMs = 60_000, History = false, Actions = [new() { Key = "a", Label = "A", Type = "copy", Value = "v", Style = "primary" }] };
        var back = NoticeProtocol.Deserialize(NoticeProtocol.Serialize(sent))!;
        check("Wire: omits unset fields for backward compat and round-trips all fields",
            new[] { "slot", "glow", "context", "picture", "hideIcon", "history", "wait", "timeoutMs", "waiting" }.All(name => !plain.Contains('"' + name + '"'))
            && back is { Slot: "music", Glow: "#E5C890", Context: "c", Wait: true, TimeoutMs: 60_000, History: false, Actions: [{ Key: "a", Value: "v", Style: "primary" }] }
            && NoticeProtocol.Validate(back) is null);

        var longValue = new NoticeMessage { Title = "t", Slot = new string('s', 200), Context = new string('c', 900), Actions = [new() { Key = "k", Label = "L", Type = "copy", Value = new string('v', 5000) }] };
        var result = new NoticeMessage { Type = NoticeTypes.Result, Result = NoticeWaits.Action, ActionKey = "allow", EventId = "e1" };
        check("Wire: validates timeout bounds, clips over-long fields, and serializes result frames",
            NoticeProtocol.Validate(new NoticeMessage { Title = "t", TimeoutMs = 10 }) == "bad-timeout"
            && NoticeProtocol.Validate(new NoticeMessage { Title = "t", TimeoutMs = NoticeProtocol.MaxTimeoutMs + 1 }) == "bad-timeout"
            && NoticeProtocol.Validate(longValue) is null && longValue.Slot!.Length == NoticeTimes.MaxText && longValue.Context!.Length == NoticeProtocol.MaxField
            && longValue.Actions![0].Value!.Length == NoticeProtocol.MaxActionValue
            && NoticeProtocol.Validate(result) is null && Text(result).Contains("\"actionKey\":\"allow\""));
    }

    private static NoticeInput Input(params string[] args) => NoticeIntake.FromPipe(Brim(["notify", "send", .. args]).Message!, T0);

    private static void Intake(Action<string, bool> check)
    {
        var asked = Input("Run?", "--action", "allow=Allow", "--action", "deny=Deny", "--timeout", "5m", "-c", "warning", "--glow", "#e5c890", "--context", " repo\nmain ");
        var noWait = Brim("notify", "send", "Done", "--action", "ok=OK").Message!;
        noWait.Wait = false;
        check("Intake: preserves awaited actions/metadata and drops reply actions when not waiting",
            asked is { Awaited: true, Timeout.TotalMinutes: 5, Glow: "#E5C890", Context: "repo main", Category: NoticeCategory.Warning, Actions: [{ Key: "allow", Kind: NoticeActionKind.Reply, Primary: true }, { Key: "deny" }] }
            && (asked.Capabilities & NoticeCapabilities.Actions) != 0
            && NoticeIntake.FromPipe(noWait, T0) is { Awaited: false, Actions.Count: 0, Capabilities: NoticeCapabilities.None });

        var copies = Input("Code", "482913", "--copy", "Copy=482913", "--open", "Site=https://example.com/a b", "--open", @"Log=C:\logs\run.txt", "--open", "App=app:Microsoft.WindowsCalculator_8wekyb3d8bbwe!App");
        check("Intake: copy/open actions stay without waiting; OpenTarget rejects unsafe schemes and WSL opens web only",
            copies is { Awaited: false, Actions: [{ Kind: NoticeActionKind.Copy, Value: "482913" }, { Kind: NoticeActionKind.Open, Value: "https://example.com/a%20b" }, { Kind: NoticeActionKind.Open, Value: @"C:\logs\run.txt" }, { Kind: NoticeActionKind.Open, Value: "app:Microsoft.WindowsCalculator_8wekyb3d8bbwe!App" }] }
            && NoticeIntake.OpenTarget("file:///C:/x.txt", null) is null && NoticeIntake.OpenTarget("ms-settings:display", null) is null
            && NoticeIntake.OpenTarget(@"\\server\share\x", null) is null && NoticeIntake.OpenTarget(@"..\x.txt", null) is null
            && NoticeIntake.OpenTarget("cmd /c calc", null) is null && NoticeIntake.OpenTarget("app:C:\\Windows\\notepad.exe", null) is null
            && NoticeIntake.OpenTarget("javascript:alert(1)", null) is null && Input("x", "--open", "Bad=ftp://example.com").Actions.Count == 0
            && NoticeIntake.OpenTarget("https://example.com", "Ubuntu") == "https://example.com/"
            && NoticeIntake.OpenTarget(@"C:\logs\run.txt", "Ubuntu") is null && NoticeIntake.OpenTarget("app:Calc", "Ubuntu") is null);

        check("Intake: executable files are detected so opening reveals them in their folder instead of running",
            NoticeIntake.Runs(@"C:\tools\setup.exe") && NoticeIntake.Runs(@"C:\x\run.BAT") && NoticeIntake.Runs(@"C:\x\link.lnk")
            && NoticeIntake.Runs(@"C:\x\script.ps1") && NoticeIntake.Runs(@"C:\x\noextension") && NoticeIntake.Runs(@"C:\x\trick.exe. ")
            && !NoticeIntake.Runs(@"C:\logs\run.txt") && !NoticeIntake.Runs(@"C:\x\report.html") && !NoticeIntake.Runs(@"C:\x\photo.png"));

        var many = Brim("notify", "send", "x", "--copy", "A=1", "--copy", "B=2", "--copy", "C=3", "--copy", "D=4", "--copy", "E=5").Message!;
        var timer = Brim("timer", "start", "5m").Message!; timer.Wait = true;
        check("Intake: caps plain notices at 4 deduplicated buttons, maps slots/colors, and forbids waiting on timers",
            NoticeIntake.FromPipe(many, T0).Actions.Count == NoticeIntake.MaxButtons
            && NoticeIntake.FromPipe(new NoticeMessage { Title = "t", Actions = [new() { Key = "a", Label = "A", Type = "copy", Value = "1" }, new() { Key = "a", Label = "B", Type = "copy", Value = "2" }] }, T0).Actions is [{ Label: "A" }]
            && Input("x", "--no-history", "--action", "a=A") is { Unlisted: false, Awaited: true }
            && Input("x", "--slot", "usage") is { Slot: NoticeSlot.Usage } && NoticeKeys.Part(NoticeSlot.Usage) == CompactPart.Rings && NoticeKeys.Part(NoticeSlot.Island) is null
            && NoticeKeys.Color("#a1b2c3") == "#A1B2C3" && NoticeKeys.Color("#gggggg") is null
            && !NoticeIntake.Waits(timer) && !NoticeIntake.FromPipe(timer, T0).Awaited);

        var agent = NoticeIntake.FromAgent(new NoticeMessage { Origin = "cli", Title = "t", AppName = "hook", Wait = true, Actions = [new() { Key = "ok", Label = "OK" }, new() { Key = "o", Label = "Open", Type = "open", Value = @"C:\x.txt" }] }, "Ubuntu", false, T0);
        var desktop = NoticeIntake.FromAgent(new NoticeMessage { Origin = "dbus", Title = "t", AppName = "app", NativeId = "3", Actions = [new() { Key = "default", Label = "Open" }, new() { Key = "r", Label = "Reply", Type = "copy", Value = "x" }] }, "Ubuntu", true, T0);
        check("Intake: WSL CLI blocks Windows open paths and D-Bus actions always map to Reply",
            agent is { Awaited: true, AppKey: "cli:Ubuntu:hook", Actions: [{ Key: "ok", Kind: NoticeActionKind.Reply }] }
            && desktop.Actions is [{ Key: "default", Kind: NoticeActionKind.Reply }, { Key: "r", Kind: NoticeActionKind.Reply, Value: null }]);
    }

    private static void Hub(Action<string, bool> check)
    {
        var hub = new NoticeHub();
        int changes = 0; hub.Changed += () => changes++;
        var shown = hub.Receive(Input("Switched to headphones", "--no-history", "-k", "out"), T0);
        var again = hub.Receive(Input("Switched to speakers", "--no-history", "-k", "out"), T0.AddSeconds(1));
        var closed = hub.Receive(NoticeIntake.FromPipe(Brim("notify", "close", "out").Message!, T0), T0.AddSeconds(2));
        for (int i = 0; i < NoticeHub.MaxUnlisted + 5; i++) hub.Receive(Input("n" + i, "--no-history"), T0.AddSeconds(3));
        var last = hub.Receive(Input("last", "--no-history"), T0.AddSeconds(4));
        check("Hub: unlisted notices show, update by key, close, cap at MaxUnlisted, and stay out of history",
            shown is { Receipt: NoticeReceipt.Accepted, Present: true, Notice.Unlisted: true } && changes == 0 && hub.Notices.Count == 0
            && again is { Receipt: NoticeReceipt.Updated, Present: true } && again.Notice == shown.Notice && again.Notice!.Title == "Switched to speakers"
            && closed.Receipt == NoticeReceipt.Updated && hub.Find(shown.Notice!.Id) is null
            && hub.Find(last.Notice!.Id) is not null && hub.Delete(last.Notice.Id) && hub.Find(last.Notice.Id) is null);

        var asked = hub.Receive(Input("Run?", "dotnet test", "-k", "perm", "--action", "allow=Allow", "--action", "deny=Deny", "--copy", "Copy=dotnet test"), T0.AddSeconds(5));
        var waiting = asked.Notice!;
        bool persistent = waiting.Awaited && NoticeLevels.Resolve(waiting, new NoticeAppRule { Level = NoticeLevel.Plain }, T0) == NoticeLevel.Persistent
            && NoticeLevels.Resolve(waiting, new NoticeAppRule { Level = NoticeLevel.Silent }, T0) == NoticeLevel.Silent;
        hub.Answered(waiting.Id);
        bool answered = !waiting.Awaited && !waiting.SourcePresent && (waiting.Capabilities & NoticeCapabilities.Actions) == 0
            && NoticeLevels.Resolve(waiting, null, T0) != NoticeLevel.Persistent && waiting.Actions.Any(a => a.Kind == NoticeActionKind.Copy);
        var reasked = hub.Receive(Input("Run?", "dotnet test", "-k", "perm", "--action", "allow=Allow"), T0.AddSeconds(9));
        check("Hub: awaited notice stays persistent unless silenced, clears wait/reply actions when answered, and re-awaits if asked again",
            persistent && answered && reasked is { Present: true, Receipt: NoticeReceipt.Updated } && reasked.Notice == waiting && waiting.Awaited);
    }

    private static void Buttons(Action<string, bool> check)
    {
        check("Buttons: OnIsland, HoverStays, and HoverDelay rules across forms and agent asks",
            NoticeActions.OnIsland(clickToExpand: true, 0, IslandForm.Capsule, false)
            && NoticeActions.OnIsland(false, NoticeActions.HoverDelayForButtons, IslandForm.Notch, false)
            && !NoticeActions.OnIsland(false, NoticeActions.HoverDelayForButtons - 1, IslandForm.Notch, false)
            && !NoticeActions.OnIsland(true, 0, IslandForm.Line, false) && !NoticeActions.OnIsland(true, 900, IslandForm.Capsule, true)
            && NoticeActions.OnIsland(false, 0, IslandForm.Capsule, false, hoverStays: true)
            && NoticeActions.HoverStays(true, IslandForm.Notch, false) && !NoticeActions.HoverStays(true, IslandForm.Line, false)
            && NoticeActions.OnIsland(false, 0, IslandForm.Capsule, false, ask: true)
            && NoticeActions.HoverDelay(0, ask: true) == NoticeActions.HoverDelayForButtons && NoticeActions.HoverDelay(900, ask: true) == 900);

        NoticeAction allow = new("allow", "Allow", Primary: true), deny = new("deny", "Deny"), copy = new("c", "Copy", NoticeActionKind.Copy, "x");
        NoticeOption Option(string key) => new() { Key = key, Label = "Option " + key };
        NoticeQuestion Question(string id, bool multi, params string[] keys) => new() { Id = id, Question = "Which?", MultiSelect = multi, AllowOther = true, Options = [.. keys.Select(Option)] };
        check("Buttons: Pick priority, Fit degradation, ForApproval, ForQuestions, and NoticeTones.Glow",
            NoticeActions.Pick([deny, allow, copy], hasCode: true, canOpen: true) is [{ Action.Key: "allow", Primary: true }, { Action.Key: "deny" }]
            && NoticeActions.Pick([], hasCode: true, canOpen: true) is [{ Kind: NoticeActions.ButtonKind.CopyCode, Primary: true }, { Kind: NoticeActions.ButtonKind.OpenApp }]
            && NoticeActions.Fit([50, 40], 6, 300, 96) == 2 && NoticeActions.Fit([50, 40], 6, 190, 96) == 1 && NoticeActions.Fit([50, 40], 6, 140, 96) == 0
            && NoticeActions.ForApproval([allow, deny, new("always", "Always"), new("terminal", "Term")]) is [{ Action.Key: "allow", Primary: true }, { Action.Key: "deny" }]
            && NoticeActions.ForQuestions([Question("0", false, "0", "1", "2")]) is { Count: 3 } q && q[1].Answer!.Keys is ["1"]
            && NoticeActions.ForQuestions([Question("0", true, "0", "1")]) is [{ Kind: NoticeActions.ButtonKind.Page }]
            && NoticeActions.ForQuestions([Question("0", false, "0", "1", "2", "3")]) is [{ Kind: NoticeActions.ButtonKind.Page }]
            && NoticeTones.Glow(new Notice { Glow = "#112233", Category = NoticeCategory.Error }) == "#112233"
            && NoticeTones.Glow(new Notice { Category = NoticeCategory.Error }) == NoticeTones.Error && NoticeTones.Glow(new Notice { Category = NoticeCategory.Message }) is null);
    }

    private static void Coordinator(Action<string, bool> check)
    {
        var coordinator = new AttentionCoordinator();
        AttentionItem Item(string key, TimeSpan? limit) => new() { Lane = "main", Kind = AttentionKind.Notice, Key = key, Level = NoticeLevel.Persistent, Limit = limit, Duration = TimeSpan.FromSeconds(6) };
        coordinator.Submit(Item("a", TimeSpan.FromMinutes(10)), T0);
        var other = new AttentionCoordinator();
        other.Submit(Item("b", null), T0);
        bool def = other.NextDeadline(T0) == T0 + AttentionCoordinator.PersistentLimit;
        other.Submit(Item("b", TimeSpan.FromMinutes(1)), T0.AddSeconds(5));
        check("Coordinator: persistent notices honor custom, default, and updated timeout limits",
            coordinator.NextDeadline(T0) == T0.AddMinutes(10) && coordinator.Tick(T0.AddMinutes(10)).Any(c => c.Ended?.Key == "a")
            && def && other.Current("main")?.Limit == TimeSpan.FromMinutes(1));
    }

    // Merged from CommandPathTests.cs: PATH registry entry detection, addition, and removal.
    private static void PathRegistry(Action<string, bool> check)
    {
        const string app = @"C:\Users\Li\AppData\Local\Programs\BrimDeck";
        static string Expand(string text) => text.Replace("%LOCALAPPDATA%", @"C:\Users\Li\AppData\Local", StringComparison.OrdinalIgnoreCase).Replace("%TOOLS%", @"D:\tools", StringComparison.OrdinalIgnoreCase);
        string path = @"C:\Windows\system32;C:\Windows;%TOOLS%\bin;""C:\Program Files\Some;Tool\bin""";

        check("PATH: Contains matches case/slashes/quotes/env-vars, respects quoted semicolons, and rejects partial prefixes",
            !CommandPath.Contains(path, app, Expand) && !CommandPath.Contains(null, app, Expand)
            && CommandPath.Contains(path + ";" + app.ToUpperInvariant() + "\\", app, Expand)
            && CommandPath.Contains("\"" + app.Replace('\\', '/') + "\";" + path, app, Expand)
            && CommandPath.Contains(path + @";%LOCALAPPDATA%\Programs\BrimDeck", app, Expand)
            && !CommandPath.Contains(app + "2;" + app + @"\bin", app, Expand)
            && CommandPath.Contains(path, @"C:\Program Files\Some;Tool\bin", Expand) && !CommandPath.Contains(path, @"C:\Program Files\Some", Expand));

        check("PATH: With appends once, preserves existing entries, and quotes paths containing semicolons",
            CommandPath.With(path, app, Expand) == path + ";" + app && CommandPath.With(null, app, Expand) == app
            && CommandPath.With(@"%LOCALAPPDATA%\Programs\BrimDeck;" + path, app, Expand) == @"%LOCALAPPDATA%\Programs\BrimDeck;" + path
            && CommandPath.With(@"C:\Windows", @"D:\a;b", Expand) == @"C:\Windows;""D:\a;b""");

        check("PATH: Without removes all spellings leaving other entries intact and round-trips With",
            CommandPath.Without(app + "\\;" + path + ";\"" + app + "\"", app, Expand) == path
            && CommandPath.Without(CommandPath.With(path, app, Expand), app, Expand) == path
            && CommandPath.Without(null, app, Expand) == "");

        check("PATH: entries are split as written, other folders are left alone, and nothing is added twice",
            CommandPath.Entries(path).SequenceEqual([@"C:\Windows\system32", @"C:\Windows", @"%TOOLS%\bin", @"""C:\Program Files\Some;Tool\bin"""])
            && !CommandPath.Contains("", app, Expand) && CommandPath.Contains(" " + app + " ", app + "\\", Expand) && CommandPath.Contains(path, @"D:\tools\bin", Expand)
            && !CommandPath.Contains(@"C:\Users\Li\AppData\Local\Programs", app, Expand)
            && CommandPath.With(path + ";", app, Expand) == path + ";" + app && CommandPath.With("", app, Expand) == app
            && CommandPath.With(path + ";" + app.ToUpperInvariant() + "\\", app, Expand) == path + ";" + app.ToUpperInvariant() + "\\"
            && CommandPath.Contains(@"C:\Windows;""D:\a;b""", @"D:\a;b", Expand)
            && CommandPath.Without(path + ";" + app, app, Expand) == path && CommandPath.Without(path, app, Expand) == path
            && CommandPath.Without(app, app, Expand) == "" && CommandPath.Without(path, "", Expand) == path);

        check("PATH: handles blank folders, drive roots, and default system environment expansion",
            !CommandPath.Contains(path + ";;", "", Expand) && CommandPath.With(path, " ", Expand) == path
            && CommandPath.Contains(@"D:\;C:\Windows", @"D:\", Expand) && !CommandPath.Contains(@"D:\tools", @"D:\", Expand)
            && CommandPath.Contains(@"%SystemRoot%\system32", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "system32")));
    }
}
