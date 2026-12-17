using System.Diagnostics;
using BrimDeck.Core;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;

// Retention, restoring during intake, and protecting unrelated files when history is changed.
internal static class NoticeHistoryTests
{
    internal static void Run(string root, Action<string, bool> check)
    {
        string language = Loc.Language;
        Loc.Use(Loc.Chinese);
        try
        {
            Retention(check);
            Pending(check);
            LoadingAndRemovals(check);
            HistoryFile(root, check);
            HistoryLinks(root, check);
            Folder(root, check);
            Plan(check);
        }
        finally { Loc.Use(language); }
    }

    private static readonly DateTimeOffset T0 = new(2026, 10, 24, 6, 0, 0, TimeSpan.Zero);

    private static NoticeInput Cli(string name, string? eventId, string title = "t", NoticeTiming? timing = null) => NoticeIntake.FromPipe(
        new NoticeMessage { AppName = name, EventId = eventId, Title = title }, T0) with { Timing = timing };

    private static NoticeInput Watch(string name, string key, NoticeMessage? message = null) => NoticeIntake.FromPipe(
        message ?? new NoticeMessage { AppName = name, ReplaceId = key, Title = key }, T0) with
    { Timing = new NoticeTiming { Kind = NoticeTimeKind.Stopwatch, StartsAt = T0, Native = true } };

    private static void Retention(Action<string, bool> check)
    {
        var hub = new NoticeHub { Retention = TimeSpan.FromHours(1) };
        var watch = hub.Receive(Cli("w", "w1", timing: new NoticeTiming { Kind = NoticeTimeKind.Stopwatch, StartsAt = T0, Native = true }), T0).Notice!;
        hub.Prune(T0.AddDays(2));
        hub.StopTimer(watch.Id, T0.AddDays(2));
        hub.Prune(T0.AddDays(2).AddMinutes(1));
        bool keptStopped = hub.Find(watch.Id) is not null;
        hub.Prune(T0.AddDays(2) + hub.Retention + TimeSpan.FromSeconds(1));

        var timer = hub.Receive(Cli("c", "c1", timing: new NoticeTiming { Kind = NoticeTimeKind.Countdown, StartsAt = T0, EndsAt = T0.AddHours(2), Native = true }), T0).Notice!;
        var rang = hub.FireDue(T0.AddHours(2));
        hub.Prune(T0.AddHours(2).AddMinutes(30));
        check("Retention: stopped stopwatch and fired countdown retain from stop/fire time and allow snooze",
            keptStopped && hub.Find(watch.Id) is null && rang.Contains(timer) && hub.Find(timer.Id) is not null
            && timer.ReceivedAt == T0.AddHours(2) && hub.Snooze(timer.Id, NoticeClock.Snooze, T0.AddHours(2).AddMinutes(30)));
    }

    private static void Pending(Action<string, bool> check)
    {
        var hub = new NoticeHub { MaxCount = 3 };
        var later = hub.Receive(Cli("x", "e", timing: new NoticeTiming { Kind = NoticeTimeKind.Event, StartsAt = T0.AddDays(2), RemindAt = T0.AddDays(2), Native = true }), T0).Notice!;
        for (int i = 0; i < 5; i++) hub.Receive(Cli("x", "n" + i), T0.AddMinutes(i + 1));
        bool keptUnderMax = hub.Notices.Count == 3 && hub.Find(later.Id) == later;
        hub.ClearDone(T0.AddHours(1));
        bool keptClearDone = hub.Notices.SequenceEqual([later]);

        hub.MaxCount = 10;
        var asked = hub.Receive(Cli("agent", "a1", "批准运行命令？") with { Awaited = true }, T0.AddHours(1)).Notice!;
        var plain = hub.Receive(Cli("make", "m1", "构建完成"), T0.AddHours(1)).Notice!;
        var other = hub.Receive(Cli("make", "m2", "测试通过"), T0.AddHours(1)).Notice!;
        int saves = 0;
        hub.Persist += _ => saves++;
        var gone = hub.Notices.Where(n => !NoticeHub.KeptByClearing(n, T0.AddHours(1))).Select(n => n.Id).ToList();
        int deleted = hub.Delete([.. gone, "no-such-id"]);
        int noop = hub.Delete(["no-such-id"]);
        hub.Clear();
        check("Pending: future reminders and awaited notices survive MaxCount/ClearDone/KeptByClearing; batch Delete saves once; Clear empties index",
            keptUnderMax && keptClearDone && gone.Count == 2 && deleted == 2 && noop == 0 && saves == 2
            && hub.Notices.Count == 0 && hub.Find(later.Id) is null && hub.Find(asked.Id) is null && hub.Find(plain.Id) is null && hub.Find(other.Id) is null);
    }

