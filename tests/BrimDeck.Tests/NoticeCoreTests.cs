using System.Text.Json;
using System.Text.Json.Nodes;
using BrimDeck.Core;
using BrimDeck.Core.Mail;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;

internal static class NoticeCoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);

    public static void Run(string root, Action<string, bool> check)
    {
        Hub(check);
        LateAndRestart(root, check);
        NoticeAttentionTests.Run(check);
        History(root, check);
        Switches(check);
        SwitchesRestart(root, check);
        AgentSources(check);
        Intake(check);
        Pages(check);
        SettingsValues(root, check);
        SourceRules(check);
        NoticeHistoryTests.Run(root, check);
        NoticeSenderTests.Run(check);
        NoticeTextTests.Run(check);
    }

    private static NoticeInput Input(string instance, string app = "windows:Chat", string title = "Hi", string body = "Body", string? replace = null,
        string? eventId = null, double? progress = null, NoticeCategory category = NoticeCategory.Message, NoticePriority hint = NoticePriority.Normal) => new()
    {
        Origin = NoticeOrigin.Windows, AppKey = app, AppName = app.Split(':')[^1], InstanceKey = instance, Title = title, Body = body,
        ReplaceKey = replace, EventId = eventId, Progress = progress, Category = category, PriorityHint = hint
    };

    private static void Hub(Action<string, bool> check)
    {
        var rules = new Dictionary<string, NoticeAppRule>();
        var hub = new NoticeHub(key => rules.GetValueOrDefault(key));
        int changes = 0, saves = 0; hub.Changed += () => changes++; hub.Persist += _ => saves++;
        var first = hub.Receive(Input("a"), T0);
        hub.Receive(Input("b", eventId: "e1"), T0);
        bool retryDup = hub.Receive(Input("c", eventId: "e1"), T0.AddSeconds(1)).Receipt == NoticeReceipt.Duplicate;
        bool otherAppOk = hub.Receive(Input("d", app: "cli:x", eventId: "e1"), T0).Receipt == NoticeReceipt.Accepted;
        bool keptDup = hub.Receive(Input("e", eventId: "e1"), T0.AddMinutes(11)).Receipt == NoticeReceipt.Duplicate;
        hub.Delete(hub.FindInstance("b")!.Id);
        bool expiredOk = hub.Receive(Input("e", eventId: "e1"), T0.AddMinutes(11)).Receipt == NoticeReceipt.Accepted;
        check("Hub: accepts new notices, deduplicates event ids per app while kept, and expires after deletion",
            first is { Receipt: NoticeReceipt.Accepted, Present: true } && changes >= 1 && saves >= 1
            && retryDup && otherAppOk && keptDup && expiredOk);

        var task = hub.Receive(Input("t1", app: "cli:make", title: "Build", replace: "build", progress: .1, category: NoticeCategory.Task), T0);
        var progress = hub.Receive(Input("t2", app: "cli:make", title: "Build", replace: "build", progress: .6, category: NoticeCategory.Task), T0.AddSeconds(2));
        var done = hub.Receive(Input("t3", app: "cli:make", title: "Build", replace: "build", category: NoticeCategory.Success), T0.AddSeconds(4));
        check("Hub: replace key updates progress quietly, re-presents on finish, scopes by app, and never dedups identical text",
            progress is { Receipt: NoticeReceipt.Updated, Present: false } && progress.Notice == task.Notice
            && done is { Receipt: NoticeReceipt.Updated, Present: true } && task.Notice!.Progress is null && task.Notice.Category == NoticeCategory.Success
            && hub.Receive(Input("t4", app: "cli:other", replace: "build"), T0).Receipt == NoticeReceipt.Accepted
            && hub.Receive(Input("x1"), T0).Receipt == NoticeReceipt.Accepted && hub.Receive(Input("x2"), T0).Receipt == NoticeReceipt.Accepted);

        rules["windows:Muted"] = new NoticeAppRule { Key = "windows:Muted", Level = NoticeLevel.Silent };
        rules["windows:Off"] = new NoticeAppRule { Key = "windows:Off", Enabled = false };
        var listed = new NoticeHub(key => null, key => key != "windows:Unlisted");
        check("Hub: applies Silent/Disabled/unlisted rules and clamps sender priority hints",
            hub.Receive(Input("m", app: "windows:Muted"), T0) is { Receipt: NoticeReceipt.Accepted, Present: false }
            && hub.Receive(Input("o", app: "windows:Off"), T0).Receipt == NoticeReceipt.Filtered
            && hub.Receive(Input("h", hint: NoticePriority.High), T0).Notice!.Priority == NoticePriority.Normal
            && hub.Receive(Input("l", hint: NoticePriority.Low), T0) is { Present: false, Notice.Priority: NoticePriority.Low }
            && NoticeHub.AlertPriority(NoticePriority.Normal) == NoticePriority.High && NoticeHub.AlertPriority(NoticePriority.Low) == NoticePriority.Low
            && listed.Receive(Input("u", app: "windows:Unlisted"), T0).Receipt == NoticeReceipt.Filtered && listed.KnownApps.Any(app => app.Key == "windows:Unlisted"));

        hub.SourceRemoved("a");
        var gone = hub.FindInstance("a")!;
        var unread = hub.Notices.Where(n => !n.Viewed).Take(2).ToList();
        hub.MarkViewed(unread.Select(n => n.Id));
        bool partialRead = unread.All(n => n.Viewed) && hub.UnviewedCount > 0;
        hub.MarkAllViewed();
        var loaded = new NoticeHub();
        var saved = new Notice { InstanceKey = "k", AppKey = "windows:A", Title = "t", ReceivedAt = T0, Capabilities = NoticeCapabilities.Actions | NoticeCapabilities.OpenApp };
        loaded.Load([saved, saved, new Notice { Id = "", ReceivedAt = T0 }, new Notice { InstanceKey = "old", ReceivedAt = T0.AddDays(-3) }], [], T0.AddMinutes(1));
        check("Hub: tracks SourceRemoved, read counts, Load dedup/pruning, and body-only title fallback",
            !gone.SourcePresent && partialRead && hub.UnviewedCount == 0
            && loaded.Notices is [{ SourcePresent: false, Capabilities: NoticeCapabilities.OpenApp }]
            && NoticeHub.Words(Input("b", title: "", body: "First line\nSecond")) is { Title: "First line", Body: "Second" });
    }

    private static NoticeMessage Hook(string eventId, string body, DateTimeOffset created, long? ageMs, string category = "success") => new()
    {
        Origin = "cli", AppName = "Claude Code", Title = "Claude Code · demo", Body = body, Category = category, ReplaceId = "claude-code:s1",
        EventId = eventId, CreatedAt = created, AgeMs = ageMs
    };

    // BrimDeck restarted: the saved notices come back, then the WSL hook keeps sending, early or late.
    private static void LateAndRestart(string root, Action<string, bool> check)
    {
        var before = new NoticeHub();
        var first = before.Receive(NoticeIntake.FromAgent(Hook("ev1", "done", T0, 0), "Ubuntu", false), T0);
        var history = new NoticeHistory(Path.Combine(root, "notices-restart"), new NoticeHistory.PlainProtector());
        history.Save(before.Notices, before.KnownApps);
        history.Load(out var saved, out var apps);
        string? savedEventId = saved.Single().EventId;
        history.Delete();

        var now = T0.AddMinutes(38);
        var hub = new NoticeHub();
        hub.Load(saved, apps, now);
        hub.MarkAllViewed();
        var again = hub.Receive(NoticeIntake.FromAgent(Hook("ev1", "done", T0, 0), "Ubuntu", false), now);
        bool dupZero = again is { Receipt: NoticeReceipt.Duplicate, Present: false } && hub.UnviewedCount == 0;
        var late = hub.Receive(NoticeIntake.FromAgent(Hook("ev2", "waiting", T0, 38 * 60_000L, "info"), "Ubuntu", false), now);
        check("Restart: persists eventId to deduplicate across restarts and holds back late WSL messages",
            first.Present && savedEventId == "ev1" && dupZero && hub.UnviewedCount == 1
            && late is { Receipt: NoticeReceipt.Updated, Present: false, Reason: "late" });

        // The distribution's clock is 10 minutes behind Windows': its own age says the message is fresh.
        now = now.AddMinutes(1);
        var fresh = hub.Receive(NoticeIntake.FromAgent(Hook("ev3", "done again", now.AddMinutes(-10), 0), "Ubuntu", false), now);
        var oldAgent = hub.Receive(NoticeIntake.FromAgent(new NoticeMessage { Origin = "cli", Title = "x", EventId = "ev4", CreatedAt = now.AddHours(-2) }, "Ubuntu", false), now);
        var windowsCli = hub.Receive(NoticeIntake.FromPipe(new NoticeMessage { Title = "late", EventId = "w1", CreatedAt = now.AddMinutes(-38) }), now);
        check("Lateness: trusts WSL AgeMs over skewed clock, uses CreatedAt for Windows CLI, and honors priority/timing rules",
            fresh is { Present: true, Receipt: NoticeReceipt.Updated } && fresh.Notice!.ReceivedAt == now && oldAgent.Present
            && windowsCli is { Receipt: NoticeReceipt.Accepted, Present: false }
            && NoticeHub.Late(NoticeIntake.FromAgent(Hook("ev5", "x", now, 2 * 60_000L), "Ubuntu", false), NoticePriority.Normal, now)
            && !NoticeHub.Late(NoticeIntake.FromAgent(Hook("ev5", "x", now, 2 * 60_000L), "Ubuntu", false), NoticePriority.High, now)
            && !NoticeHub.Late(NoticeIntake.FromAgent(Hook("ev5", "x", now, 2 * 60_000L), "Ubuntu", false) with { Timing = new NoticeTiming { Kind = NoticeTimeKind.Countdown } }, NoticePriority.Normal, now));

        var message = new NoticeMessage { Title = "t", CreatedAt = now.AddSeconds(-90) };
        NoticeProtocol.Stamp(message, now);
        check("Stamp: stamps AgeMs on wire and refuses negative age",
            message.AgeMs == 90_000 && NoticeProtocol.Deserialize(NoticeProtocol.Serialize(message))!.AgeMs == 90_000
            && NoticeProtocol.Validate(new NoticeMessage { Title = "t", AgeMs = -1 }) == "bad-age");
    }

    private static void History(string root, Action<string, bool> check)
    {
        var folder = Path.Combine(root, "notices");
        var history = new NoticeHistory(folder, new NoticeHistory.PlainProtector());
        bool empty = history.Load(out var none, out _) == NoticeHistoryState.Empty && none.Count == 0;
        var notice = new Notice { InstanceKey = "k", AppKey = "wsl:Ubuntu:make", AppName = "make", Title = "构建", Body = "完成", ReceivedAt = T0, Category = NoticeCategory.Success, Progress = .5, Actions = [new("open", "Open")], Viewed = true, AgendaDismissed = true };
        history.Save([notice], [new NoticeKnownApp { Key = "wsl:Ubuntu:make", Name = "make", LastSeen = T0 }]);
        var raw = File.ReadAllBytes(history.FilePath);
        var state = history.Load(out var notices, out var apps);
        check("History: saves through protector without leftover tmp and loads notices/apps intact",
            empty && raw.AsSpan(0, 4).SequenceEqual("BDN1"u8) && raw.AsSpan(4, 5).SequenceEqual("PLAIN"u8) && !File.Exists(history.FilePath + ".tmp")
            && state == NoticeHistoryState.Loaded && notices.Single() is { Title: "构建", Viewed: true, AgendaDismissed: true, Actions: [{ Key: "open" }] } && apps.Single().Name == "make");

        File.WriteAllBytes(history.FilePath, [.. "BDN1"u8, 1, 2, 3]);
        bool badDecrypt = history.Load(out _, out _) == NoticeHistoryState.Unreadable;
        File.WriteAllBytes(history.FilePath, "garbage"u8.ToArray());
        bool badMagic = history.Load(out _, out _) == NoticeHistoryState.Unreadable;
        File.WriteAllBytes(history.FilePath, [.. "BDN1"u8, .. "PLAIN"u8, .. "{not json"u8]);
        bool badJson = history.Load(out _, out _) == NoticeHistoryState.Unreadable;
        history.Delete();
        history.Save([notice], [], wanted: () => false);
        check("History: reports corrupt/unreadable files without throwing, deletes cleanly, and skips unwanted saves",
            badDecrypt && badMagic && badJson && !File.Exists(history.FilePath));

        var writers = Enumerable.Range(0, 8).Select(_ => Task.Run(() => history.Save([notice], []))).ToArray();
        bool together = true;
        try { Task.WaitAll(writers); } catch (AggregateException) { together = false; }
        var stale = notice.Copy(); stale.Title = "旧";
        var fresh = notice.Copy(); fresh.Title = "新";
        long copiedFirst = history.NextOrder();
        history.Save([fresh], []);
        history.Save([stale], [], order: copiedFirst);
        bool freshKept = history.Load(out var kept, out _) == NoticeHistoryState.Loaded && kept.Single().Title == "新";
        history.Save([stale], []);
        bool newerWritten = history.Load(out kept, out _) == NoticeHistoryState.Loaded && kept.Single().Title == "旧";
        check("History: concurrent saves serialize cleanly and stale snapshots never overwrite newer ones",
            together && freshKept && newerWritten);
        history.Delete();
    }

    // Per-profile notice switches and legacy NoticesEnabled migration.
    private static void Switches(Action<string, bool> check)
    {
        var current = Guid.NewGuid();
        var shared = new DeckSettings { NoticesPage = false, CurrentProfile = current,
            Profiles = [new() { Id = current, Name = "A" }, new() { Name = "B", Values = new JsonObject { ["NoticesPage"] = true } }] };
        bool inactiveEnables = shared.NoticesEnabled && !shared.NoticesPage;
        shared.Profiles[1].Values = new JsonObject { ["NoticesPage"] = false };
        var serialized = JsonSerializer.SerializeToNode(new DeckSettings())!.AsObject();
        check("Switches: NoticesEnabled reflects any profile's switch and is not serialized",
            new DeckSettings().NoticesEnabled && inactiveEnables && !shared.NoticesEnabled && Profiles.IsProfileKey(nameof(DeckSettings.NoticesPage))
            && !serialized.ContainsKey("NoticesEnabled") && !serialized.ContainsKey("NoticeIsland"));

        // Either switch turns a profile's notices on: the notices page or the notices' part of the collapsed form it uses (the
        // notch, the capsule, or the one the indicator opens into). Only both off turns them off.
        var part = new DeckSettings { NoticesPage = false, Style = CompactStyle.Notch, NotchNotices = true };
        bool partTurnsOn = part.NoticesOn && part.NoticesEnabled && part.ShowsNotices(CompactStyle.Notch) && !DeckPages.Shown(part, DeckPage.Notices);
        part.NotchNotices = false; part.CapsuleNotices = true;
        bool otherFormOff = !part.NoticesOn && !part.ShowsNotices(CompactStyle.Capsule);
        part.Style = CompactStyle.Line; part.LineOpens = IndicatorOpens.Capsule;
        bool indicatorForm = part.NoticesOn;
        part.LineOpens = IndicatorOpens.Panel;
        bool panelIndicatorOff = !part.NoticesOn && !part.NoticesEnabled;
        var settingsJson = JsonSerializer.SerializeToNode(new DeckSettings { NoticesPage = false, Style = CompactStyle.Capsule, CapsuleNotices = true })!.AsObject();
        var viaProfile = new DeckSettings { NoticesPage = false, CurrentProfile = current,
            Profiles = [new() { Id = current, Name = "A" }, new() { Name = "B", Values = settingsJson }] };
        bool profilePart = viaProfile.NoticesEnabled;
        settingsJson["CapsuleNotices"] = false; settingsJson["NotchNotices"] = true;
        check("Switches: either the notices page or the collapsed form's notices part turns notices on, in this profile or another",
            partTurnsOn && otherFormOff && indicatorForm && panelIndicatorOff && profilePart && !viaProfile.NoticesEnabled);

        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        string Old(bool received, bool island) => $$$"""
            {"AppVersion":"1.3.3","NoticesEnabled":{{{(received ? "true" : "false")}}},"NoticeIsland":{{{(island ? "true" : "false")}}},"NoticeScreen":2,"NoticesPage":true,
             "CurrentProfile":"{{{a}}}","Profiles":[{"Id":"{{{a}}}","Name":"A","Values":{"NoticesPage":true}},{"Id":"{{{b}}}","Name":"B","Values":{"NoticesPage":false}},
             {"Id":"{{{c}}}","Name":"C","Values":{}}]}
            """;
        DeckSettings Read(string json) => SettingsMigrations.Read(json, new Version(1, 3, 3), out _);
        var on = Read(Old(true, true));
        var pageOnly = Read(Old(true, false));
        var never = Read(Old(false, true));
        var later = Read("""{"AppVersion":"1.3.3","NoticeIsland":false,"NoticesPage":true}""");
        check("Migration: NoticesEnabled/NoticeIsland become each profile's NoticesPage and leave modern files intact",
            on.NoticesPage && Profiles.For(on, b) is { NoticesPage: true } && Profiles.For(on, c) is { NoticesPage: true }
            && pageOnly.NoticesPage && Profiles.For(pageOnly, b) is { NoticesPage: false }
            && !never.NoticesEnabled && Profiles.For(never, b) is { NoticesPage: false }
            && later.NoticesPage && later.NoticesEnabled);

        // 1.4.1 builds wrote NoticeIsland in each profile: a profile that showed notices on its island keeps them.
        var island = SettingsMigrations.Read($$$"""
            {"AppVersion":"1.4.1","NoticeIsland":true,"NoticesPage":false,"CurrentProfile":"{{{a}}}","Profiles":[{"Id":"{{{a}}}","Name":"A","Values":{}},
             {"Id":"{{{b}}}","Name":"B","Values":{"NoticeIsland":false,"NoticesPage":false}},{"Id":"{{{c}}}","Name":"C","Values":{"NoticeIsland":true,"NoticesPage":false}}]}
            """, new Version(1, 4, 1), out _);
        check("Migration: NoticesWithoutIslandSwitch turns on NoticesPage where NoticeIsland was on and drops the old member",
            island.NoticesPage && Profiles.For(island, b) is { NoticesPage: false } && Profiles.For(island, c) is { NoticesPage: true }
            && island.Profiles.All(profile => profile.Values?.ContainsKey("NoticeIsland") != true));
    }

    private static void SwitchesRestart(string root, Action<string, bool> check)
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var folder = Path.Combine(root, "notice-switches-restart");
        Directory.CreateDirectory(folder);
        SettingsStore Store() => new(folder, "1.3.3");
        void Write(bool received) => File.WriteAllText(Path.Combine(folder, "settings.json"), $$$"""
            {"AppVersion":"1.3.3","NoticesEnabled":{{{(received ? "true" : "false")}}},"NoticeIsland":true,"NoticeScreen":2,"NoticesPage":true,"NoticeAlign":1,
             "CurrentProfile":"{{{a}}}","Profiles":[{"Id":"{{{a}}}","Name":"A","Values":{"NoticesPage":true}},{"Id":"{{{b}}}","Name":"B","Values":{"NoticesPage":true}}]}
            """);
        static void SetOther(DeckSettings settings, Guid id, string key, bool value) => settings.Profiles.Single(profile => profile.Id == id).Values![key] = value;

        Write(received: false);
        var store = Store();
        var off = store.Load();
        off.NoticesPage = true; SetOther(off, b, "NoticesPage", true);
        store.Save(off);
        var file = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "settings.json")))!.AsObject();
        var reopened = Store().Load();
        check("Restart: migrated keys are dropped on save so user re-enabling persists while unknown keys survive",
            !file.ContainsKey("NoticesEnabled") && !file.ContainsKey("NoticeScreen") && !file.ToJsonString().Contains("NoticeIsland", StringComparison.Ordinal)
            && (int?)file["NoticeAlign"] == 1 && reopened.NoticesPage && Profiles.For(reopened, b) is { NoticesPage: true });

        File.WriteAllText(Path.Combine(folder, "settings.json"), """
            {"AppVersion":"1.3.3","ClockStyle":1,"NoticeApps":[{"Key":"cli:Codex","Name":"Codex","Enabled":false},{"Key":"cli:deploy","Name":"deploy","Enabled":false}]}
            """);
        store = Store();
        var clock = store.Load();
        clock.ClockDate = false;
        store.Save(clock);
        var clockAgain = Store().Load();
        var rules = clockAgain.NoticeApps.Select(rule => rule.Key).ToList();
        check("Restart: two-line clock and legacy agent rule migrations run once and keep later user edits",
            clock.ClockStyle == ClockStyle.Minimal && clockAgain.ClockStyle == ClockStyle.Minimal && !clockAgain.ClockDate
            && !rules.Contains("cli:Codex") && rules.Contains("cli:deploy"));
    }

    private static void AgentSources(Action<string, bool> check)
    {
        var hub = new NoticeHub(_ => null);
        hub.Receive(Input("a", app: "cli:Codex", replace: "agent-done:codex:s1"), T0);
        hub.Receive(Input("b", app: "cli:deploy"), T0);
        hub.Receive(Input("c", app: "cli:Codex"), T0.AddSeconds(1));
        var loaded = new NoticeHub(_ => null);
        var notice = new NoticeHub(_ => null).Receive(Input("d", app: "cli:My tool", replace: "agent:mytool:s2"), T0).Notice!;
        loaded.Load([notice], [new NoticeKnownApp { Key = "cli:My tool", Name = "My tool", LastSeen = T0 }, new NoticeKnownApp { Key = "cli:deploy", Name = "deploy", LastSeen = T0 }], T0);
        var read = SettingsMigrations.Read("""
            {"AppVersion":"1.3.3","NoticeApps":[{"Key":"cli:Codex","Name":"Codex","Enabled":false},{"Key":"cli:deploy","Name":"deploy","Enabled":false},
             {"Key":"cli:Ubuntu:Codex","Name":"Codex","Enabled":false},{"Key":"windows:Codex","Name":"Codex","Enabled":false}]}
            """, new Version(1, 3, 3), out _);
        var keys = read.NoticeApps.Select(rule => rule.Key).ToHashSet(StringComparer.Ordinal);
        check("Agent sources: marks agent KnownApps (including on history load) and migrates built-in cli: agent rules only",
            hub.KnownApps.Single(a => a.Key == "cli:Codex").Agent && !hub.KnownApps.Single(a => a.Key == "cli:deploy").Agent
            && loaded.KnownApps.Single(a => a.Key == "cli:My tool").Agent && !loaded.KnownApps.Single(a => a.Key == "cli:deploy").Agent
            && !keys.Contains("cli:Codex") && keys.Contains("cli:deploy") && keys.Contains("cli:Ubuntu:Codex") && keys.Contains("windows:Codex"));
    }

    private static void Intake(Action<string, bool> check)
    {
        var pipe = NoticeIntake.FromPipe(new NoticeMessage { Title = "x", AppName = " make ", Icon = "https://example.com/a.png", EventId = "e", Category = "error", Priority = "high", Distro = "Ubuntu" });
        var dbus = new NoticeMessage { Origin = "dbus", AppName = "Thunderbird", NativeId = "4", Session = "server", Title = "Mail", Actions = [new() { Key = "open", Label = "Open" }], Icon = "/usr/share/icons/a.png", Distro = "Spoofed" };
        var server = NoticeIntake.FromAgent(dbus, "Ubuntu", agentIsServer: true);
        var watched = NoticeIntake.FromAgent(dbus, "Ubuntu", agentIsServer: false);
        var cli = NoticeIntake.FromAgent(new NoticeMessage { Origin = "cli", Title = "t" }, "Debian", true);
        check("Intake: sets origins, capabilities, icons, and ignores spoofed distro or web icons",
            pipe is { Origin: NoticeOrigin.Cli, AppKey: "cli:Ubuntu:make", IconRef: null, Category: NoticeCategory.Error, PriorityHint: NoticePriority.High, Capabilities: NoticeCapabilities.None }
            && server is { Origin: NoticeOrigin.Wsl, AppKey: "wsl:Ubuntu:Thunderbird", Distro: "Ubuntu", InstanceKey: "wsl:Ubuntu:server:4", Capabilities: NoticeCapabilities.Actions | NoticeCapabilities.ReportDismissal, IconRef: "wsl:Ubuntu:/usr/share/icons/a.png" }
            && watched is { Capabilities: NoticeCapabilities.None, Actions.Count: 0 }
            && cli is { Origin: NoticeOrigin.Cli, AppKey: "cli:Debian:brim-notify", Distro: "Debian" }
            && NoticeIntake.IconRef("file:///C:/icons/a.png", NoticeOrigin.Cli, null) == @"file:C:\icons\a.png");

        check("Intake: IsDistroName rejects path traversal, spaces, blanks, and overlong names",
            NoticeIntake.IsDistroName("Ubuntu-24.04") && NoticeIntake.IsDistroName("my_distro")
            && !NoticeIntake.IsDistroName("..") && !NoticeIntake.IsDistroName(@"..\server") && !NoticeIntake.IsDistroName("a/b")
            && !NoticeIntake.IsDistroName("Ubuntu 24") && !NoticeIntake.IsDistroName("") && !NoticeIntake.IsDistroName(new string('a', 65)));
    }

    private static void Pages(Action<string, bool> check)
    {
        var settings = new DeckSettings { NoticesPage = false };
        bool disabledFallsBack = DeckPages.Resolve(settings, DeckPage.Notices) == DeckPage.Usage;
        settings.NoticesPage = true;
        var strip = new DeckSettings { NotchNotices = false, CapsuleNotices = true, NoticesPage = true, NoticeStripAgents = true };
        bool showsStrip = strip.ShowsNotices(CompactStyle.Capsule) && !strip.ShowsNotices(CompactStyle.Notch) && !strip.ShowsAgents(CompactStyle.Line);
        strip.NotchNotices = true;
        bool agentsOn = strip.ShowsAgents(CompactStyle.Notch);
        strip.NoticeStripAgents = false;
        var order = CompactParts.Normalize([CompactPart.Rings, CompactPart.Agents]);
        check("Pages: visibility, compact strip switches, and CompactPart.Notices/Agents order normalization",
            disabledFallsBack && DeckPages.Visible(settings).Contains(DeckPage.Notices)
            && showsStrip && agentsOn && !strip.ShowsAgents(CompactStyle.Notch)
            && (int)CompactPart.Notices == 7 && (int)CompactPart.Agents == 8 && order.Contains(CompactPart.Notices) && !order.Contains(CompactPart.Agents));
    }

    private static void SettingsValues(string root, Action<string, bool> check)
    {
        var defaults = new DeckSettings();
        defaults.Normalize();
        var odd = new DeckSettings
        {
            NoticeHistoryHours = 100_000, NoticesWidth = double.PositiveInfinity, NoticeAppsListed = true,
            NoticeStyles = new() { Flash = new() { Color = "nonsense", Seconds = 0 }, Stay = new() { Color = "ff0000", Seconds = 30 } },
            NoticeWslDistros = ["Ubuntu", " ubuntu ", "", "Debian", @"..\..\server\share", "a b"],
            NoticeApps = [new() { Key = "a", AccentColor = "ff0000", Level = NoticeLevel.Lively }, new() { Key = "a" }, new() { Key = " " }, new() { Key = "windows:Off", Enabled = false, Level = (NoticeLevel)9 }]
        };
        odd.Normalize();
        check("Settings: default receiving rules and Normalize cleanup of WSL distros and app rules",
            defaults.NoticeReceives("windows:QQ") && defaults.NoticeReceives("cli:make") && !defaults.NoticeReceives("flash:wecom")
            && odd.NoticeWslDistros.SequenceEqual(["Ubuntu", "Debian"]) && odd.NoticeApps.Count == 2 && !odd.NoticeReceives("windows:Off"));

        var older = new DeckSettings { NoticeApps = [new() { Key = "windows:QQ", Level = NoticeLevel.Silent }, new() { Key = "windows:Mail" }] };
        older.Normalize();
        bool populated = older.NoticeApps.Count == 5 && older.NoticeRule("windows:QQ")!.Level == NoticeLevel.Silent && older.NoticeAppsListed;
        older.NoticeApps.RemoveAll(rule => rule.Key == "windows:QQ");
        older.Normalize();
        const string clock = "windows:Microsoft.WindowsAlarms_8wekyb3d8bbwe!App";
        var listedClock = SettingsMigrations.Read($$"""{"AppVersion":"1.3.3","NoticeAppsListed":true,"NoticeApps":[{"Key":"windows:QQ","Name":"QQ"},{"Key":"{{clock}}","Name":"时钟","Enabled":true,"Level":0,"Styles":null,"AccentColor":""}]}""");
        var changedClock = SettingsMigrations.Read($$"""{"AppVersion":"1.3.3","NoticeAppsListed":true,"NoticeApps":[{"Key":"{{clock}}","Name":"时钟","Enabled":false}]}""");
        var asideRead = SettingsMigrations.Read("""{"AppVersion":"1.3.3","NoticeApps":[{"Key":"flash:wechat","ReadContent":true,"SavedStyles":{"Flash":{"Seconds":5}}},{"Key":"flash:dingtalk","Styles":{},"SavedStyles":{},"Calls":false}]}""");
        check("Settings: default apps/Clock migration preserves user edits, saved styles, and Calls flag",
            populated && older.NoticeRule("windows:QQ") is null
            && listedClock.NoticeRule(clock) is null && listedClock.NoticeClockUnlisted && changedClock.NoticeRule(clock) is { Enabled: false }
            && asideRead.NoticeRule("flash:wechat") is { Calls: true, Styles: null, SavedStyles.Flash.Seconds: 5 }
            && asideRead.NoticeRule("flash:dingtalk") is { Calls: false, Styles: not null, SavedStyles: null });

        var store = new SettingsStore(Path.Combine(root, "notice-settings"), "1.2.0");
        store.Save(new DeckSettings
        {
            LastPage = DeckPage.Notices, NoticesPausedUntil = T0,
            NoticeApps = [new() { Key = "windows:X", Name = "X", Level = NoticeLevel.Silent, Styles = new() { Flash = new() { Seconds = .5 } } }],
            NoticeStyles = new() { Flash = new() { Seconds = 7 } }
        });
        var json = File.ReadAllText(store.FilePath);
        var back = store.Load();
        check("Settings: Notice settings survive SettingsStore round-trip",
            back.LastPage == DeckPage.Notices && back.NoticesPausedUntil == T0
            && back.NoticeRule("windows:X") is { Level: NoticeLevel.Silent, Styles.Flash.Seconds: .5 } && back.NoticeStyles.Flash.Seconds == 7
            && !json.Contains("\"Text\":{", StringComparison.Ordinal));
    }

    // Merged from NoticeSourceRulesTests.cs: notice row context menu source rules and MarkUnviewed.
    private static void SourceRules(Action<string, bool> check)
    {
        var settings = new DeckSettings();
        var mailbox = new MailAccount { Provider = "qq", Address = "someone@qq.com" };
        settings.MailAccounts.Add(mailbox);
        check("SourceRules: maps sources to settings pages and recognizes agent hooks",
            NoticeSourceRules.PageOf(settings, "windows:QQ", false) == NoticeSourcePage.Apps
            && NoticeSourceRules.PageOf(settings, "flash:wechat", false) == NoticeSourcePage.Apps
            && NoticeSourceRules.PageOf(settings, "cli:backup", false) == NoticeSourcePage.Apps
            && NoticeSourceRules.PageOf(settings, mailbox.AppKey, false) == NoticeSourcePage.Mail
            && NoticeSourceRules.PageOf(settings, "cli:claude", true) == NoticeSourcePage.None
            && NoticeSourceRules.PageOf(settings, NoticeKeys.Internal("weather"), false) == NoticeSourcePage.None
            && NoticeSourceRules.AgentSource([new NoticeKnownApp { Key = "cli:tool", Agent = true }], "cli:tool")
            && !NoticeSourceRules.AgentSource([new NoticeKnownApp { Key = "cli:tool" }], "cli:tool"));

        NoticeSourceRules.SetReceives(settings, "windows:Some.App", "Some App", false);
        bool stopped = settings.NoticeRule("windows:Some.App") is { Enabled: false, Name: "Some App" } && !NoticeSourceRules.Receives(settings, "windows:Some.App");
        NoticeSourceRules.SetReceives(settings, "windows:Some.App", "Some App", true);
        NoticeSourceRules.SetReceives(settings, mailbox.AppKey, "someone@qq.com", false);
        check("SourceRules: toggles receiving for apps (listing once) and mailboxes (without adding an app rule)",
            stopped && settings.NoticeReceives("windows:Some.App") && !mailbox.Enabled && settings.NoticeRule(mailbox.AppKey) is null);

        NoticeSourceRules.SetOnIsland(settings, mailbox.AppKey, "someone@qq.com", false);
        bool mailSilent = settings.NoticeRule(mailbox.AppKey)?.Level == NoticeLevel.Silent && !NoticeSourceRules.OnIsland(settings, mailbox.AppKey);
        NoticeSourceRules.SetOnIsland(settings, mailbox.AppKey, "someone@qq.com", true);
        NoticeSourceRules.SetOnIsland(settings, "cli:backup", "backup", false);
        NoticeSourceRules.SetOnIsland(settings, "cli:backup", "backup", true);
        NoticeSourceRules.List(settings, "windows:Listed", "Listed");
        NoticeSourceRules.List(settings, "windows:Listed", "Other");
        NoticeSourceRules.List(settings, NoticeKeys.Internal("weather"), "Weather");
        check("SourceRules: SetOnIsland cleans default mailbox rule, keeps CLI rule, and List deduplicates non-internal sources",
            mailSilent && settings.NoticeRule(mailbox.AppKey) is null && settings.NoticeRule("cli:backup") is { Level: NoticeLevel.Auto, Enabled: true }
            && settings.NoticeApps.Count(r => r.Key == "windows:Listed") == 1 && settings.NoticeRule(NoticeKeys.Internal("weather")) is null);

        var hub = new NoticeHub();
        var notice = hub.Receive(new NoticeInput { Origin = NoticeOrigin.Windows, AppKey = "windows:QQ", AppName = "QQ", InstanceKey = "q1", Title = "群", Body = "消息" }, T0).Notice!;
        hub.MarkViewed(notice.Id);
        int changes = 0, saves = 0; hub.Changed += () => changes++; hub.Persist += _ => saves++;
        hub.MarkUnviewed(notice.Id);
        hub.MarkUnviewed(notice.Id);
        check("SourceRules: MarkUnviewed restores unread count and saves once", !notice.Viewed && hub.UnviewedCount == 1 && changes == 1 && saves == 1);
    }
}
