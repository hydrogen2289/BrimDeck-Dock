using BrimDeck.Core;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;
using BrimDeck.Protocol.DBus;

// Time-kind notices: durations, wall-clock/DST/timezone parsing, DateTimeOffset range safety, CLI, Hub, and Windows classification.
internal static class NoticeTimeTests
{
    private static readonly DateTimeOffset TimeNow = new(2026, 10, 24, 6, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo China = TimeZoneInfo.CreateCustomTimeZone("Test/China", TimeSpan.FromHours(8), "Test China", "Test China");
    // UTC+1, with daylight saving (+2) from the last Sunday of March 02:00 to the last Sunday of October 03:00.
    private static readonly TimeZoneInfo Summer = TimeZoneInfo.CreateCustomTimeZone("Test/Summer", TimeSpan.FromHours(1), "Test Summer", "Test Standard", "Test Daylight",
    [
        TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday))
    ]);

    public static void Run(Action<string, bool> check)
    {
        string language = Loc.Language;
        Loc.Use(Loc.Chinese);
        try
        {
            DurationsAndTimes(check);
            ValidationAndCli(check);
            ResolveAndClock(check);
            Hub(check);
            ClassifyAndUrgent(check);
        }
        finally { Loc.Use(language); }
    }

    private static void DurationsAndTimes(Action<string, bool> check)
    {
        check("Durations: parses ordered units and refuses malformed/overflow inputs",
            NoticeTimes.ParseDuration("25m") == TimeSpan.FromMinutes(25) && NoticeTimes.ParseDuration("1h30m") == TimeSpan.FromMinutes(90)
            && NoticeTimes.ParseDuration("2d") == TimeSpan.FromDays(2) && NoticeTimes.ParseDuration("1H 5m") == TimeSpan.FromMinutes(65)
            && new[] { "", "m", "5", "30m1h", "1h1h", "-5m", new string('1', 50) + "m" }.All(t => NoticeTimes.ParseDuration(t) is null));

        check("Times: resolves today/tomorrow clock times, ISO offsets, local dates, and rejects malformed text",
            NoticeTimes.ParseTime("15:30", TimeNow, China) == new DateTimeOffset(2026, 10, 24, 7, 30, 0, TimeSpan.Zero)
            && NoticeTimes.ParseTime("13:00", TimeNow, China) == new DateTimeOffset(2026, 10, 25, 5, 0, 0, TimeSpan.Zero)
            && NoticeTimes.ParseTime("14:00", TimeNow, China) == new DateTimeOffset(2026, 10, 25, 6, 0, 0, TimeSpan.Zero)
            && NoticeTimes.ParseTime("2026-10-24T15:30:00+02:00", TimeNow, China) == new DateTimeOffset(2026, 10, 24, 13, 30, 0, TimeSpan.Zero)
            && NoticeTimes.ParseTime("2026-10-26 09:00", TimeNow, China) == new DateTimeOffset(2026, 10, 26, 1, 0, 0, TimeSpan.Zero)
            && new[] { "soon", "25:00", "15:30+08:00", "", "2026-13-01 10:00" }.All(t => NoticeTimes.ParseTime(t, TimeNow, China) is null));

        check("DST & timezone boundaries: handles spring-forward gap, fall-back ambiguity, and cross-DST tomorrow offset",
            NoticeTimes.FromLocal(new DateTime(2026, 3, 29, 2, 30, 0), Summer) == new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero)
            && NoticeTimes.FromLocal(new DateTime(2026, 10, 25, 2, 30, 0), Summer) == new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero)
            && NoticeTimes.ParseTime("15:30", new DateTimeOffset(2026, 10, 24, 20, 0, 0, TimeSpan.Zero), Summer) == new DateTimeOffset(2026, 10, 25, 14, 30, 0, TimeSpan.Zero));
    }

    private static void ValidationAndCli(Action<string, bool> check)
    {
        string? CheckTime(NoticeMessage message) => NoticeTimes.Check(message, TimeNow, China);
        var behind = TimeZoneInfo.CreateCustomTimeZone("Test/Behind", TimeSpan.FromHours(-5), "Test Behind", "Test Behind");
        check("Validation: rejects unknown kind, out-of-range duration/time, duplicate/missing time, and requires key on stop",
            CheckTime(new NoticeMessage { Kind = "reminder" }) == "bad-kind"
            && CheckTime(new NoticeMessage { Kind = "countdown", InMs = 0 }) == "bad-duration"
            && CheckTime(new NoticeMessage { Kind = "countdown", InMs = (long)TimeSpan.FromDays(32).TotalMilliseconds }) == "bad-duration"
            && CheckTime(new NoticeMessage { Kind = "event", InMs = 60000, LeadMs = -1 }) == "bad-duration"
            && CheckTime(new NoticeMessage { Kind = "countdown" }) == "no-time" && CheckTime(new NoticeMessage { Kind = "countdown", At = "15:30", InMs = 1000 }) == "time-twice"
            && CheckTime(new NoticeMessage { Kind = "event", At = "2028-01-01 10:00" }) == "bad-time"
            && CheckTime(new NoticeMessage { Kind = "countdown", At = "2026-10-24T05:00:00Z" }) == "bad-time"
            && CheckTime(new NoticeMessage { At = "15:30" }) == "no-kind" && CheckTime(new NoticeMessage { Kind = "stopwatch", Stop = true }) == "no-key"
            && NoticeProtocol.Validate(new NoticeMessage { Kind = "countdown", InMs = 60000 }) is null
            && NoticeProtocol.Validate(new NoticeMessage { Kind = "mail" }) == "empty"
            && NoticeProtocol.Validate(new NoticeMessage { Title = "x", Kind = "event", At = new string('1', 41) }) == "bad-time");

        // Year 1 ahead of UTC and year 9999 behind UTC lie outside DateTimeOffset: must refuse cleanly without throwing.
        check("DateTimeOffset edges: 0001/9999 wall-clock times with offsets refuse cleanly as bad-time/null",
            CheckTime(new NoticeMessage { Kind = "event", At = "0001-01-01 00:00" }) == "bad-time"
            && CheckTime(new NoticeMessage { Kind = "countdown", At = "0001-01-01T00:00:00+08:00" }) == "bad-time"
            && NoticeTimes.Check(new NoticeMessage { Kind = "event", At = "9999-12-31 23:00" }, TimeNow, behind) == "bad-time"
            && NoticeTimes.Check(new NoticeMessage { Kind = "countdown", At = "9999-12-31T23:00:00-05:00" }, TimeNow, behind) == "bad-time"
            && NoticeTimes.FromLocal(new DateTime(1, 1, 1, 0, 0, 0), China) is null && NoticeTimes.FromLocal(new DateTime(9999, 12, 31, 23, 0, 0), behind) is null);

        var back = NoticeProtocol.Deserialize(NoticeProtocol.Serialize(new NoticeMessage { Kind = "event", At = "15:00", LeadMs = 600000, Until = "16:00", Stop = false }));
        var mail = FreedesktopNotifications.ToNotice(["thunderbird", 0u, "", "New mail", "From Ann", new List<object>(), new Dictionary<object, object> { ["category"] = new DBusVariant("s", "email.arrived") }, -1], 1);
        check("Wire & CLI: round-trips time fields, maps D-Bus email.arrived, and parses brim-notify timer/stopwatch/event/stop/--kind",
            back is { Kind: "event", At: "15:00", LeadMs: 600000, Until: "16:00", Stop: false } && mail is { Kind: NoticeTimes.Mail, Category: "message" }
            && NotifyCommandLine.Parse(["timer", "25m", "番茄"]).Message is { Kind: "countdown", InMs: 1_500_000, Title: "番茄" }
            && NotifyCommandLine.Parse(["timer", "--at", "15:30", "开会", "-r", "meet"]).Message is { At: "15:30", ReplaceId: "meet" }
            && NotifyCommandLine.Parse(["stopwatch", "构建", "-r", "b1"]).Message is { Kind: "stopwatch", ReplaceId: "b1" }
            && NotifyCommandLine.Parse(["event", "周会", "--at", "15:00", "--remind", "10m", "--ends", "16:00"]).Message is { Kind: "event", LeadMs: 600_000, Until: "16:00" }
            && NotifyCommandLine.Parse(["stop", "b1", "-s", "make"]).Message is { Stop: true, ReplaceId: "b1", AppName: "make" }
            && NotifyCommandLine.Parse(["新邮件", "--kind", "MAIL"]).Message?.Kind == "mail"
            && NotifyCommandLine.Parse(["timer", "--at", "15:00", "--in", "5m"]).Kind == NotifyCommandKind.Error
            && NotifyCommandLine.Parse(["x", "--at", "15:00"]).Kind == NotifyCommandKind.Error && NotifyCommandLine.Parse(["x", "--kind", "event"]).Kind == NotifyCommandKind.Error);
    }

    private static void ResolveAndClock(Action<string, bool> check)
    {
        var countdown = NoticeTimeIntake.Resolve(new NoticeMessage { Kind = "countdown", InMs = 60_000 }, TimeNow, China);
        var meeting = NoticeTimeIntake.Resolve(new NoticeMessage { Kind = "event", At = "15:00", LeadMs = 600_000, Until = "16:00" }, TimeNow, China)!;
        var soon = NoticeTimeIntake.Resolve(new NoticeMessage { Kind = "event", InMs = 300_000, LeadMs = 600_000 }, TimeNow, China)!;
        var started = NoticeTimeIntake.Resolve(new NoticeMessage { Kind = "event", At = "2026-10-24 13:30", Until = "2026-10-24 13:00" }, TimeNow, China)!;
        check("Intake resolve: computes countdown/event stages, drops end-before-start, and ignores stop/plain",
            countdown is { Kind: NoticeTimeKind.Countdown, Native: true, Stage: 0 } && countdown.EndsAt == TimeNow.AddMinutes(1)
            && meeting.StartsAt == TimeNow.AddHours(1) && meeting.EndsAt == TimeNow.AddHours(2) && meeting.RemindAt == TimeNow.AddMinutes(50)
            && soon.Stage == 1 && started is { Stage: 2, EndsAt: null }
            && NoticeTimeIntake.Resolve(new NoticeMessage { Kind = "stopwatch", Stop = true, ReplaceId = "k" }, TimeNow, China) is null);

        var live = new NoticeTiming { Kind = NoticeTimeKind.Countdown, StartsAt = TimeNow, EndsAt = TimeNow.AddMinutes(25), Native = true };
        var watch = new NoticeTiming { Kind = NoticeTimeKind.Stopwatch, StartsAt = TimeNow, Native = true };
        var twoStep = new NoticeTiming { Kind = NoticeTimeKind.Event, StartsAt = TimeNow.AddMinutes(10), RemindAt = TimeNow.AddMinutes(5), Native = true };
        var slept = new NoticeTiming { Kind = NoticeTimeKind.Event, StartsAt = TimeNow.AddMinutes(10), RemindAt = TimeNow.AddMinutes(5), Native = true };
        check("Clock: tracks IsLive/Fraction/Alerting/Actions and advances two-step and slept-through events",
            NoticeClock.IsLive(live, TimeNow) && !NoticeClock.IsLive(live, TimeNow.AddMinutes(25))
            && Math.Abs(NoticeClock.Fraction(live, TimeNow.AddMinutes(5))!.Value - .2) < 1e-9
            && NoticeClock.Alerting(new NoticeTiming { Kind = NoticeTimeKind.Alarm }) && !NoticeClock.Alerting(live)
            && NoticeClock.Actions(live, TimeNow).Single().Key == NoticeClock.CancelAction
            && NoticeClock.Actions(watch, TimeNow).Single().Key == NoticeClock.StopAction
            && NoticeClock.Actions(new NoticeTiming { Kind = NoticeTimeKind.Countdown, EndsAt = TimeNow, Native = true, Stage = 1 }, TimeNow.AddMinutes(1)).Single().Key == NoticeClock.SnoozeAction
            && NoticeClock.Advance(twoStep, TimeNow.AddMinutes(5)) == TimeNow.AddMinutes(5) && twoStep.Stage == 1
            && NoticeClock.Advance(twoStep, TimeNow.AddMinutes(10)) == TimeNow.AddMinutes(10) && twoStep.Stage == 2 && NoticeClock.NextDue(twoStep) is null
            && NoticeClock.Advance(slept, TimeNow.AddMinutes(12)) == TimeNow.AddMinutes(10) && slept.Stage == 2);
    }

    private static NoticeInput Timed(NoticeMessage message, DateTimeOffset now, string source = "brim-notify")
    {
        message.AppName ??= source;
        message.EventId ??= Guid.NewGuid().ToString("N");
        return NoticeIntake.FromPipe(message, now, China);
    }

    private static void Hub(Action<string, bool> check)
    {
        var rules = new Dictionary<string, NoticeAppRule> { ["cli:quiet"] = new() { Key = "cli:quiet", Level = NoticeLevel.Silent } };
        var hub = new NoticeHub(key => rules.GetValueOrDefault(key));
        var start = hub.Receive(Timed(new NoticeMessage { Kind = "countdown", InMs = 60_000, ReplaceId = "tea" }, TimeNow), TimeNow);
        var tea = start.Notice!;
        hub.Receive(Timed(new NoticeMessage { Title = "other" }, TimeNow.AddSeconds(10)), TimeNow.AddSeconds(10));
        hub.MarkAllViewed();
        var fired = hub.FireDue(TimeNow.AddMinutes(1));
        bool snoozed = hub.Snooze(tea.Id, NoticeClock.Snooze, TimeNow.AddMinutes(2)) && hub.NextDue() == TimeNow.AddMinutes(7);
        bool missedSnooze = hub.FireDue(TimeNow.AddMinutes(30)).Count == 0 && tea.Timing!.Stage == 1;
        hub.Receive(Timed(new NoticeMessage { Kind = "countdown", InMs = 1000 }, TimeNow, "quiet"), TimeNow);
        bool silentSkipped = hub.FireDue(TimeNow.AddSeconds(1)).Count == 0;
        check("Hub timers: fires due countdowns high-priority/unseen, supports snooze, drops >10m missed, and respects Silent",
            start is { Receipt: NoticeReceipt.Accepted, Present: true } && fired.Single() == tea && !tea.Viewed && tea.Priority == NoticePriority.High
            && snoozed && missedSnooze && silentSkipped);

        var watch = hub.Receive(Timed(new NoticeMessage { Kind = "stopwatch", ReplaceId = "build", Title = "构建" }, TimeNow), TimeNow).Notice!;
        var stopped = hub.Receive(Timed(new NoticeMessage { Kind = "stopwatch", Stop = true, ReplaceId = "build" }, TimeNow.AddSeconds(90)), TimeNow.AddSeconds(90));
        var keeper = new NoticeHub { Retention = TimeSpan.FromHours(24) };
        var week = keeper.Receive(Timed(new NoticeMessage { Kind = "event", Title = "复盘", InMs = (long)TimeSpan.FromDays(3).TotalMilliseconds }, TimeNow), TimeNow).Notice!;
        keeper.Prune(TimeNow.AddDays(2));
        bool keptBeforeDue = keeper.Notices.Contains(week);
        keeper.FireDue(TimeNow.AddDays(3));
        keeper.Prune(TimeNow.AddDays(3) + keeper.Retention + TimeSpan.FromSeconds(1));
        check("Hub stopwatch & future events: stops matching source only and retains future events until after firing",
            stopped is { Receipt: NoticeReceipt.Updated, Present: false } && watch.Timing is { Stopped: true } && watch.Timing.EndsAt == TimeNow.AddSeconds(90)
            && hub.Receive(Timed(new NoticeMessage { Kind = "stopwatch", Stop = true, ReplaceId = "tea" }, TimeNow, "quiet"), TimeNow).Receipt == NoticeReceipt.Filtered
            && keptBeforeDue && !keeper.Notices.Contains(week));

        var root = Path.Combine(Path.GetTempPath(), "BrimDeck-TimeTests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var history = new NoticeHistory(root, new NoticeHistory.PlainProtector());
            history.Save(hub.Notices, hub.KnownApps);
            history.Load(out var saved, out var apps);
            var restored = new NoticeHub();
            restored.Load(saved, apps, TimeNow.AddMinutes(31));
            var again = restored.Find(tea.Id)!;
            var other = restored.Notices.First(n => n.Timing is null);
            check("Hub timing persistence: survives NoticeHistory reload with native SourcePresent preserved",
                again.Timing is { Kind: NoticeTimeKind.Countdown, Stage: 1, Native: true } && again.SourcePresent && !other.SourcePresent);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private static NoticeInput Toast(string appId, string title, string body, string name = "App", DateTimeOffset? created = null) => new()
    {
        Origin = NoticeOrigin.Windows, AppKey = NoticeKeys.Windows(appId), AppId = appId, AppName = name, InstanceKey = "t:" + Guid.NewGuid().ToString("N"),
        Title = title, Body = body, CreatedAt = created ?? TimeNow
    };

    private static void ClassifyAndUrgent(Action<string, bool> check)
    {
        const string clock = "Microsoft.WindowsAlarms_8wekyb3d8bbwe!App", outlook = "Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows",
            classic = "Microsoft.Office.OUTLOOK.EXE.15", teams = "MSTeams_8wekyb3d8bbwe!MSTeams", calendar = "Microsoft.M365Companions_8wekyb3d8bbwe!Calendar";
        NoticeTiming? Kind(NoticeInput input) => NoticeTimeSources.Classify(input, China).Timing;
        var created = new DateTimeOffset(2026, 10, 24, 6, 50, 0, TimeSpan.Zero);
        var lateNight = new DateTimeOffset(2026, 10, 24, 15, 50, 0, TimeSpan.Zero); // 23:50 local
        check("Classify: Clock/ToDo alarms and Outlook mail vs relative/range/cross-midnight reminders",
            Kind(Toast(clock, "闹钟", "7:00")) is { Kind: NoticeTimeKind.Alarm }
            && Kind(Toast("Microsoft.Todos_8wekyb3d8bbwe!App", "交房租", "今天")) is { Kind: NoticeTimeKind.Alarm }
            && Kind(Toast(outlook, "张三", "周报\n3:00 前回复")) is { Kind: NoticeTimeKind.Mail }
            && Kind(Toast(outlook, "周会", "15 分钟后\n会议室 A")) is { Kind: NoticeTimeKind.Event } m15 && m15.StartsAt == TimeNow.AddMinutes(15)
            && Kind(Toast(classic, "Standup", "In 5 minutes"))?.StartsAt == TimeNow.AddMinutes(5)
            && Kind(Toast(outlook, "周会", "下午3:00 - 下午3:30", created: created))?.StartsAt == new DateTimeOffset(2026, 10, 24, 7, 0, 0, TimeSpan.Zero)
            && Kind(Toast(outlook, "晨会", "上午9:00 - 上午9:30", created: lateNight))?.StartsAt == new DateTimeOffset(2026, 10, 25, 1, 0, 0, TimeSpan.Zero)
            && Kind(Toast(outlook, "x", "下午13:00 - 下午14:00"))?.StartsAt is null);

        var gmail = Toast("Chrome", "张三", "周报") with { AppKey = "windows:Chrome|mail.google.com" };
        var gmailReminder = Toast("Chrome", "周会", "15 分钟后") with { AppKey = "windows:Chrome|mail.google.com" };
        var googleCalendar = Toast("Chrome", "牙医", "下午3:00 - 下午4:00", created: created) with { AppKey = "windows:Chrome|calendar.google.com" };
        check("Classify: Teams meetings vs chat, Calendar/Thunderbird, webmail/webcal, and skips non-Windows or pre-classified",
            NoticeTimeSources.Classify(Toast(teams, "李四", "晚上一起吃饭吗"), China).Timing is null
            && Kind(Toast(teams, "设计评审", "会议已开始")) is { Kind: NoticeTimeKind.Event }
            && Kind(Toast(calendar, "牙医", "明天")) is { Kind: NoticeTimeKind.Event, StartsAt: null }
            && Kind(Toast("E7CF176E110C211B", "Ann", "Hello", name: "Mozilla Thunderbird")) is { Kind: NoticeTimeKind.Mail }
            && Kind(gmail) is { Kind: NoticeTimeKind.Mail } && Kind(gmailReminder)?.StartsAt == TimeNow.AddMinutes(15)
            && Kind(googleCalendar)?.StartsAt == new DateTimeOffset(2026, 10, 24, 7, 0, 0, TimeSpan.Zero)
            && NoticeTimeSources.Classify(Toast("Chrome", "x", "15 分钟后") with { AppKey = "windows:Chrome|github.com" }, China).Timing is null
            && NoticeTimeSources.Classify(Toast(outlook, "x", "y") with { Origin = NoticeOrigin.Wsl }, China).Timing is null
            && NoticeTimeSources.ForApp(clock.ToUpperInvariant())?.Id == "clock");

        var coordinator = new AttentionCoordinator();
        AttentionItem Item(string lane, bool urgent = false) => new() { Lane = lane, Kind = AttentionKind.Notice, Key = lane, Group = lane, Duration = TimeSpan.FromSeconds(5), Urgent = urgent, Priority = urgent ? NoticePriority.High : NoticePriority.Normal };
        foreach (var lane in new[] { "a", "b", "c", "d" }) coordinator.Submit(Item(lane), TimeNow);
        coordinator.Submit(Item("alarm", urgent: true), TimeNow);
        check("Urgent: alarms bypass ordinary rate-limit subduing",
            coordinator.Current("c") is { Subdued: false } && coordinator.Current("d") is { Subdued: true } && coordinator.Current("alarm") is { Subdued: false });
    }
}
