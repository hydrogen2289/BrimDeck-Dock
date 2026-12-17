using BrimDeck.Core.Notices;

// Regression dcfcf338: one notification Windows cannot describe (NotImplementedException/COMException) must not fail
// the whole Windows notice source or block subsequent notifications.
internal static class NoticeRobustTests
{
    private const string App = "Vendor.Chat";

    internal static void Run(Action<string, bool> check)
    {
        BadToastInBaseline(check);
        BadToastArrivesLive(check);
        BadToastNamedByTheLogAfterBaseline(check);
        SnapshotBuilderLeavesOnlyTheBadOneOut(check);
    }

    private static void BadToastInBaseline(Action<string, bool> check)
    {
        var (loop, run, host) = Started(10, 11, 12);
        host.Bad.Add(11);
        bool baselineApplied = Finished(loop, run, host, out var baselineError);
        host.Listed[20] = Input(20);
        Log(loop, run, 20);
        loop.Step(run, host, default);
        int failures = 0;
        for (int round = 0; round < 3; round++)
        {
            host.Now += TimeSpan.FromMinutes(2);
            loop.Refresh(WindowsNoticeBaseline.None, host.Now);
            if (!Finished(loop, run, host, out var error) || error is not null) failures++;
        }
        host.Listed.Remove(11);
        host.Now += TimeSpan.FromMinutes(2);
        loop.Refresh(WindowsNoticeBaseline.None, host.Now);
        bool afterLeaving = Finished(loop, run, host, out var leavingError);
        check("Notice robust: unreadable baseline toast does not fail baseline, later notices, refreshes, or its own removal",
            baselineApplied && baselineError is null && failures == 0 && host.ReadCount(11) == 1
            && Keys(host.Arrived).SequenceEqual([Key(20)]) && host.Missed.Count == 0 && host.Removed.Count == 0
            && afterLeaving && leavingError is null);
    }

    private static void BadToastArrivesLive(Action<string, bool> check)
    {
        var (loop, run, host) = Settled(10, 12);
        host.Bad.Add(21);
        host.Listed[21] = Input(21);
        host.Listed[22] = Input(22);
        Log(loop, run, 21);
        loop.Step(run, host, default);
        bool badQuiet = host.Arrived.Count == 0 && host.Lookups == 1;
        Log(loop, run, 22);
        loop.Step(run, host, default);
        int failures = 0;
        for (int round = 0; round < 3; round++)
        {
            host.Now += TimeSpan.FromMinutes(2);
            if (!Finished(loop, run, host, out var error) || error is not null) failures++;
        }
        check("Notice robust: unreadable live toast stays quiet while neighboring notices and subsequent full reads succeed",
            badQuiet && failures == 0 && host.ListReads >= 2
            && Keys(host.Arrived).SequenceEqual([Key(22)]) && host.Missed.Count == 0);
    }

    private static void BadToastNamedByTheLogAfterBaseline(Action<string, bool> check)
    {
        var (loop, run, host) = Started(10, 11);
        host.Bad.Add(11);
        bool baseline = Finished(loop, run, host, out var baselineError);
        Log(loop, run, 11);
        loop.Step(run, host, default);
        host.Listed[30] = Input(30);
        Log(loop, run, 30);
        loop.Step(run, host, default);
        int failures = 0;
        for (int round = 0; round < 3; round++)
        {
            host.Now += TimeSpan.FromMinutes(2);
            if (!Finished(loop, run, host, out var error) || error is not null) failures++;
        }
        check("Notice robust: log naming an unreadable baseline toast stays quiet and does not block later notices",
            baseline && baselineError is null && failures == 0
            && Keys(host.Arrived).SequenceEqual([Key(30)]) && host.Missed.Count == 0);
    }

