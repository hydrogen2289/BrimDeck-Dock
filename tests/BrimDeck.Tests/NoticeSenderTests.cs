using BrimDeck.Core;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;

// Notification identities, replacement rights and fairness across senders.
internal static class NoticeSenderTests
{
    internal static void Run(Action<string, bool> check)
    {
        string language = Loc.Language;
        Loc.Use(Loc.Chinese);
        try
        {
            Instances(check);
            LateAndWake(check);
            PipeAndAgent(check);
            FairnessAndSummary(check);
        }
        finally { Loc.Use(language); }
    }

    private static readonly DateTimeOffset T0 = new(2026, 10, 24, 6, 0, 0, TimeSpan.Zero);

    private static NoticeInput Cli(string name, string? eventId, string title = "t", NoticeTiming? timing = null) => NoticeIntake.FromPipe(
        new NoticeMessage { AppName = name, EventId = eventId, Title = title }, T0) with { Timing = timing };

    private static NoticeInput Wsl(string app, string native, string title = "t") => new()
    {
        Origin = NoticeOrigin.Wsl, AppKey = "wsl:Ubuntu:" + app, AppName = app, Distro = "Ubuntu", InstanceKey = "wsl:Ubuntu:server:" + native, Title = title
    };

    private static NoticeInput Watch(string name, string key, NoticeMessage? message = null) => NoticeIntake.FromPipe(
        message ?? new NoticeMessage { AppName = name, ReplaceId = key, Title = key }, T0) with
    { Timing = new NoticeTiming { Kind = NoticeTimeKind.Stopwatch, StartsAt = T0, Native = true } };

    private static void Instances(Action<string, bool> check)
    {
        var hub = new NoticeHub();
        hub.Receive(Cli("A", "job1", "构建完成"), T0);
        var b = hub.Receive(Cli("B", "job1", "部署失败"), T0.AddSeconds(1));
        var blank1 = NoticeIntake.FromPipe(new NoticeMessage { AppName = "A", EventId = "" });
        var blank2 = NoticeIntake.FromPipe(new NoticeMessage { AppName = "A", EventId = " " });
        hub.Receive(blank1, T0.AddSeconds(2)); hub.Receive(blank2, T0.AddSeconds(3));
        var pipe = NoticeIntake.FromPipe(new NoticeMessage { Title = "x", Distro = @"..\server" });
        check("Instances: scopes CLI eventId per source, ignores blank ids, and rejects invalid distro labels",
            b.Receipt == NoticeReceipt.Accepted && blank1.InstanceKey != blank2.InstanceKey && hub.Notices.Count == 4
            && pipe.Distro is null && pipe.AppKey == "cli:brim-notify");

        var wsl = new NoticeHub();
        wsl.Receive(Wsl("Thunderbird", "1", "昨天的邮件"), T0);
        var slack = wsl.Receive(Wsl("Slack", "1", "新消息"), T0.AddMinutes(1));
        var update = wsl.Receive(Wsl("Slack", "1", "改了"), T0.AddMinutes(2));
        var restarted = new NoticeHub();
        restarted.Load(wsl.Notices.Select(n => n.Copy()), [], T0.AddMinutes(3));
        var again = restarted.Receive(Wsl("Thunderbird", "1", "今天的邮件"), T0.AddMinutes(4));
        check("Instances: WSL native ids scope per app, update while live, and create new notices after restart",
            slack.Receipt == NoticeReceipt.Accepted && update.Receipt == NoticeReceipt.Updated && update.Notice == slack.Notice
            && again.Receipt == NoticeReceipt.Accepted && restarted.Notices.Count(n => n.AppName == "Thunderbird") == 2);
    }

    private static void LateAndWake(Action<string, bool> check)
    {
        var hub = new NoticeHub();
        var china = TimeZoneInfo.CreateCustomTimeZone("Test/China2", TimeSpan.FromHours(8), "Test", "Test");
        var past = NoticeIntake.FromPipe(new NoticeMessage { Kind = "event", Title = "站会", At = "2026-10-24 09:00" }, T0.AddHours(6), china);
        var outcome = hub.Receive(past, T0.AddHours(6));
        var missed = hub.Receive(new NoticeInput { Origin = NoticeOrigin.Windows, AppKey = "windows:Teams", AppName = "Teams", InstanceKey = "w9", Title = "离线消息", Missed = true }, T0);
        check("Late: past events downgrade to ordinary notices and missed sleep notifications stay quiet",
            outcome.Notice!.Priority == NoticePriority.Normal && !NoticeClock.Alerting(outcome.Notice.Timing, T0.AddHours(6))
            && missed is { Receipt: NoticeReceipt.Accepted, Present: false, Reason: "late" } && !missed.Notice!.Viewed);

        var now = T0.AddHours(3);
        NoticeInput Reminder(string id, DateTimeOffset created, NoticeTiming? timing) => new()
        {
            Origin = NoticeOrigin.Windows, AppKey = "windows:Outlook", AppName = "Outlook", InstanceKey = id, Title = "会议", CreatedAt = created, Missed = true, Timing = timing
        };
        var wake = new NoticeHub();
        check("WakeReminders: due reminders and recent alarms still alert on wake while old ones stay recorded only",
            wake.Receive(Reminder("r1", now.AddMinutes(-1), new NoticeTiming { Kind = NoticeTimeKind.Event, StartsAt = now.AddMinutes(14) }), now).Present
            && wake.Receive(Reminder("r2", now.AddMinutes(-15), new NoticeTiming { Kind = NoticeTimeKind.Event, StartsAt = now }), now).Present
            && wake.Receive(Reminder("r3", now.AddMinutes(-2), new NoticeTiming { Kind = NoticeTimeKind.Alarm }), now).Present
            && wake.Receive(Reminder("r4", now.AddHours(-2), new NoticeTiming { Kind = NoticeTimeKind.Event, StartsAt = now.AddHours(-1) }), now) is { Present: false, Reason: "late" }
            && wake.Receive(Reminder("r5", now.AddMinutes(-40), new NoticeTiming { Kind = NoticeTimeKind.Alarm }), now) is { Present: false, Reason: "late" }
            && wake.Receive(Reminder("r6", now.AddMinutes(-1), null), now) is { Present: false, Reason: "late" });
    }

