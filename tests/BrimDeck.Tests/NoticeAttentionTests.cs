using BrimDeck.Core.Notices;

// Queueing, replacing, holding and dismissing notifications on the island.
internal static class NoticeAttentionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);

    internal static void Run(Action<string, bool> check)
    {
        Coordinator(check);
        LevelOrder(check);
        Attention(check);
        ProgressOrder(check);
    }

    private static AttentionItem Item(string lane, AttentionKind kind, string key, string group = "", NoticePriority priority = NoticePriority.Normal, double seconds = 6, bool refresh = false)
        => new() { Lane = lane, Kind = kind, Key = key, Group = group, Priority = priority, Duration = TimeSpan.FromSeconds(seconds), Refresh = refresh };

    private static void LevelOrder(Action<string, bool> check)
    {
        static AttentionItem Notice(string key, NoticeLevel level, string group = "") => new()
        {
            Lane = "main", Kind = AttentionKind.Notice, Key = key, Group = group, Level = level,
            Duration = TimeSpan.FromSeconds(4), Style = new NoticeStyle()
        };
        var lane = new AttentionCoordinator();
        var flashAt = T0.AddMilliseconds(100);
        lane.Submit(Notice("copy", NoticeLevel.Plain, "app"), T0);
        lane.Playing("main", T0.AddSeconds(2), T0);
        var flash = lane.Submit(Notice("message", NoticeLevel.Glow, "app"), flashAt);
        lane.Submit(Notice("copy2", NoticeLevel.Plain, "app"), T0.AddSeconds(2));
        lane.Tick(T0.AddSeconds(3));
        check("Attention: Flash interrupts a rebound, but Subtle cannot merge into or interrupt Flash",
            flash is [{ Ended.Key: "copy" }, { Started: { Key: "message", Subdued: false } }]
            && lane.Current("main")?.Key == "message" && lane.NextDeadline(T0.AddSeconds(3)) == flashAt.AddSeconds(4)
            && lane.Tick(flashAt.AddSeconds(4)) is [{ Ended.Key: "message" }, { Started.Key: "copy2" }]);

        var held = new AttentionCoordinator();
        held.Submit(Notice("copy", NoticeLevel.Plain), T0);
        held.Hold("main", true, T0);
        held.Submit(Notice("other", NoticeLevel.Plain), flashAt);
        held.Submit(Notice("message", NoticeLevel.Glow), flashAt);
        bool protectedCopy = held.Current("main")?.Key == "copy";
        held.Hold("main", false, flashAt);
        check("Attention: a held copy yields on release to Flash ahead of earlier Subtle notices",
            protectedCopy && held.NextDeadline(flashAt) == flashAt
            && held.Tick(flashAt) is [{ Ended.Key: "copy" }, { Started.Key: "message" }]);

        var burst = new AttentionCoordinator();
        bool limited = true;
        for (int i = 0; i <= AttentionCoordinator.RateLimit; i++)
        {
            var at = T0.AddSeconds(i * 2);
            burst.Submit(Notice("copy" + i, NoticeLevel.Plain), at);
            var message = Notice("message" + i, NoticeLevel.Glow);
            burst.Submit(message, at.AddMilliseconds(300));
            limited &= burst.Current("main") == message && message.Subdued == (i == AttentionCoordinator.RateLimit);
            burst.Dismiss("main", at.AddSeconds(1));
        }
        check("Attention: copies do not consume the three flashes allowed per window", limited);

        var update = new AttentionCoordinator();
        update.Submit(Notice("same", NoticeLevel.Plain), T0);
        var upgraded = Notice("same", NoticeLevel.Glow);
        update.Submit(upgraded, flashAt);
        check("Attention: upgrading the same event starts with its own style and duration",
            update.Current("main") == upgraded && update.NextDeadline(flashAt) == flashAt.AddSeconds(4));
    }

    private static void Coordinator(Action<string, bool> check)
    {
        var queue = new AttentionCoordinator();
        queue.Submit(Item("main", AttentionKind.Notice, "first", "A"), T0);
        queue.Submit(Item("main", AttentionKind.Notice, "second", "A"), T0.AddMilliseconds(500));
        bool merged = queue.Current("main") is { Key: "second", Count: 2 };
        queue.Hold("main", true, T0.AddSeconds(1));
        queue.Submit(Item("main", AttentionKind.Notice, "priority", "B", NoticePriority.High), T0.AddSeconds(2));
        queue.Tick(T0.AddSeconds(8));
        bool held = queue.Current("main")?.Key == "second" && queue.Queued("main").Single().Key == "priority";
        queue.Hold("main", false, T0.AddSeconds(8));
        queue.Tick(T0.AddSeconds(12));
        check("Coordinator: merges same-group bursts, holds active notice, and releases priority notice next",
            merged && held && queue.Current("main")?.Key == "priority");

        var playing = new AttentionCoordinator();
        playing.Submit(Item("main", AttentionKind.Notice, "first", "A"), T0);
        playing.Playing("main", T0.AddSeconds(4), T0);
        playing.Submit(Item("main", AttentionKind.Notice, "next", "B"), T0.AddSeconds(1));
        playing.Tick(T0.AddSeconds(2));
        bool waitsAnim = playing.Current("main")?.Key == "first";
        playing.Tick(T0.AddSeconds(4));
        bool afterAnim = playing.Current("main")?.Key == "next";
        playing.Playing("main", T0.AddSeconds(8), T0.AddSeconds(4));
        playing.Submit(Item("alarm", group: "clock", urgent: true), T0.AddSeconds(5));
        bool interrupted = playing.Current("main")?.Key == "alarm";
        playing.RemoveLane("main");
        check("Coordinator: waits for animation unless interrupted by urgent alarm, and RemoveLane clears deadline",
            waitsAnim && afterAnim && interrupted && playing.Current("main") is null && playing.NextDeadline(T0.AddSeconds(5)) is null);

        var screens = new AttentionCoordinator();
        var both = new List<AttentionChange>();
        for (int i = 0; i < 3; i++)
            foreach (var lane in new[] { "s1", "s2" }) both.AddRange(screens.Submit(Item(lane + i, AttentionKind.Notice, "k" + i, "G" + i), T0));
        bool rateOnce = both.Count == 6 && both.All(c => c.Started is { Subdued: false })
            && screens.Submit(Item("s3", AttentionKind.Notice, "k3", "G3"), T0) is [{ Started.Subdued: true }];
        var everywhere = screens.Withdraw("k0", T0.AddSeconds(1));
        screens.Dismiss("s11", T0.AddSeconds(1));
        var rings = new AttentionCoordinator();
        int rang = 0;
        for (int i = 0; i < AttentionCoordinator.UrgentLimit; i++)
            foreach (var lane in new[] { "a", "b" })
                rang += rings.Submit(new AttentionItem { Lane = lane + i, Kind = AttentionKind.Notice, Key = "alarm" + i, Group = "windows:Clock", Urgent = true, Priority = NoticePriority.High, Duration = TimeSpan.FromSeconds(8) }, T0).Count(c => c.Started is not null);
        check("Coordinator: multi-screen notices share rate/urgent limits, withdraw everywhere, and dismiss per lane",
            rateOnce && everywhere.Count == 2 && screens.Current("s10") is null && screens.Current("s20") is null
            && screens.Current("s11") is null && screens.Current("s21")?.Key == "k1" && rang == 2 * AttentionCoordinator.UrgentLimit);

        static AttentionItem Stay(string key, string group, bool urgent = false) => new()
        {
            Lane = "p", Kind = AttentionKind.Notice, Key = key, Group = group, Level = NoticeLevel.Persistent, Urgent = urgent, Duration = TimeSpan.FromSeconds(6)
        };
        var stay = new AttentionCoordinator();
        stay.Submit(Stay("call", "A"), T0);
        bool staysPast = stay.Tick(T0.AddSeconds(60)).Count == 0 && stay.NextDeadline(T0.AddSeconds(60)) == T0 + AttentionCoordinator.PersistentLimit;
        stay.Submit(Item("p", AttentionKind.Notice, "m1", "A"), T0.AddSeconds(61));
        stay.Submit(Item("p", AttentionKind.Notice, "hp", "B", NoticePriority.High), T0.AddSeconds(61));
        stay.Submit(Stay("alarm", "C", urgent: true), T0.AddSeconds(62));
        stay.Tick(T0.AddSeconds(100));
        bool queuedOrder = stay.Current("p") is { Key: "call", Count: 1 } && stay.Queued("p").Select(i => i.Key).SequenceEqual(["hp", "alarm"]);
        var handled = stay.Withdraw("call", T0.AddSeconds(101));
        stay.Tick(T0.AddSeconds(107));
        var capped = stay.Tick(T0.AddSeconds(107) + AttentionCoordinator.PersistentLimit);
        check("Coordinator: persistent notices resist preemption/stale-drop, advance on withdraw, and end at PersistentLimit",
            staysPast && queuedOrder && handled is [{ Ended.Key: "call" }, { Started.Key: "hp" }]
            && capped is [{ Ended.Key: "alarm" }] && stay.Current("p") is null);

        stay.Submit(Stay("job", "J"), T0.AddSeconds(400));
        stay.Hold("p", true, T0.AddSeconds(401));
        stay.Tick(T0.AddSeconds(400) + AttentionCoordinator.PersistentLimit + TimeSpan.FromMinutes(1));
        stay.Hold("p", false, T0.AddSeconds(700));
        bool heldLimit = stay.Current("p")?.Key == "job";
        var plainAgain = stay.Submit(Item("p", AttentionKind.Notice, "job", "J"), T0.AddSeconds(701));
        bool downgraded = plainAgain is [{ Updated: { Key: "job", Persistent: false } }] && stay.NextDeadline(T0.AddSeconds(701)) == T0.AddSeconds(707);
        stay.Submit(Stay("job", "J"), T0.AddSeconds(702));
        bool reupgraded = stay.NextDeadline(T0.AddSeconds(702)) == T0.AddSeconds(702) + AttentionCoordinator.PersistentLimit;
        var unhurried = new AttentionCoordinator();
        for (int i = 0; i < AttentionCoordinator.RateLimit; i++) unhurried.Submit(Item("u" + i, AttentionKind.Notice, "n" + i, "G" + i), T0);
        check("Coordinator: persistent notices honor Hold, downgrade/upgrade in place, and are never rate-subdued",
            heldLimit && downgraded && reupgraded
            && unhurried.Submit(new AttentionItem { Lane = "p", Kind = AttentionKind.Notice, Key = "stay", Level = NoticeLevel.Persistent, Duration = TimeSpan.FromSeconds(6) }, T0) is [{ Started: { Persistent: true, Subdued: false } }]);

        static AttentionItem On(string lane, string key) => new() { Lane = lane, Kind = AttentionKind.Notice, Key = key, Group = key, Level = NoticeLevel.Persistent, Duration = TimeSpan.FromSeconds(6) };
        var opening = new AttentionCoordinator();
        foreach (var lane in new[] { "a", "b" }) { opening.Submit(On(lane, "call"), T0); opening.Submit(On(lane, "alarm"), T0); }
        opening.Submit(Item("d", AttentionKind.Track, "track", seconds: 30), T0);
        var opened = opening.SetBusy("a", true, T0.AddSeconds(1));
        bool blockedWhileOpen = opening.Submit(On("b", "late"), T0.AddSeconds(2)).Count == 0 && opening.AnyOpen;
        opening.SetLeaving("a", true);
        opening.Submit(On("b", "after"), T0.AddSeconds(4));
        check("Coordinator: opening a panel clears notices across screens (keeping Track) and SetLeaving resumes arrivals",
            new[] { "a", "b" }.All(l => opening.Queued(l).Count == 0) && opened.All(c => c.Started is null)
            && opening.Current("d")?.Key == "track" && blockedWhileOpen && opening.Current("b")?.Key == "after" && !opening.AnyOpen);

        var leaving = new AttentionCoordinator();
        leaving.SetBusy("l", true, T0);
        leaving.Submit(Item("l", AttentionKind.Notice, "open", "A"), T0.AddSeconds(1));
        leaving.SetLeaving("l", true);
        leaving.Submit(Item("l", AttentionKind.Notice, "left", "B"), T0.AddSeconds(2));
        var closed = leaving.SetBusy("l", false, T0.AddSeconds(2.3));
        leaving.SetBusy("l", true, T0.AddSeconds(20));
        leaving.SetLeaving("l", true);
        leaving.Submit(Item("l", AttentionKind.Notice, "back", "C"), T0.AddSeconds(21));
        leaving.SetLeaving("l", false);
        check("Coordinator: notices arriving while leaving queue for panel close unless pointer returns",
            closed.Single().Started?.Key == "left" && leaving.Queued("l").Count == 0);

        var quiet = new AttentionCoordinator();
        quiet.Submit(Item("m", AttentionKind.Notice, "a", "A"), T0);
        quiet.Submit(Item("m", AttentionKind.Notice, "b", "B"), T0);
        var silenced = quiet.SetSuppressed(true, T0.AddSeconds(1), out _);
        quiet.Submit(Item("m", AttentionKind.Notice, "c", "C"), T0.AddSeconds(2));
        quiet.SetSuppressed(false, T0.AddSeconds(3), out int arrived);
        var cancel = new AttentionCoordinator();
        cancel.Submit(Item("c", AttentionKind.Notice, "n1", "a"), T0);
        cancel.Submit(Item("c", AttentionKind.Notice, "n2", "b", NoticePriority.High), T0.AddSeconds(1));
        var cancelled = cancel.Remove(item => item.IsNotice, T0.AddSeconds(3));
        check("Coordinator: suppression counts waiting/arriving notices and Remove cancels active and queued items",
            silenced.Single().Ended?.Key == "a" && arrived == 2 && quiet.Current("m") is null
            && cancelled.All(c => c.Started?.IsNotice != true) && cancel.Current("c") is null && cancel.Queued("c").Count == 0);

        var gated = new AttentionCoordinator { CanShow = item => item.Key != "g2" };
        gated.Submit(Item("g", AttentionKind.Notice, "g1", "a", seconds: 2), T0);
        gated.Submit(Item("g", AttentionKind.Notice, "g2", "b", seconds: 2), T0.AddSeconds(1));
        gated.Submit(Item("g", AttentionKind.Notice, "g3", "c", seconds: 2), T0.AddSeconds(1.5));
        gated.Tick(T0.AddSeconds(2.5));
        var flood = new AttentionCoordinator();
        flood.Submit(Item("f", AttentionKind.Notice, "first", "x", NoticePriority.High, seconds: 3600), T0);
        for (int i = 0; i < 2000; i++) flood.Submit(Item("f", AttentionKind.Notice, "h" + i, "g" + i, NoticePriority.High), T0.AddMilliseconds(i));
        bool bounded = flood.Queued("f").Count == AttentionCoordinator.QueueLimit;
        flood.Dismiss("f", T0.AddHours(8));
        check("Coordinator: CanShow skips refused items, queue enforces QueueLimit, and stale high-priority items expire",
            gated.Current("g")?.Key == "g3" && bounded && flood.Current("f") is null && flood.Queued("f").Count == 0);
    }

    private static AttentionItem Item(string key, string group = "g", bool refresh = false, bool urgent = false, double seconds = 6) => new()
    {
        Lane = "main", Kind = AttentionKind.Notice, Key = key, Group = group, Refresh = refresh, Urgent = urgent,
        Priority = urgent ? NoticePriority.High : NoticePriority.Normal, Duration = TimeSpan.FromSeconds(seconds)
    };

    private static void Attention(Action<string, bool> check)
    {
        var coordinator = new AttentionCoordinator();
        coordinator.Submit(Item("task"), T0);
        var t = T0;
        for (int i = 0; i < 100; i++) { t = t.AddSeconds(1); if (coordinator.Current("main") is not null) coordinator.Submit(Item("task", refresh: true), t); coordinator.Tick(t); }
        var held = new AttentionCoordinator();
        held.Submit(Item("task"), T0);
        held.Submit(Item("task", refresh: true), T0.AddSeconds(5));
        held.Tick(T0.AddSeconds(6));
        check("Attention: progress refresh extends briefly near end but caps total island hold",
            coordinator.Current("main") is null && held.Current("main")?.Key == "task");

        var copied = new AttentionCoordinator();
        copied.Submit(Item("copy"), T0);
        copied.Submit(new AttentionItem { Lane = "main", Kind = AttentionKind.Notice, Key = "copy", Group = "g", Refresh = true, Restart = true, Duration = TimeSpan.FromSeconds(6) }, T0.AddSeconds(5.8));
        copied.Tick(T0.AddSeconds(11.5));
        bool copyStays = copied.Current("main")?.Key == "copy";
        copied.Tick(T0.AddSeconds(12.5));
        check("Attention: the next copy, near the end of the last one's time, shows for its whole duration",
            copyStays && copied.Current("main") is null);

        var timer = new AttentionCoordinator();
        timer.Submit(Item("timer", seconds: 6), T0);
        var rang = timer.Submit(Item("timer", urgent: true, seconds: 8), T0.AddSeconds(5));
        timer.Tick(T0.AddSeconds(12));
        var hovered = new AttentionCoordinator();
        hovered.Submit(Item("timer"), T0);
        hovered.Hold("main", true, T0.AddSeconds(1));
        hovered.Submit(Item("timer", urgent: true), T0.AddSeconds(2));
        var spent = new AttentionCoordinator();
        for (int i = 0; i < AttentionCoordinator.UrgentLimit; i++) { spent.Submit(Item("a" + i, urgent: true), T0.AddSeconds(i * 10)); spent.Dismiss("main", T0.AddSeconds(i * 10 + 1)); }
        spent.Submit(Item("timer"), T0.AddSeconds(40));
        spent.Submit(Item("timer", urgent: true), T0.AddSeconds(41));
        var burst = new AttentionCoordinator();
        burst.Submit(Item("a", group: "cli"), T0);
        burst.Submit(Item("b", group: "cli", urgent: true), T0.AddMilliseconds(100));
        check("Attention: due timer upgrades cleanly (respecting Hold and UrgentLimit) and alarms never merge into bursts",
            rang.Any(c => c.Started is { Urgent: true }) && timer.Current("main")?.Key == "timer"
            && hovered.Current("main") is { Key: "timer", Urgent: false }
            && spent.Current("main")?.Key == "timer"
            && burst.Current("main") is { Key: "b", Count: 1 });
    }

    private static void ProgressOrder(Action<string, bool> check)
    {
        var hub = new NoticeHub();
        NoticeInput Task(string key, double progress) => new()
        {
            Origin = NoticeOrigin.Cli, AppKey = "cli:build", AppName = "build", InstanceKey = "cli:" + key, ReplaceKey = key, Title = key, Progress = progress
        };
        hub.Receive(Task("a", .1), T0);
        hub.Receive(Task("b", .1), T0.AddSeconds(1));
        var step = hub.Receive(Task("a", .5), T0.AddSeconds(2));
        bool keptOrder = step.Receipt == NoticeReceipt.Updated && hub.Notices[0].Title == "b" && hub.Notices[1].Title == "a";
        hub.Receive(Task("a", 1), T0.AddSeconds(3));
        var full = new NoticeHub { MaxCount = 3 };
        var ids = new List<string>();
        for (int i = 0; i < 6; i++)
            ids.Add(full.Receive(new NoticeInput { Origin = NoticeOrigin.Cli, AppKey = "cli:x", AppName = "x", InstanceKey = "cli:n" + i, Title = "n" + i }, T0.AddSeconds(i)).Notice!.Id);
        bool capped = full.Notices.Count == 3 && ids.Take(3).All(id => full.Find(id) is null) && ids.Skip(3).All(id => full.Find(id) is not null);
        full.Prune(T0.AddDays(2));
        check("ProgressOrder: progress preserves list order while completion bubbles to top, and MaxCount/Prune keep index intact",
            keptOrder && hub.Notices[0].Title == "a" && capped && full.Notices.Count == 0 && ids.All(id => full.Find(id) is null));
    }
}