    private static void LoadingAndRemovals(Action<string, bool> check)
    {
        var liveHub = new NoticeHub();
        var fresh = liveHub.Receive(Cli("a", "1", "新的"), T0.AddMinutes(5)).Notice!;
        var savedOld = new Notice { AppKey = "cli:a", AppName = "a", Title = "旧的", ReceivedAt = T0, UpdatedAt = T0 };
        var savedCopy = fresh.Copy(); savedCopy.Title = "磁盘上的旧版本";
        liveHub.Load([savedOld, savedCopy], [new NoticeKnownApp { Key = "cli:old", Name = "old", LastSeen = T0 }], T0.AddMinutes(6));
        check("Loading: late-loaded history merges behind live notices and preserves KnownApps",
            liveHub.Notices.Count == 2 && liveHub.Notices[0] == fresh && fresh.Title == "新的"
            && liveHub.Find(savedOld.Id) == savedOld && liveHub.KnownApps.Any(app => app.Key == "cli:old"));

        var earlier = new NoticeHub();
        var kept = earlier.Receive(new NoticeInput { Origin = NoticeOrigin.Windows, AppKey = "windows:Mail", AppName = "Mail", InstanceKey = "m1", Title = "旧邮件" }, T0).Notice!;
        var other = earlier.Receive(new NoticeInput { Origin = NoticeOrigin.Windows, AppKey = "windows:Mail", AppName = "Mail", InstanceKey = "m2", Title = "另一封" }, T0).Notice!;
        var saved = earlier.Notices.Select(n => n.Copy()).ToList();

        var hub = new NoticeHub { TrackRemovals = true };
        hub.Load([kept.Copy()], [], T0.AddMinutes(1));
        hub.Delete(kept.Id);
        hub.Load(saved.Select(n => n.Copy()), [], T0.AddMinutes(2));

        var cleared = new NoticeHub { TrackRemovals = true };
        cleared.Receive(new NoticeInput { Origin = NoticeOrigin.Windows, AppKey = "windows:Chat", AppName = "Chat", InstanceKey = "c1", Title = "清空前" }, T0.AddMinutes(5));
        cleared.Clear(T0.AddMinutes(10));
        var after = cleared.Receive(new NoticeInput { Origin = NoticeOrigin.Windows, AppKey = "windows:Chat", AppName = "Chat", InstanceKey = "c2", Title = "清空后" }, T0.AddMinutes(11)).Notice!;
        cleared.Load(saved.Select(n => n.Copy()), [], T0.AddMinutes(12));

        var timer = earlier.Receive(Watch("w", "keep"), T0).Notice!;
        var done = new NoticeHub { TrackRemovals = true };
        done.ClearDone(T0.AddHours(1));
        done.Load(earlier.Notices.Select(n => n.Copy()), [], T0.AddHours(1).AddMinutes(1));

        var read = new NoticeHub { TrackRemovals = true };
        read.Clear(T0.AddHours(2));
        read.TrackRemovals = false;
        read.Load(saved.Select(n => n.Copy()), [], T0.AddHours(2).AddMinutes(1));

        check("Removals: TrackRemovals prevents deleted/cleared notices from resurfacing on load (keeping running timers) until disabled",
            hub.Find(kept.Id) is null && hub.Find(other.Id) is not null
            && cleared.Notices.SequenceEqual([after])
            && done.Notices is [{ Id: var keptId }] && keptId == timer.Id
            && read.Notices.Count == 2);
    }