    private static void PipeAndAgent(Action<string, bool> check)
    {
        var hub = new NoticeHub();
        var piped = hub.Receive(Watch("b", "t1", new NoticeMessage { AppName = "b", Distro = "Ubuntu", ReplaceId = "t1" }), T0).Notice!;
        var agentStop = NoticeIntake.FromAgent(new NoticeMessage { Origin = "cli", AppName = "b", ReplaceId = "t1", Stop = true }, "Ubuntu", false, T0);
        bool agentCanStopPipe = hub.Receive(agentStop, T0.AddSeconds(1)).Receipt == NoticeReceipt.Updated && piped.Timing!.Stopped;

        var real = hub.Receive(NoticeIntake.FromAgent(new NoticeMessage { Origin = "cli", AppName = "b", ReplaceId = "t2", Kind = "stopwatch" }, "Ubuntu", false, T0) with
        { Timing = new NoticeTiming { Kind = NoticeTimeKind.Stopwatch, StartsAt = T0, Native = true } }, T0.AddSeconds(2)).Notice!;
        var spoof = hub.Receive(NoticeIntake.FromPipe(new NoticeMessage { AppName = "b", Distro = "Ubuntu", ReplaceId = "t2", Title = "伪造" }, T0), T0.AddSeconds(3));
        var spoofStop = hub.Receive(NoticeIntake.FromPipe(new NoticeMessage { AppName = "b", Distro = "Ubuntu", ReplaceId = "t2", Stop = true }, T0), T0.AddSeconds(4));
        var byAgent = hub.Receive(NoticeIntake.FromAgent(new NoticeMessage { Origin = "cli", AppName = "b", EventId = "job", Title = "a" }, "Ubuntu", false, T0), T0.AddSeconds(5));
        var byPipe = hub.Receive(NoticeIntake.FromPipe(new NoticeMessage { AppName = "b", Distro = "Ubuntu", EventId = "job", Title = "p" }, T0), T0.AddSeconds(6));
        check("PipeAndAgent: agent can stop pipe-delivered distro timers, but pipe can never replace, stop, or dedup agent notices",
            NoticeIntake.ViaPipe(piped.InstanceKey) && !NoticeIntake.ViaPipe(agentStop.InstanceKey) && agentCanStopPipe
            && spoof.Receipt == NoticeReceipt.Accepted && spoof.Notice != real && !real.Timing!.Stopped && spoofStop.Notice == spoof.Notice
            && byAgent.Receipt == NoticeReceipt.Accepted && byPipe.Receipt == NoticeReceipt.Accepted);

        var restarted = new NoticeHub();
        restarted.Load([new Notice { Origin = NoticeOrigin.Cli, AppKey = "cli:Ubuntu:b", AppName = "b", Distro = "Ubuntu", InstanceKey = "cli:Ubuntu:build", EventId = "build", Title = "构建中", ReceivedAt = T0, UpdatedAt = T0 }], [], T0.AddMinutes(1));
        var again = restarted.Receive(NoticeIntake.FromAgent(new NoticeMessage { Origin = "cli", AppName = "b", EventId = "build", Title = "构建中" }, "Ubuntu", false, T0), T0.AddMinutes(2));

        var both = new NoticeHub();
        var fromPipe = both.Receive(NoticeIntake.FromPipe(new NoticeMessage { AppName = "b", Distro = "Ubuntu", ReplaceId = "k", Title = "p" }, T0), T0).Notice!;
        var fromAgent = both.Receive(NoticeIntake.FromAgent(new NoticeMessage { Origin = "cli", AppName = "b", ReplaceId = "k", Title = "a" }, "Ubuntu", false, T0), T0.AddSeconds(1));
        var otherDistro = both.Receive(NoticeIntake.FromAgent(new NoticeMessage { Origin = "cli", AppName = "b", ReplaceId = "k", Title = "x" }, "Debian", false, T0), T0.AddSeconds(2));
        var pipeAgain = both.Receive(NoticeIntake.FromPipe(new NoticeMessage { AppName = "b", Distro = "Ubuntu", ReplaceId = "k", Title = "p2" }, T0), T0.AddSeconds(3));
        var agentAgain = both.Receive(NoticeIntake.FromAgent(new NoticeMessage { Origin = "cli", AppName = "b", ReplaceId = "k", Title = "a2" }, "Ubuntu", false, T0), T0.AddSeconds(4));
        check("PipeAndAgent: preserves upgrade eventId dedup, isolates distros, and hands ownership from pipe to agent cleanly",
            again.Receipt == NoticeReceipt.Duplicate && restarted.Notices.Count == 1
            && fromAgent.Notice == fromPipe && otherDistro.Receipt == NoticeReceipt.Accepted
            && pipeAgain.Receipt == NoticeReceipt.Accepted && pipeAgain.Notice != fromPipe
            && agentAgain.Notice == fromPipe && fromPipe.Title == "a2");
    }