    private static void SnapshotBuilderLeavesOnlyTheBadOneOut(Action<string, bool> check)
    {
        var list = new List<(uint Id, string Kind)> { (1, "ok"), (2, "notimpl"), (3, "com"), (4, "id"), (5, "ok"), (1, "ok") };
        var snapshot = WindowsNoticeSnapshot.Build(list,
            item => item.Kind == "id" ? throw new System.Runtime.InteropServices.COMException("gone", unchecked((int)0x80004005)) : item.Id,
            (item, id) => item.Kind switch
            {
                "notimpl" => throw new NotImplementedException(),
                "com" => throw new System.Runtime.InteropServices.COMException("no", unchecked((int)0x80004005)),
                _ => Input(id)
            },
            new HashSet<uint> { 5 }, default);
        bool cancelled = false, timedOut = false;
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try { WindowsNoticeSnapshot.Build(list, item => item.Id, (_, id) => Input(id), new HashSet<uint>(), stop.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        try { WindowsNoticeSnapshot.Build(list, item => item.Id, (_, _) => throw new TimeoutException("hung"), new HashSet<uint>(), default); }
        catch (TimeoutException) { timedOut = true; }
        check("Notice robust: WindowsNoticeSnapshot skips per-item COM/NotImplemented errors while propagating cancellation and timeouts",
            snapshot.NotificationIds.SequenceEqual([1u, 2u, 3u, 5u])
            && snapshot.Inputs[1u] is not null && snapshot.Inputs[2u] is null && snapshot.Inputs[3u] is null && !snapshot.Inputs.ContainsKey(5u)
            && cancelled && timedOut);
    }

    private static bool Finished(WindowsNoticeLoop loop, WindowsNoticeRun run, FakeHost host, out Exception? error)
    {
        error = null;
        try
        {
            loop.Step(run, host, default);
            if (!host.Pending) return false;
            host.Finish();
            return loop.Step(run, host, default);
        }
        catch (Exception ex) { error = ex; return false; }
    }

    private static (WindowsNoticeLoop Loop, WindowsNoticeRun Run, FakeHost Host) Started(params uint[] listed)
    {
        var host = new FakeHost();
        foreach (var id in listed) host.Listed[id] = Input(id);
        var loop = new WindowsNoticeLoop(host.Now);
        var run = new WindowsNoticeRun();
        loop.Begin(run, host.Now);
        loop.Step(run, host, default);
        return (loop, run, host);
    }

    private static (WindowsNoticeLoop Loop, WindowsNoticeRun Run, FakeHost Host) Settled(params uint[] listed)
    {
        var (loop, run, host) = Started(listed);
        host.Finish();
        loop.Step(run, host, default);
        return (loop, run, host);
    }

    private static void Log(WindowsNoticeLoop loop, WindowsNoticeRun run, uint id)
    {
        WindowsNoticeLoop.Arrive(run, WindowsNoticeTriggers.Parse(3052, null, App, id));
        loop.Fired(run);
    }

    private static NoticeInput Input(uint id) => new()
    {
        Origin = NoticeOrigin.Windows, AppKey = "windows:" + App, AppName = App, AppId = App,
        InstanceKey = $"windows:{App}:{id}", Title = "sender " + id, Body = "body", CreatedAt = DateTimeOffset.UnixEpoch.AddSeconds(id)
    };

    private static IEnumerable<string> Keys(IEnumerable<NoticeInput> inputs) => inputs.Select(input => input.InstanceKey);
    private static string Key(uint id) => Input(id).InstanceKey;

    private sealed class FakeHost : IWindowsNoticeHost
    {
        public readonly SortedDictionary<uint, NoticeInput> Listed = [];
        public readonly HashSet<uint> Bad = [];
        private readonly Dictionary<uint, int> _reads = [];
        private readonly List<(TaskCompletionSource<WindowsNoticeReadSnapshot> Read, IReadOnlySet<uint> Known)> _pending = [];
        public bool Listening, LogOpen;
        public int Lookups, ListReads;
        public readonly List<NoticeInput> Arrived = [], Missed = [];
        public readonly List<string> Removed = [];

        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddSeconds(1_000_000);
        public DateTimeOffset LastInteraction => DateTimeOffset.MinValue;
        bool IWindowsNoticeHost.LogOpen => LogOpen;
        public bool Pending => _pending.Count > 0;
        public int ReadCount(uint id) => _reads.GetValueOrDefault(id);

        WindowsNoticeAccess IWindowsNoticeHost.Access() => WindowsNoticeAccess.Allowed;
        public void OpenListener() => Listening = true;
        public void CloseListener() => Listening = false;

        public WindowsNoticeNotificationRead ReadOne(uint id)
        {
            Lookups++;
            if (!Listed.TryGetValue(id, out var input)) return WindowsNoticeNotificationRead.Missing;
            return Bad.Contains(id) ? new(true, null, null) : new(true, input.AppId, input);
        }

        public bool Probe(IEnumerable<uint> ids) => ids.Any(Listed.ContainsKey);

        public Task<WindowsNoticeReadSnapshot> ReadAll(IReadOnlyDictionary<uint, WindowsNoticeVersion> known, bool baseline, CancellationToken token)
        {
            ListReads++;
            var read = new TaskCompletionSource<WindowsNoticeReadSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Add((read, known.Keys.ToHashSet()));
            return read.Task;
        }

        public void Finish()
        {
            var (read, known) = _pending[^1];
            _pending.RemoveAt(_pending.Count - 1);
            var notifications = Listed.Keys.ToList();
            try
            {
                NoticeInput? Read(uint id, uint _)
                {
                    _reads[id] = _reads.GetValueOrDefault(id) + 1;
                    if (Bad.Contains(id)) throw new NotImplementedException("Not implemented (0x80004001)");
                    return Listed[id];
                }
                read.SetResult(WindowsNoticeSnapshot.Build(notifications, id => id, Read, known, default));
            }
            catch (Exception ex) { read.SetException(ex); }
        }

        public bool LogEnabled() => true;
        public bool OpenLog() { LogOpen = true; return true; }
        public void CloseLog() => LogOpen = false;
        public void Wake() { }
        public void Report(WindowsNoticeLoopState state) { }
        public void Publish(WindowsNoticeList.Changes changes) { Arrived.AddRange(changes.Arrived); Missed.AddRange(changes.Missed); Removed.AddRange(changes.Removed); }
        public void Synced(int covers) { }
    }
}