    private static void HistoryFile(string root, Action<string, bool> check)
    {
        var folder = Path.Combine(root, "notice-history-" + Guid.NewGuid().ToString("N"));
        var history = new NoticeHistory(folder, new NoticeHistory.PlainProtector());
        bool newEmpty = history.Load(out _, out _) == NoticeHistoryState.Empty;
        Directory.CreateDirectory(folder);
        var planted = Path.Combine(folder, "notices.dat.tmp");
        File.WriteAllText(planted, "someone else's");
        var notice = new Notice { AppKey = "cli:a", Title = "x", ReceivedAt = T0, UpdatedAt = T0 };
        bool saved = history.Save([notice], []);
        bool safeTemp = File.ReadAllText(planted) == "someone else's" && !Directory.EnumerateFiles(folder, ".notices.*.tmp").Any();
        bool skipped = !history.Save([notice], [], wanted: () => false);
        NoticeHistoryState lockedState;
        using (new FileStream(history.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            lockedState = history.Load(out _, out _);
        bool unlockedRead = history.Load(out var back, out _) == NoticeHistoryState.Loaded && back.Single().Id == notice.Id;
        File.WriteAllText(Path.Combine(folder, ".notices.0123.tmp"), "left by a crash");
        history.Delete();
        bool cleaned = !File.Exists(history.FilePath) && !Directory.EnumerateFiles(folder, ".notices.*.tmp").Any();
        check("HistoryFile: atomic temp safety, locked Unavailable recovery, and crash-temp cleanup on delete",
            newEmpty && saved && safeTemp && skipped && lockedState == NoticeHistoryState.Unavailable && unlockedRead && cleaned);

        using (var big = new FileStream(history.FilePath, FileMode.Create)) big.SetLength(NoticeHistory.MaxFileSize + 1);
        bool oversize = history.Load(out _, out _) == NoticeHistoryState.Unreadable;
        File.Delete(history.FilePath);
        var letter = "ZYXWVUTSRQPONMLKJIHGFED".FirstOrDefault(d => !Directory.Exists(d + @":\"));
        bool missingDrive = letter == default || (new NoticeHistory(letter + @":\notices", new NoticeHistory.PlainProtector()).Load(out _, out _) == NoticeHistoryState.Unavailable && !NoticeHistory.Reachable(letter + @":\notices"));
        check("HistoryFile: rejects oversized files and treats missing drives as Unavailable", oversize && missingDrive);
    }

    private static void HistoryLinks(string root, Action<string, bool> check)
    {
        var folder = Path.Combine(root, "notice-history-links-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var history = new NoticeHistory(folder, new NoticeHistory.PlainProtector());
        check("HistoryLinks: missing UNC share is Unavailable rather than Empty",
            history.Load(out _, out _) == NoticeHistoryState.Empty
            && new NoticeHistory(@"\\brimdeck-no-such-host.invalid\share\notices", new NoticeHistory.PlainProtector()).Load(out _, out _) == NoticeHistoryState.Unavailable);

        var elsewhere = Path.Combine(root, "audit2-elsewhere-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(elsewhere);
        var target = new NoticeHistory(elsewhere, new NoticeHistory.PlainProtector());
        target.Save([new Notice { AppKey = "cli:a", Title = "别人的", ReceivedAt = T0, UpdatedAt = T0 }], []);
        if (Try(() => File.CreateSymbolicLink(history.FilePath, target.FilePath)))
        {
            bool refused = history.Load(out var none, out _) == NoticeHistoryState.Refused && none.Count == 0;
            history.Delete();
            check("HistoryLinks: symlinked notices file is refused and Delete unlinks without touching target",
                refused && !File.Exists(history.FilePath) && !NoticeHistory.Linked(history.FilePath) && File.Exists(target.FilePath));
        }
        var linkedFolder = Path.Combine(root, "audit2-linked-" + Guid.NewGuid().ToString("N"));
        if (Try(() => Directory.CreateSymbolicLink(linkedFolder, elsewhere)))
        {
            var through = new NoticeHistory(linkedFolder, new NoticeHistory.PlainProtector());
            check("HistoryLinks: symlinked folder refuses Load, Save, and Delete without touching target",
                NoticeHistory.Linked(linkedFolder) && through.Load(out _, out _) == NoticeHistoryState.Refused
                && !through.Save([new Notice { AppKey = "cli:a", Title = "x" }], []) && Act(through.Delete)
                && target.Load(out var still, out _) == NoticeHistoryState.Loaded && still.Single().Title == "别人的");
            Directory.Delete(linkedFolder);
        }
        Directory.Delete(folder, true); Directory.Delete(elsewhere, true);
    }

    private static bool Try(Action action)
    {
        try { action(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool Act(Action action) { action(); return true; }

    private static void Folder(string root, Action<string, bool> check)
    {
        const int GenericAll = 0x10000000, GenericWrite = 0x40000000, WriteData = 0x2, Delete = 0x10000;
        check("Folder: maps generic write rights and restricts OwnName to BrimDeck files only",
            (NoticeHistory.SpecificRights(GenericWrite) & WriteData) != 0 && (NoticeHistory.SpecificRights(GenericAll) & Delete) != 0
            && NoticeHistory.OwnName("notices.dat", false) && NoticeHistory.OwnName(".notices.0123abcd.tmp", false)
            && NoticeHistory.OwnName("0123456789ABCDEF01234567.png", true) && NoticeHistory.OwnName(".icon.abc.tmp", true)
            && !NoticeHistory.OwnName("report.docx", false) && !NoticeHistory.OwnName("notices.dat", true)
            && !NoticeHistory.OwnName("0123456789ABCDEF0123456Z.png", true));

        var plain = Path.Combine(root, "r3-plain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(plain);
        var junction = Path.Combine(root, "r3-junction-" + Guid.NewGuid().ToString("N"));
        bool isJunction = !MakeJunction(junction, plain) || NoticeHistory.Linked(junction);
        if (Directory.Exists(junction)) Directory.Delete(junction);
        check("Folder: distinguishes plain directories from junctions", !NoticeHistory.Linked(plain) && isJunction);
        Directory.Delete(plain, true);
    }

    private static bool MakeJunction(string link, string target)
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            process.WaitForExit(10_000);
            return process.HasExited && process.ExitCode == 0 && Directory.Exists(link);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    private static void Plan(Action<string, bool> check)
    {
        string a = @"C:\A", b = @"C:\B";
        check("Plan: chooses safe delete/save/move steps across toggle and folder-change states",
            NoticeHistoryPlan.For(a, a, true, false, true).SequenceEqual([NoticeHistoryStep.DeleteOld])
            && NoticeHistoryPlan.For(a, a, false, true, true).SequenceEqual([NoticeHistoryStep.Save])
            && NoticeHistoryPlan.For(a, b, true, true, true).SequenceEqual([NoticeHistoryStep.Load, NoticeHistoryStep.Save, NoticeHistoryStep.DeleteOld])
            && NoticeHistoryPlan.For(a, b, true, true, false).SequenceEqual([NoticeHistoryStep.MoveOld, NoticeHistoryStep.Load])
            && NoticeHistoryPlan.For(a, b, true, true, null).SequenceEqual([NoticeHistoryStep.Load])
            && !NoticeHistoryPlan.For(a, b, false, false, true).Contains(NoticeHistoryStep.Save)
            && NoticeHistoryPlan.For(@"c:\a\", a, true, true, true).Count == 0);
    }
}