    private static NoticeInput RunningWatch(string app, string key, DateTimeOffset? created = null) => new()
    {
        Origin = NoticeOrigin.Cli, AppKey = "cli::" + app, AppName = app, InstanceKey = "cli::" + app + ":" + key, ReplaceKey = key, Title = key, CreatedAt = created,
        Timing = new NoticeTiming { Kind = NoticeTimeKind.Stopwatch, StartsAt = T0, Native = true }
    };

    private static void FairnessAndSummary(Action<string, bool> check)
    {
        var hub = new NoticeHub();
        var alarm = hub.Receive(RunningWatch("clock", "tea"), T0).Notice!;
        var first = hub.Receive(RunningWatch("loop", "w0", created: T0.AddYears(5)), T0.AddSeconds(1)).Notice!;
        NoticeOutcome? last = null;
        for (int i = 1; i <= NoticeHub.MaxPending + 3; i++)
            last = hub.Receive(RunningWatch("loop", "w" + i, created: T0.AddYears(-1)), T0.AddSeconds(1 + i));
        var other = hub.Receive(RunningWatch("other", "x"), T0.AddMinutes(10));
        var small = new NoticeHub { MaxCount = 3 };
        for (int i = 0; i < 5; i++) small.Receive(RunningWatch("loop", "s" + i), T0.AddSeconds(i));
        var plain = small.Receive(new NoticeInput { Origin = NoticeOrigin.Windows, AppKey = "windows:Mail", AppName = "Mail", InstanceKey = "m1", Title = "邮件" }, T0.AddMinutes(1));
        check("PendingLimit: flooding app evicts its own oldest pending (ignoring forged future CreatedAt) without starving others",
            hub.Find(alarm.Id) is not null && hub.Find(first.Id) is null && hub.Find(last!.Notice!.Id) is not null
            && hub.Notices.Count(n => n.Timing is not null) == NoticeHub.MaxPending
            && other.Receipt == NoticeReceipt.Accepted && hub.Find(other.Notice!.Id) is not null
            && plain.Receipt == NoticeReceipt.Accepted && small.Find(plain.Notice!.Id) is not null);

        AttentionItem Alarm(string lane, string key, string group) => new()
        {
            Lane = lane, Kind = AttentionKind.Notice, Key = key, Group = group, Priority = NoticePriority.High, Urgent = true, Duration = TimeSpan.FromSeconds(1)
        };
        var c = new AttentionCoordinator();
        var now = T0;
        int shown = 0;
        for (int i = 0; i < 8; i++)
        {
            foreach (var change in c.Submit(Alarm("main", "t" + i, "cli:Ubuntu:job" + i), now)) if (change.Started is not null) shown++;
            now += TimeSpan.FromSeconds(2);
            foreach (var change in c.Tick(now)) if (change.Started is not null) shown++;
        }
        bool clockThrough = c.Submit(Alarm("second", "clock", "windows:Microsoft.WindowsAlarms"), now) is [{ Started.Key: "clock" }];

        var quiet = new AttentionCoordinator();
        quiet.SetSuppressed(true, T0, out _);
        var item = new AttentionItem { Lane = "main", Kind = AttentionKind.Notice, Key = "build", Duration = TimeSpan.FromSeconds(5) };
        quiet.Submit(item, T0); quiet.Submit(item, T0.AddSeconds(30));
        quiet.Submit(new AttentionItem { Lane = "main", Kind = AttentionKind.Notice, Key = "other", Duration = TimeSpan.FromSeconds(5) }, T0.AddSeconds(40));
        quiet.SetSuppressed(false, T0.AddMinutes(1), out int arrived);
        check("UrgentPerSource & Summary: caps per-source urgent alerts without blocking Windows Clock, and counts suppressed updates once",
            shown == AttentionCoordinator.UrgentLimit && clockThrough && arrived == 2);
    }
}
