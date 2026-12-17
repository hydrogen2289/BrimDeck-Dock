using System.Text;
using BrimDeck.Core;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;

// Notice levels, alignment, and what the protocol and brim-notify carry of them.
internal static class NoticeLevelTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);

    public static void Run(string root, Action<string, bool> check)
    {
        Resolve(check);
        Hub(check);
        Look(check);
        SettingsValues(root, check);
        WireAndCli(check);
    }

    private static Notice Made(NoticeCategory category = NoticeCategory.Message, NoticePriority priority = NoticePriority.Normal, NoticeLevel level = NoticeLevel.Auto,
        bool call = false, NoticeTiming? timing = null) => new() { AppKey = "windows:Chat", Title = "t", Category = category, Priority = priority, Level = level, Call = call, Timing = timing };

    private static NoticeLevel Of(Notice notice, NoticeAppRule? rule = null) => NoticeLevels.Resolve(notice, rule, T0);

    private static void Resolve(Action<string, bool> check)
    {
        check("Level: ordinary messages default to Glow; explicit sender levels (with Lively->Glow) are respected",
            Of(Made()) == NoticeLevel.Glow && Of(Made(NoticeCategory.Error, NoticePriority.High)) == NoticeLevel.Glow
            && Of(Made(NoticeCategory.Info, level: NoticeLevel.Lively)) == NoticeLevel.Glow
            && Of(Made(NoticeCategory.Error, level: NoticeLevel.Plain)) == NoticeLevel.Plain
            && Of(Made(level: NoticeLevel.Silent)) == NoticeLevel.Silent && Of(Made(level: NoticeLevel.Persistent)) == NoticeLevel.Persistent);

        var gone = Made(level: NoticeLevel.Persistent); gone.SourcePresent = false;
        var endedCall = Made(call: true); endedCall.SourcePresent = false;
        check("Level: active calls/alarms/ended-countdowns/events stay Persistent unless silenced, gone, or stopped",
            Of(Made(call: true, priority: NoticePriority.Low)) == NoticeLevel.Persistent
            && Of(Made(timing: new NoticeTiming { Kind = NoticeTimeKind.Alarm }, level: NoticeLevel.Plain)) == NoticeLevel.Persistent
            && Of(Made(timing: new NoticeTiming { Kind = NoticeTimeKind.Countdown, Native = true, Stage = 1 }, level: NoticeLevel.Silent)) == NoticeLevel.Persistent
            && Of(Made(timing: new NoticeTiming { Kind = NoticeTimeKind.Event })) == NoticeLevel.Persistent
            && Of(Made(timing: new NoticeTiming { Kind = NoticeTimeKind.Countdown, Native = true, EndsAt = T0.AddMinutes(5) })) == NoticeLevel.Glow
            && Of(Made(call: true), new NoticeAppRule { Level = NoticeLevel.Silent }) == NoticeLevel.Silent
            && Of(Made(), new NoticeAppRule { Level = NoticeLevel.Persistent }) == NoticeLevel.Glow
            && Of(gone) == NoticeLevel.Glow && Of(endedCall) == NoticeLevel.Glow
            && Of(Made(timing: new NoticeTiming { Kind = NoticeTimeKind.Alarm, Stopped = true })) == NoticeLevel.Glow);

        var settings = new NoticeLevelStyles();
        var own = new NoticeAppRule { Styles = new() { Flash = new() { Seconds = 12 } } };
        var chat = new NoticeAppRule { Styles = new() { Call = new() { Color = "#5DC98C" } } };
        var coordinator = new AttentionCoordinator();
        int rang = 0;
        for (int i = 0; i < 6; i++)
            rang += coordinator.Submit(new AttentionItem
            {
                Lane = "lane" + i, Kind = AttentionKind.Notice, Key = "alarm" + i, Group = AttentionCoordinator.GroupOf("windows:Clock", "Alarm " + i), Urgent = true,
                Priority = NoticePriority.High, Duration = TimeSpan.FromSeconds(5)
            }, T0).Count(change => change.Started is not null);
        check("Look & UrgentLimit: selects app/call/default styles and groups an app's alarms under UrgentLimit",
            NoticeLevelStyles.Of(NoticeLevel.Glow, own, settings).Seconds == 12
            && NoticeLevelStyles.Of(NoticeLevel.Lively, null, settings) == settings.Flash
            && NoticeLevelStyles.Of(NoticeLevel.Persistent, chat, settings, call: true) == chat.Styles.Call
            && NoticeLevelStyles.Of(NoticeLevel.Glow, chat, settings, call: true) == chat.Styles.Flash
            && rang == AttentionCoordinator.UrgentLimit);
    }

    private static NoticeInput Cli(string id, string? replace = null, NoticeLevel level = NoticeLevel.Auto, NoticeAlign? align = null, string title = "Deploy", bool stop = false) => new()
    {
        Origin = NoticeOrigin.Cli, AppKey = "cli:deploy", AppName = "deploy", InstanceKey = "cli::deploy:" + id, ReplaceKey = replace, Title = stop ? "" : title, Level = level, Align = align,
        StopTiming = stop
    };

    private static void Hub(Action<string, bool> check)
    {
        var rules = new Dictionary<string, NoticeAppRule> { ["windows:Quiet"] = new() { Key = "windows:Quiet", Level = NoticeLevel.Silent }, ["cli:deploy"] = new() { Key = "cli:deploy", Level = NoticeLevel.Lively } };
        var hub = new NoticeHub(key => rules.GetValueOrDefault(key));
        var silent = hub.Receive(Cli("s", level: NoticeLevel.Silent), T0);
        var quiet = hub.Receive(new NoticeInput { Origin = NoticeOrigin.Windows, AppKey = "windows:Quiet", AppName = "Quiet", InstanceKey = "q", Title = "Hi", Call = true }, T0);
        var timers = new NoticeHub(key => new NoticeAppRule { Key = key, Level = NoticeLevel.Silent });
        timers.Receive(NoticeIntake.FromPipe(NotifyCommandLine.Parse(["timer", "1m", "Tea"]).Message!, T0), T0);
        check("Hub: Silent sender or app rule suppresses presentation including calls and due countdowns",
            silent is { Receipt: NoticeReceipt.Accepted, Present: false } && quiet is { Receipt: NoticeReceipt.Accepted, Present: false }
            && timers.FireDue(T0.AddMinutes(1)).Count == 0 && timers.Notices.Single().Timing!.Stage == 1);

        rules.Remove("cli:deploy");
        var stay = hub.Receive(Cli("p1", "job", NoticeLevel.Persistent, NoticeAlign.Right), T0);
        var notice = stay.Notice!;
        bool initialOk = stay.Present && notice is { Level: NoticeLevel.Persistent, Align: NoticeAlign.Right };
        var same = hub.Receive(Cli("p2", "job", NoticeLevel.Persistent, NoticeAlign.Right), T0.AddSeconds(1));
        var closed = hub.Receive(Cli("p3", "job", stop: true), T0.AddSeconds(2));
        bool closedOk = closed.Receipt == NoticeReceipt.Updated && !notice.SourcePresent;
        bool closeAgainFiltered = hub.Receive(Cli("p4", "job", stop: true), T0.AddSeconds(3)) is { Receipt: NoticeReceipt.Filtered, Reason: "no-timer" };
        var again = hub.Receive(Cli("p6", "job", NoticeLevel.Persistent), T0.AddSeconds(4));
        var ordinary = hub.Receive(Cli("p7", "job"), T0.AddSeconds(5));
        var raised = hub.Receive(Cli("p8", "job", NoticeLevel.Persistent), T0.AddSeconds(6));
        check("Hub: persistent notice lifecycle (dedup, close, reopen, downgrade, re-upgrade)",
            initialOk && !same.Present && closedOk && closeAgainFiltered
            && again.Present && !ordinary.Present && raised.Present && Of(notice) == NoticeLevel.Persistent);

        var wire = new NoticeHub();
        NoticeOutcome Send(params string[] args)
        {
            var message = NotifyCommandLine.Parse(args).Message!;
            return NoticeProtocol.Validate(message) is null ? wire.Receive(NoticeIntake.FromPipe(message, T0), T0) : new(NoticeReceipt.Filtered, null, false, "invalid");
        }
        var sent = Send("Deploying", "-r", "deploy", "-l", "persistent", "--align", "left");
        var ended = Send("close", "deploy");
        var timer = Send("timer", "25m", "Tea", "-r", "tea");
        check("Hub: brim-notify persistent/close/stop flows through to hub",
            sent is { Present: true, Notice: { Level: NoticeLevel.Persistent, Align: NoticeAlign.Left } }
            && ended.Receipt == NoticeReceipt.Updated && !sent.Notice!.SourcePresent
            && Send("close", "tea").Receipt == NoticeReceipt.Updated && timer.Notice!.Timing!.Stopped);
    }

    private static void Look(Action<string, bool> check)
    {
        IslandForm[] forms = [IslandForm.Capsule, IslandForm.Notch, IslandForm.Line];
        IslandForm[] shapeForms = [IslandForm.Capsule, IslandForm.Notch];
        var unlit = new DeckSettings
        {
            NoticeStyles = new()
            {
                Text = new() { Motion = NoticeShapeMotion.Rebound, Liquid = true, Light = true },
                Flash = new() { Motion = NoticeShapeMotion.None, Liquid = false, Light = false },
                Stay = new() { Motion = NoticeShapeMotion.Rebound, Liquid = false, Light = false }
            }
        };
        unlit.Normalize();
        var ownRule = new NoticeAppRule { Styles = new() { Text = new() { Motion = NoticeShapeMotion.Rebound, Seconds = 9 }, Flash = new() { Seconds = 7 } } };
        check("Effect: resolves Still/Brighten/Glow/Liquid/LiquidOnly/Rebound/ReboundGlow and enforces level rules",
            NoticeLevels.Effect(NoticeLevel.Plain, false, IslandForm.Capsule) == NoticeEffect.Still
            && NoticeLevels.Effect(NoticeLevel.Plain, false, IslandForm.Line) == NoticeEffect.Brighten
            && shapeForms.All(f => NoticeLevels.Effect(NoticeLevel.Plain, false, f, motion: NoticeShapeMotion.Rebound) == NoticeEffect.Rebound)
            && NoticeLevels.Effect(NoticeLevel.Plain, false, IslandForm.Line, motion: NoticeShapeMotion.Rebound) == NoticeEffect.Brighten
            && NoticeLevels.Effect(NoticeLevel.Plain, true, IslandForm.Capsule, motion: NoticeShapeMotion.Rebound) == NoticeEffect.Rebound
            && NoticeLevels.Effect(NoticeLevel.Glow, true, IslandForm.Notch, light: true, motion: NoticeShapeMotion.Rebound) == NoticeEffect.Rebound
            && NoticeLevels.Effect(NoticeLevel.Plain, true, IslandForm.Capsule) == NoticeEffect.Still
            && NoticeLevels.Effect(NoticeLevel.Plain, true, IslandForm.Line, motion: NoticeShapeMotion.Rebound) == NoticeEffect.Brighten
            && forms.All(f => NoticeLevels.Effect(NoticeLevel.Glow, false, f) == NoticeEffect.Glow && NoticeLevels.Effect(NoticeLevel.Persistent, false, f) == NoticeEffect.Liquid)
            && forms.All(f => NoticeLevels.Effect(NoticeLevel.Glow, false, f, liquid: true, light: false) == NoticeEffect.LiquidOnly)
            && shapeForms.All(f => NoticeLevels.Effect(NoticeLevel.Glow, false, f, light: true, motion: NoticeShapeMotion.Rebound) == NoticeEffect.ReboundGlow)
            && shapeForms.All(f => NoticeLevels.Effect(NoticeLevel.Glow, false, f, light: false, motion: NoticeShapeMotion.Rebound) == NoticeEffect.Rebound)
            && NoticeLevels.Effect(NoticeLevel.Glow, false, IslandForm.Line, light: true, motion: NoticeShapeMotion.Rebound) == NoticeEffect.Glow
            && NoticeLevels.Effect(NoticeLevel.Glow, false, IslandForm.Line, light: false, motion: NoticeShapeMotion.Rebound) == NoticeEffect.Brighten
            && shapeForms.All(f => NoticeLevels.Effect(NoticeLevel.Glow, false, f, light: false, motion: NoticeShapeMotion.None) == NoticeEffect.Still)
            && NoticeLevels.Effect(NoticeLevel.Glow, false, IslandForm.Line, light: false, motion: NoticeShapeMotion.None) == NoticeEffect.Brighten
            && shapeForms.All(f => NoticeLevels.Effect(NoticeLevel.Persistent, false, f, light: true, motion: NoticeShapeMotion.Rebound) == NoticeEffect.ReboundGlow)
            && NoticeLevels.Effect(NoticeLevel.Persistent, false, IslandForm.Line, light: true, motion: NoticeShapeMotion.Rebound) == NoticeEffect.Glow
            && NoticeLevels.Effect(NoticeLevel.Lively, true, IslandForm.Capsule) == NoticeEffect.Still
            && NoticeLevels.Effect(NoticeLevel.Glow, true, IslandForm.Line) == NoticeEffect.Brighten
            && unlit.NoticeStyles.Text is { EffectiveMotion: NoticeShapeMotion.Rebound, Liquid: false, Light: false }
            && unlit.NoticeStyles.Flash is { EffectiveMotion: NoticeShapeMotion.None, Liquid: false, Light: false }
            && unlit.NoticeStyles.Stay is { EffectiveMotion: NoticeShapeMotion.Rebound, Liquid: false, Light: false }
            && NoticeLevels.Effect(NoticeLevel.Persistent, false, IslandForm.Capsule, light: false, motion: NoticeShapeMotion.Rebound) == NoticeEffect.Rebound
            && ReferenceEquals(NoticeLevelStyles.Of(NoticeLevel.Plain, ownRule, unlit.NoticeStyles), unlit.NoticeStyles.Text));
    }

    private static void SettingsValues(string root, Action<string, bool> check)
    {
        var odd = new DeckSettings
        {
            NoticeAppsListed = true, NoticeStaySeconds = 5,
            NoticeApps = [new() { Key = "a", Level = NoticeLevel.Persistent }, new() { Key = "b", Level = NoticeLevel.Silent }, new() { Key = "c", Level = (NoticeLevel)40 }]
        };
        odd.Normalize();
        var longer = new DeckSettings { NoticeStaySeconds = 999 }; longer.Normalize();
        var store = new SettingsStore(Path.Combine(root, "notice-level-settings"), "1.2.0");
        store.Save(new DeckSettings { NoticeStaySeconds = 120, NoticeApps = [new() { Key = "windows:X", Name = "X", Level = NoticeLevel.Silent }] });
        var back = store.Load();
        File.WriteAllText(store.FilePath, "{\"NoticesEnabled\":true,\"NoticeScreen\":1,\"NoticeDefaultLevel\":5,\"NoticeApps\":[{\"Key\":\"windows:X\",\"Muted\":true}]}");
        var old = store.Load();
        var savedText = new DeckSettings
        {
            NoticeStyles = new() { Text = new() { Motion = NoticeShapeMotion.Rebound, Seconds = 4 } },
            NoticeApps = [new() { Key = "windows:Own", Name = "Own", Styles = new() { Text = new() { Seconds = 9 } } }]
        };
        var textStore = new SettingsStore(Path.Combine(root, "notice-text-style"), "1.4.1");
        textStore.Save(savedText);
        var loadedText = textStore.Load();
        // An application's own looks keep no look for level 1 (NoticeLevelStyles.Text): none is saved for it.
        string savedJson = File.ReadAllText(textStore.FilePath);
        var ownJson = System.Text.Json.JsonDocument.Parse(savedJson).RootElement.GetProperty("NoticeApps")[0].GetProperty("Styles");
        var forApp = loadedText.NoticeStyles.CopyForApp();
        File.WriteAllText(store.FilePath, "{\"NoticeStyles\":{\"Flash\":{\"Liquid\":true,\"Light\":false},\"Stay\":{\"Liquid\":false,\"Light\":true}}}");
        var legacyMotion = store.Load();
        check("Settings: normalizes app levels/stay bounds, round-trips globally, preserves Text style, and migrates legacy Liquid JSON",
            odd.NoticeApps.Select(r => r.Level).SequenceEqual([NoticeLevel.Auto, NoticeLevel.Silent, NoticeLevel.Auto])
            && odd.NoticeStaySeconds == 10 && longer.NoticeStaySeconds == 180
            && back.NoticeStaySeconds == 120 && back.NoticeRule("windows:X")?.Level == NoticeLevel.Silent
            && old.NoticeStaySeconds == 60 && old.NoticeRule("windows:X") is { Level: NoticeLevel.Auto } && old.NoticeRule("windows:QQ") is not null
            && loadedText.NoticeStyles.Text is { EffectiveMotion: NoticeShapeMotion.Rebound, Seconds: 4, Light: false, Liquid: false }
            && !ownJson.TryGetProperty("Text", out _) && loadedText.NoticeRule("windows:Own")?.Styles is { Text: null }
            && forApp.Text is null && loadedText.NoticeStyles.Text is not null
            && ReferenceEquals(NoticeLevelStyles.Of(NoticeLevel.Plain, loadedText.NoticeRule("windows:Own"), loadedText.NoticeStyles), loadedText.NoticeStyles.Text)
            && legacyMotion.NoticeStyles.Flash is { EffectiveMotion: NoticeShapeMotion.Liquid, Liquid: true, Light: false }
            && legacyMotion.NoticeStyles.Stay is { EffectiveMotion: NoticeShapeMotion.None, Liquid: false, Light: true }
            && !Profiles.IsProfileKey(nameof(DeckSettings.NoticeStaySeconds)) && !Profiles.IsProfileKey(nameof(DeckSettings.NoticeStyles)));
    }

    private static void WireAndCli(Action<string, bool> check)
    {
        string Json(NoticeMessage message) => Encoding.UTF8.GetString(NoticeProtocol.Serialize(message));
        var old = NoticeProtocol.Deserialize("{\"version\":1,\"type\":\"notify\",\"title\":\"t\"}"u8)!;
        var later = new NoticeMessage { Title = "t", Level = "sparkle", Align = "justify" };
        var longLevel = new NoticeMessage { Title = "t", Level = new string('x', 500), Align = new string('y', 500) };
        check("Wire: serializes/omits level & align, degrades unknown values gracefully, clips overlong, and preserves via WSL agent",
            Json(new NoticeMessage { Title = "t", Level = "persistent", Align = "right" }).Contains("\"level\":\"persistent\"")
            && !Json(new NoticeMessage { Title = "t" }).Contains("level")
            && NoticeIntake.FromPipe(old, T0) is { Level: NoticeLevel.Auto, Align: null }
            && NoticeProtocol.Validate(later) is null && NoticeIntake.FromPipe(later, T0) is { Level: NoticeLevel.Auto, Align: null }
            && NoticeProtocol.Validate(longLevel) is null && longLevel.Level!.Length == NoticeTimes.MaxText && longLevel.Align!.Length == NoticeTimes.MaxText
            && NoticeKeys.Level("GLOW") == NoticeLevel.Glow && NoticeKeys.Align("Center") == NoticeAlign.Center && NoticeKeys.Align("") is null
            && NoticeIntake.FromAgent(new NoticeMessage { Origin = "cli", Title = "t", Level = "glow", Align = "center" }, "Ubuntu", false, T0) is { Level: NoticeLevel.Glow, Align: NoticeAlign.Center });

        var close = NotifyCommandLine.Parse(["close", "deploy", "-s", "ci"]);
        var stop = NotifyCommandLine.Parse(["stop", "deploy", "-s", "ci"]);
        var run = NotifyCommandLine.Parse(["run", "-l", "persistent", "--align", "left", "--", "make"]);
        check("brim-notify CLI: parses -l/--align/close/run/timer and refuses unknown values or bad close args",
            NotifyCommandLine.Parse(["Deploying", "-r", "deploy", "-l", "Persistent", "--align", "RIGHT"]).Message is { Level: "persistent", Align: "right" }
            && NotifyCommandLine.Parse(["x", "-l", "loud"]).Kind == NotifyCommandKind.Error && NotifyCommandLine.Parse(["x", "--align", "middle"]).Kind == NotifyCommandKind.Error
            && Encoding.UTF8.GetString(NoticeProtocol.Serialize(close.Message!)) == Encoding.UTF8.GetString(NoticeProtocol.Serialize(stop.Message!))
            && NotifyCommandLine.Parse(["close"]).Kind == NotifyCommandKind.Error && NotifyCommandLine.Parse(["close", "a", "-l", "plain"]).Kind == NotifyCommandKind.Error
            && NotifyCommandLine.RunResult(run.Message!, 0, TimeSpan.FromSeconds(1)) is { Level: "persistent", Align: "left" }
            && NotifyCommandLine.Parse(["timer", "25m", "Tea", "-l", "lively"]).Message is { Level: "lively", Kind: NoticeTimes.Countdown });
    }
}
