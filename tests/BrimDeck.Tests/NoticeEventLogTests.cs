using BrimDeck.Core.Notices;

// The push notification log as the Windows source's trigger: filtering, XML query safety, batching, targeted lookup,
// list observations, WindowsNoticeLoop state machine, database probe, coalescing, and retry backoff.
internal static partial class NoticeEventLogTests
{
    private const string App = "Vendor.Chat";

    internal static void Run(Action<string, bool> check)
    {
        DeliveryRaces(check);
        NoticeWindowsIntakeTests.Run(check);
        TriggerAndParsing(check);
        BatchingAndReading(check);
        ListObservations(check);
        DataUpdates(check);
        LoopLifecycle(check);
        DatabaseProbe(check);
        IndexUnavailable(check);
        LoopFailures(check);
        CompletionAndCoalescing(check);
        ChoiceAndPace(check);
    }

    private static void DataUpdates(Action<string, bool> check)
    {
        var list = new WindowsNoticeList(TimeSpan.FromSeconds(15));
        list.Compare([], _ => null);
        var first = Input(42) with { WindowsVersion = new(100, 0) };
        var update = first with { Body = "updated", WindowsVersion = new(100, 1) };
        var old = list.BeginRead();
        list.Observe(42, first);
        var updates = new Dictionary<uint, NoticeInput?> { [42] = update };
        var stale = list.Compare([42], _ => null, old, updates);
        check("A snapshot started before direct delivery cannot overwrite it", stale.Missed.Count == 0);
        var changed = list.Compare([42], _ => null, list.BeginRead(), updates);
        check("An in-place update refreshes the existing toast silently once",
            changed.Arrived.Count == 0 && changed.Missed is [{ Redelivery: true, Missed: true, Body: "updated" }]
            && list.Compare([42], _ => null, list.BeginRead(), updates).Missed.Count == 0);
        var reused = first with { InstanceKey = "windows:other:42:200", Title = "other", WindowsVersion = new(200, 0) };
        updates[42] = reused;
        var replaced = list.Compare([42], _ => null, list.BeginRead(), updates);
        check("Reusing an id with a new arrival time delivers a new instance",
            replaced.Arrived.Single().InstanceKey == reused.InstanceKey && replaced.Removed.Single() == first.InstanceKey);
        check("A revised notification can still be withdrawn", list.Compare([], _ => null).Removed.Single() == reused.InstanceKey);
    }

    private static void TriggerAndParsing(Action<string, bool> check)
    {
        const string sid = "S-1-5-21-2134607150-862690008-3709084658-1001";
        var query = WindowsNoticeTriggers.Query(sid);
        var loose = WindowsNoticeTriggers.Query("S-1-5-21' or '1'='1");
        check("Event log filter & query: matches toast/clear events, scopes valid SID, and refuses XPath injection",
            WindowsNoticeTriggers.Relevant(3052, null) && WindowsNoticeTriggers.Relevant(3055, null) && WindowsNoticeTriggers.Relevant(3053, "Toast")
            && !WindowsNoticeTriggers.Relevant(3053, "tile") && !WindowsNoticeTriggers.Relevant(3049, null)
            && query.Contains("EventID=3052") && query.Contains("EventID=3055") && query.Contains($"Security[@UserID='{sid}']") && query.Contains("Data[@Name='NotificationType']='toast'")
            && !loose.Contains("UserID") && !loose.Contains("'1'='1") && !WindowsNoticeTriggers.Query(null).Contains("UserID"));

        check("Event log parsing: handles uint/Int32/unsigned-overflow/string ids, ignores tiles, and routes missing/zero/clear to reconcile",
            WindowsNoticeTriggers.Parse(3052, null, App, 42u) is { Kind: WindowsNoticeLogEventKind.Notification, NotificationId: 42, AppUserModelId: App }
            && WindowsNoticeTriggers.Parse(3052, null, App, (object)23617).NotificationId == 23617
            && WindowsNoticeTriggers.Parse(3052, null, App, (object)unchecked((int)3_000_000_000u)).NotificationId == 3_000_000_000u
            && WindowsNoticeTriggers.Parse(3053, "Toast", App, "43").NotificationId == 43
            && WindowsNoticeTriggers.Parse(3053, "tile", App, 44u).Kind == WindowsNoticeLogEventKind.Ignored
            && WindowsNoticeTriggers.Parse(3052, null, App, "not-an-id") is { Kind: WindowsNoticeLogEventKind.Reconcile, ImmediateReconcile: true }
            && WindowsNoticeTriggers.Parse(3052, null, App, 0).ImmediateReconcile
            && WindowsNoticeTriggers.Parse(3052, null, null, 42u).ImmediateReconcile
            && WindowsNoticeTriggers.Parse(3055, null, null, null) is { Kind: WindowsNoticeLogEventKind.Reconcile, ImmediateReconcile: false });
    }

    private static void BatchingAndReading(Action<string, bool> check)
    {
        var burst = new WindowsNoticeLogBatch();
        foreach (uint id in new uint[] { 103, 101, 101, 102 }) burst.Add(WindowsNoticeTriggers.Parse(3052, null, App, id));
        var order = new List<uint>();
        while (burst.TryNext(out uint next, out _)) { order.Add(next); burst.CompleteIds(next); }

        var conflict = new WindowsNoticeLogBatch();
        var entry = WindowsNoticeTriggers.Parse(3052, null, App, 52u);
        conflict.Add(entry); conflict.Add(WindowsNoticeTriggers.Parse(3052, null, "Different.App", 52u));

        var full = new WindowsNoticeLogBatch();
        for (uint id = 1; id <= WindowsNoticeLogBatch.MaximumIds + 10; id++) full.Add(WindowsNoticeTriggers.Parse(3052, null, App, id));

        var clears = new WindowsNoticeLogBatch();
        for (int i = 0; i < 10; i++) clears.Add(WindowsNoticeLogEvent.Reconcile);
        var clearSnap = clears.Snapshot();
        clears.Add(WindowsNoticeLogEvent.Reconcile);
        clears.CompleteReconcile(clearSnap.ReconcileVersion);

        var failed = new WindowsNoticeLogBatch();
        failed.RequestReconcile(immediate: true);
        check("Event log batching: deduplicates oldest-first, reconciles conflicts/overflows, throttles clears, and preserves pending clears",
            order.SequenceEqual([101u, 102u, 103u]) && conflict.Snapshot() is { Ids: 0, ImmediateReconcile: true }
            && full.Snapshot() is { Ids: WindowsNoticeLogBatch.MaximumIds, ImmediateReconcile: true }
            && !WindowsNoticeLogBatch.ReconcileDue(clearSnap, At(29), At(0), WindowsNoticeLoop.ReconcileInterval)
            && WindowsNoticeLogBatch.ReconcileDue(clearSnap, At(30), At(0), WindowsNoticeLoop.ReconcileInterval)
            && clears.Snapshot().Reconcile
            && !WindowsNoticeLogBatch.ReconcileDue(failed.Snapshot(), At(0), At(0), WindowsNoticeLoop.ReconcileInterval)
            && WindowsNoticeLogBatch.ReconcileDue(failed.Snapshot(), At(1), At(0), WindowsNoticeLoop.ReconcileInterval));

        int lookups = 0;
        WindowsNoticeNotificationRead Found(uint id) { lookups++; return new(true, App, Input(id)); }
        var direct = WindowsNoticeLogReader.Read(52, App, known: false, Found);
        var dup = WindowsNoticeLogReader.Read(52, App, known: true, Found);
        var missing = WindowsNoticeLogReader.Read(52, App, false, _ => WindowsNoticeNotificationRead.Missing);
        var err = WindowsNoticeLogReader.Read(52, App, false, _ => throw new InvalidOperationException("fail"));
        var mismatch = WindowsNoticeLogReader.Read(52, App, false, id => new(true, "Another.App", Input(id, "Another.App")));
        bool timedOut = false;
        try { WindowsNoticeLogReader.Read(52, App, false, _ => throw new TimeoutException("hung")); } catch (TimeoutException) { timedOut = true; }
        check("Event log reading: delivers single hit once, routes missing/error/mismatch to reconcile, and propagates TimeoutException",
            lookups == 1 && direct is { Observed: true, Reconcile: false } && !dup.Observed && !dup.Reconcile
            && missing is { Observed: false, Reconcile: true, ImmediateReconcile: false }
            && err is { Observed: false, ImmediateReconcile: true } && mismatch is { Observed: false, ImmediateReconcile: true } && timedOut);
    }

    private static void ListObservations(Action<string, bool> check)
    {
        var start = new WindowsNoticeList(TimeSpan.FromSeconds(15));
        long started = start.BeginRead();
        var live = start.Observe(50, Input(50));
        var staleBaseline = start.Compare([10u], id => Input(id), started);

        var resumed = new WindowsNoticeList(TimeSpan.FromSeconds(15));
        resumed.Compare([1u], id => Input(id));
        resumed.ExpectBaseline(WindowsNoticeBaseline.Resume);
        var beforeRead = resumed.Observe(2, Input(2));
        long resumeRead = resumed.BeginRead();
        var afterStart = resumed.Observe(3, Input(3));
        var resumeSync = resumed.Compare([1u, 2u, 3u, 4u], id => Input(id), resumeRead);
        check("List observations: startup/resume baselines separate live vs missed arrivals without replaying",
            live.Arrived.Count == 1 && staleBaseline is { Arrived.Count: 0, Missed.Count: 0, Removed.Count: 0 } && start.Contains(10) && start.Contains(50)
            && beforeRead is { Missed.Count: 1, Arrived.Count: 0 } && afterStart is { Arrived.Count: 1, Missed.Count: 0 }
            && resumeSync.Missed.Select(i => i.InstanceKey).SequenceEqual([Input(4).InstanceKey]));

        var replacedDuringRead = new WindowsNoticeList(TimeSpan.FromSeconds(15));
        var oldBeforeRead = Input(55, title: "chat"); var arrivedDuringRead = Input(56, title: "chat");
        replacedDuringRead.Compare([55u], _ => oldBeforeRead);
        long emptyReadStarted = replacedDuringRead.BeginRead();
        replacedDuringRead.Observe(56, arrivedDuringRead);
        var staleEmpty = replacedDuringRead.Compare([], _ => null, emptyReadStarted);
        bool keptNew = replacedDuringRead.Contains(56);
        var nextEmpty = replacedDuringRead.Compare([], _ => null);

        var chain = new WindowsNoticeList(TimeSpan.FromSeconds(15));
        var hub = new NoticeHub();
        var a = Input(70, title: "chat"); var b = Input(71, title: "chat"); var c = Input(72, title: "chat");
        chain.Compare([70u], _ => a); hub.Receive(a, At(0));
        foreach (var (id, input) in new[] { (71u, b), (72u, c) })
            foreach (var arrived in chain.Observe(id, input).Arrived) hub.Receive(arrived, At(1));
        var final = chain.Compare([], _ => null);
        foreach (var arrived in final.Arrived) hub.Receive(arrived, At(2));
        foreach (var removed in final.Removed) hub.SourceRemoved(removed);
        var earlier = Input(80, title: "chat"); var later = Input(81, title: "chat");
        var noFuture = NoticeReplacements.Pair([earlier, later], [new(earlier.InstanceKey!, earlier.AppKey, earlier.Title), new(later.InstanceKey!, later.AppKey, later.Title)]);
        check("List observations: handles stale empty snapshot pairing, backward replacement chains, and never pairs forward",
            keptNew && staleEmpty.Arrived.SingleOrDefault()?.Replaces == oldBeforeRead.InstanceKey && nextEmpty.Removed.SequenceEqual([arrivedDuringRead.InstanceKey])
            && final.Arrived.Select(i => i.Replaces).SequenceEqual([a.InstanceKey, b.InstanceKey])
            && hub.Notices is [{ InstanceKey: var k, SourcePresent: false }] && k == c.InstanceKey
            && noFuture.Added[0].Replaces is null && noFuture.Added[1].Replaces == earlier.InstanceKey);
    }

    private static void LoopLifecycle(Action<string, bool> check)
    {
        var (loop, run, host) = Started(10, 11);
        host.Listed[50] = Input(50);
        Log(loop, run, 50);
        loop.Step(run, host, default);
        host.Finish([10u, 11u]);
        loop.Step(run, host, default);
        check("Loop startup: opens listener/log, delivers live log id during baseline, and absorbs baseline without extra reads",
            host.Listening && host.LogOpen && host.ListReads == 1 && !run.Reading
            && Keys(host.Arrived).SequenceEqual([Key(50)]) && host.Removed.Count == 0);

        var (sLoop, sRun, sHost) = Settled(10, 11);
        int reads = sHost.ListReads;
        foreach (uint id in new uint[] { 103, 101, 102 }) { sHost.Listed[id] = Input(id, title: "sender " + id); WindowsNoticeLoop.Arrive(sRun, WindowsNoticeTriggers.Parse(3052, null, App, id)); }
        sLoop.Fired(sRun);
        for (int i = 0; i < 3; i++) sLoop.Step(sRun, sHost, default);
        var settledAt = sHost.Now;
        sHost.Listed.Remove(101);
        WindowsNoticeLoop.Arrive(sRun, WindowsNoticeLogEvent.Reconcile);
        sHost.Now = settledAt + WindowsNoticeLoop.ReconcileInterval - TimeSpan.FromSeconds(1);
        sLoop.Step(sRun, sHost, default);
        bool deferredClear = sHost.ListReads == reads;
        sHost.Now = settledAt + WindowsNoticeLoop.ReconcileInterval;
        sLoop.Step(sRun, sHost, default);
        sHost.Finish();
        sLoop.Step(sRun, sHost, default);
        sHost.Access = WindowsNoticeAccess.Denied;
        Log(sLoop, sRun, 105);
        sLoop.Step(sRun, sHost, default);
        check("Loop steady-state: delivers bursts oldest-first without list reads, throttles clear reconciliation, and stops on access revocation",
            Keys(sHost.Arrived).SequenceEqual([Key(101), Key(102), Key(103)]) && deferredClear
            && sHost.Removed.SequenceEqual([Key(101)]) && sHost.States.Last() == WindowsNoticeLoopState.Denied && !sHost.Listening);

        var (rLoop, rRun, rHost) = Settled(10);
        rLoop.Refresh(WindowsNoticeBaseline.Resume, rHost.Now);
        rHost.Listed[60] = Input(60); Log(rLoop, rRun, 60); rLoop.Step(rRun, rHost, default);
        rHost.Listed[61] = Input(61); Log(rLoop, rRun, 61); rLoop.Step(rRun, rHost, default);
        rHost.Listed[12] = Input(12); rHost.Finish([10u, 12u, 60u]); rLoop.Step(rRun, rHost, default);

        var (repLoop, repRun, repHost) = Settled();
        var hub = new NoticeHub();
        repHost.Listed[20] = Input(20, title: "same title"); Log(repLoop, repRun, 20); repLoop.Step(repRun, repHost, default); Pump(repHost, hub, At(0));
        repLoop.Refresh(WindowsNoticeBaseline.None, repHost.Now); repLoop.Step(repRun, repHost, default);
        repHost.Listed.Remove(20); repHost.Listed[21] = Input(21, title: "same title");
        WindowsNoticeLoop.Arrive(repRun, WindowsNoticeLogEvent.Reconcile); Log(repLoop, repRun, 21); repLoop.Step(repRun, repHost, default); Pump(repHost, hub, At(1));
        repHost.Finish([20u]); repLoop.Step(repRun, repHost, default); Pump(repHost, hub, At(2));
        repHost.Now += WindowsNoticeLoop.ReconcileInterval; repLoop.Step(repRun, repHost, default); repHost.Finish(); repLoop.Step(repRun, repHost, default); Pump(repHost, hub, At(3));
        check("Loop resume & replacement: separates sleep-missed vs live arrivals and merges replaced toast without re-showing",
            Keys(rHost.Missed).SequenceEqual([Key(60), Key(12)]) && Keys(rHost.Arrived).SequenceEqual([Key(61)])
            && hub.Notices is [{ InstanceKey: var rk }] && rk == Key(21) && repHost.Shown == 2);
    }

    private static void IndexUnavailable(Action<string, bool> check)
    {
        var (loop, run, host) = Started(1);
        host.Unavailable();
        loop.Step(run, host, default);
        check("An unavailable startup index keeps the log open without spinning",
            host.LogOpen && host.ListReads == 1 && loop.NextWait(run, host) > TimeSpan.Zero);
        host.Listed[2] = Input(2);
        Log(loop, run, 2);
        loop.Step(run, host, default);
        host.Now += WindowsNoticeLoop.EventSafetyInterval;
        loop.Step(run, host, default);
        host.Finish();
        loop.Step(run, host, default);
        check("Events still deliver while the index is unavailable and recovery absorbs older notifications",
            host.Lookups == 1 && Keys(host.Arrived).SequenceEqual([Key(2)]) && host.Removed.Count == 0);
        host.Now += WindowsNoticeLoop.EventSafetyInterval;
        loop.Step(run, host, default);
        host.Unavailable();
        loop.Step(run, host, default);
        check("A lost index is not a clear", host.Removed.Count == 0 && loop.List.Contains(2));
    }

    private static void DatabaseProbe(Action<string, bool> check)
    {
        var (probe, burst, db) = Settled(20, 21);
        int priorLookups = db.Lookups;
        db.Candidates = [];
        for (int i = 0; i < 13; i++)
        {
            WindowsNoticeLoop.DatabaseChanged(burst);
            probe.Step(burst, db, default);
        }
        check("Database maintenance without new ids never asks the notification listener", db.Lookups == priorLookups);
        db.Candidates = [22];
        db.Listed[22] = Input(22);
        WindowsNoticeLoop.DatabaseChanged(burst);
        probe.Step(burst, db, default);
        check("The next probe sees a newly committed notification immediately and only looks it up once",
            db.Lookups == priorLookups + 1 && Keys(db.Arrived).SequenceEqual([Key(22)]));
        db.Candidates = null;
        db.Listed[23] = Input(23);
        WindowsNoticeLoop.DatabaseChanged(burst);
        probe.Step(burst, db, default);
        check("An unavailable notification database preserves the original listener probe",
            Keys(db.Arrived).SequenceEqual([Key(22), Key(23)]));

        var (loop, run, host) = Settled(10, 11);
        int reads = host.ListReads, lookups = host.Lookups;
        host.Listed[12] = Input(12);
        bool wake = WindowsNoticeLoop.DatabaseChanged(run) && !WindowsNoticeLoop.DatabaseChanged(run);
        loop.Step(run, host, default);
        Log(loop, run, 12);
        loop.Step(run, host, default);
        host.Listed[14] = Input(14);
        WindowsNoticeLoop.DatabaseChanged(run);
        loop.Step(run, host, default);
        bool skippedToLog = host.Arrived.Count == 1;
        Log(loop, run, 14);
        loop.Step(run, host, default);
        loop.SetQuiet(true, host.Now);
        host.Listed[15] = Input(15);
        int quietLookups = host.Lookups;
        WindowsNoticeLoop.DatabaseChanged(run);
        loop.Step(run, host, default);
        var (fresh, freshRun, freshHost) = Started(10);
        WindowsNoticeLoop.DatabaseChanged(freshRun);
        freshHost.Listed[11] = Input(11);
        fresh.Step(freshRun, freshHost, default);
        check("Database probe: delivers next id immediately without list read, dedups log, leaves gaps to log, and skips quiet/pre-baseline",
            wake && host.ListReads == reads && host.Lookups >= lookups + 1 && skippedToLog
            && Keys(host.Arrived).SequenceEqual([Key(12), Key(14)]) && host.Lookups == quietLookups && freshHost.Lookups == 0);
    }

    private static void LoopFailures(Action<string, bool> check)
    {
        var (loop, run, host) = Settled(10);
        loop.Refresh(WindowsNoticeBaseline.None, host.Now);
        loop.Step(run, host, default);
        int opens = host.LogOpens, reads = host.ListReads;
        loop.LogBroke(run);
        loop.Step(run, host, default);
        bool resubscribed = host.LogOpens == opens + 1 && host.LogOpen;
        host.Finish(); loop.Step(run, host, default);
        bool followRead = host.ListReads == reads + 1 && run.Reading;
        host.Finish(); loop.Step(run, host, default);

        host.Listed[70] = Input(70);
        host.Lookup = _ => throw new TimeoutException("hung");
        Log(loop, run, 70);
        bool lookupFailed = false;
        try { loop.Step(run, host, default); } catch (TimeoutException) { lookupFailed = true; loop.Failed(run, host); }
        host.Lookup = null;
        int listeners = host.ListenerOpens;
        loop.Step(run, host, default); host.Finish(); loop.Step(run, host, default);

        loop.Refresh(WindowsNoticeBaseline.None, host.Now); loop.Step(run, host, default);
        reads = host.ListReads;
        loop.Refresh(WindowsNoticeBaseline.None, host.Now); loop.Step(run, host, default);
        host.Fail(new InvalidOperationException("stale"));
        bool staleDropped = true;
        try { loop.Step(run, host, default); } catch (InvalidOperationException) { staleDropped = false; }
        host.Finish(); loop.Step(run, host, default);
        loop.Refresh(WindowsNoticeBaseline.None, host.Now); loop.Step(run, host, default);
        host.Fail(new InvalidOperationException("current"));
        bool currentThrew = false;
        try { loop.Step(run, host, default); } catch (InvalidOperationException) { currentThrew = true; }
        check("Loop failures: resubscribes broken log, resets listener on lookup timeout, drops stale read errors, and throws current read errors",
            resubscribed && followRead && lookupFailed && host.ListenerOpens == listeners + 1 && Keys(host.Arrived).Last() == Key(70)
            && staleDropped && currentThrew);
    }

    private static void CompletionAndCoalescing(Action<string, bool> check)
    {
        var gate = new object();
        var list = new WindowsNoticeList(TimeSpan.FromSeconds(15));
        list.Compare([1u], _ => Input(1));
        int generation = 0;
        var snapshot = new WindowsNoticeReadSnapshot([1u, 2u], new Dictionary<uint, NoticeInput?> { [2u] = Input(2) });
        var completion = new WindowsNoticeReadCompletion<WindowsNoticeReadSnapshot>(snapshot, new(list.BeginRead(), 0, 0, 0), null);
        lock (gate) { generation++; list.ExpectBaseline(WindowsNoticeBaseline.Resume); }
        bool staleApplied = completion.TryApply(gate, () => generation == 0,
            value => list.Compare(value.NotificationIds, id => value.Inputs.GetValueOrDefault(id), completion.Stamp.ObservationGeneration));

        using var validating = new ManualResetEventSlim();
        using var refreshWaiting = new ManualResetEventSlim();
        bool refreshed = false;
        var apply = Task.Run(() => completion.TryApply(gate, () => { validating.Set(); if (!refreshWaiting.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException(); return true; },
            value => list.Compare(value.NotificationIds, id => value.Inputs.GetValueOrDefault(id))));
        var refresh = Task.Run(() =>
        {
            if (!validating.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException();
            if (Monitor.TryEnter(gate)) { try { list.ExpectBaseline(WindowsNoticeBaseline.Resume); refreshed = true; } finally { Monitor.Exit(gate); } refreshWaiting.Set(); }
            else { refreshWaiting.Set(); lock (gate) { list.ExpectBaseline(WindowsNoticeBaseline.Resume); refreshed = true; } }
        });
        Task.WhenAll(apply, refresh).GetAwaiter().GetResult();

        var scheduler = new WindowsNoticeReadScheduler<WindowsNoticeReadSnapshot>();
        var old = new TaskCompletionSource<WindowsNoticeReadSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Start(new(0, 0, 0, 0), _ => old.Task, CancellationToken.None);
        bool reserved = scheduler.Start(new(1, 1, 0, 0), _ => Task.FromResult(snapshot), CancellationToken.None) is null;
        old.SetException(new InvalidOperationException("stale"));
        bool taken = scheduler.TryTakeCompleted(out var failed);
        bool failedApplied = failed.TryApply(gate, () => true, _ => throw new InvalidOperationException());
        check("Completion & Scheduler: rejects stale results, serializes concurrent Refresh+Apply under gate, and never applies failed reads",
            !staleApplied && apply.Result && refreshed && list.Baseline == WindowsNoticeBaseline.Resume
            && reserved && taken && failed.Error is InvalidOperationException && !failedApplied && !scheduler.IsRunning);

        var coalescer = new WindowsNoticeCoalescer();
        bool first = coalescer.Arrive() && Enumerable.Range(0, 9).Count(_ => coalescer.Arrive()) == 0;
        coalescer.Fired();
        var parallel = new WindowsNoticeCoalescer();
        int scheduled = 0;
        Parallel.For(0, 1000, _ => { if (parallel.Arrive()) Interlocked.Increment(ref scheduled); });
        check("Coalescer: fires once per batch, re-arms after Fired, and stays thread-safe under parallel arrivals",
            first && coalescer.Arrive() && scheduled == 1);
    }

    private static void ChoiceAndPace(Action<string, bool> check)
    {
        var t = new DateTimeOffset(2026, 10, 26, 8, 0, 0, TimeSpan.Zero);
        var retry = new WindowsNoticeLogRetry();
        for (int i = 0; i < WindowsNoticeTriggers.MostFailures; i++) retry.Failed(t);
        bool backsOff = !retry.MayTry(t.AddSeconds(59)) && retry.MayTry(t.AddMinutes(1));
        retry.Failed(t.AddMinutes(1));
        bool doubles = !retry.MayTry(t.AddMinutes(2.9)) && retry.MayTry(t.AddMinutes(3));
        var lasting = new WindowsNoticeLogRetry();
        for (int i = 0; i < WindowsNoticeTriggers.MostFailures; i++) lasting.Failed(t);
        lasting.Started(t.AddMinutes(1));
        lasting.Failed(t.AddMinutes(1) + WindowsNoticeLogRetry.LastsFor);
        TimeSpan quiet = TimeSpan.FromSeconds(30), safety = TimeSpan.FromSeconds(60), polling = TimeSpan.FromSeconds(3);
        check("Choice, Backoff & Pace: selects EventLog vs Polling, doubles backoff up to cap, resets after stable run, and chooses interval",
            WindowsNoticeTriggers.Choose(true, true) == WindowsNoticeTrigger.EventLog
            && WindowsNoticeTriggers.Choose(false, true) == WindowsNoticeTrigger.Polling
            && WindowsNoticeTriggers.Choose(true, false) == WindowsNoticeTrigger.Polling
            && backsOff && doubles && WindowsNoticeLogRetry.RetryAfter(100) == WindowsNoticeLogRetry.MostWait
            && lasting.Failures == 1 && lasting.MayTry(t.AddMinutes(1) + WindowsNoticeLogRetry.LastsFor)
            && WindowsNoticeTriggers.Interval(WindowsNoticeTrigger.EventLog, false, quiet, safety, polling) == safety
            && WindowsNoticeTriggers.Interval(WindowsNoticeTrigger.Polling, false, quiet, safety, polling) == polling
            && WindowsNoticeTriggers.Interval(WindowsNoticeTrigger.EventLog, true, quiet, safety, polling) == quiet);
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

    private static void Pump(FakeHost host, NoticeHub hub, DateTimeOffset now)
    {
        foreach (var input in host.Arrived.Skip(host.Pumped)) if (hub.Receive(input, now).Present) host.Shown++;
        host.Pumped = host.Arrived.Count;
        foreach (var key in host.Removed.Skip(host.PumpedRemoved)) hub.SourceRemoved(key);
        host.PumpedRemoved = host.Removed.Count;
    }

    private static IEnumerable<string> Keys(IEnumerable<NoticeInput> inputs) => inputs.Select(input => input.InstanceKey);
    private static string Key(uint id) => Input(id).InstanceKey;

    private static NoticeInput Input(uint id, string app = App, string title = "message") => new()
    {
        Origin = NoticeOrigin.Windows, AppKey = "windows:" + app, AppName = app, AppId = app,
        InstanceKey = $"windows:{app}:{id}", Title = title, Body = "body", CreatedAt = DateTimeOffset.UnixEpoch.AddSeconds(id)
    };

    private static DateTimeOffset At(int seconds) => DateTimeOffset.UnixEpoch.AddSeconds(seconds);

    private sealed class FakeHost : IWindowsNoticeHost
    {
        public readonly SortedDictionary<uint, NoticeInput> Listed = [];
        private readonly List<(TaskCompletionSource<WindowsNoticeReadSnapshot> Read, IReadOnlySet<uint> Known)> _reads = [];
        private int _wakes;
        public WindowsNoticeAccess Access = WindowsNoticeAccess.Allowed;
        public Func<uint, WindowsNoticeNotificationRead>? Lookup;
        public HashSet<uint>? Candidates;
        public IReadOnlySet<uint>? DatabaseCandidates(uint newest) => Candidates;
        public Action? OnPublish;
        public bool Listening, LogOpen;
        public int ListenerOpens, LogOpens, Lookups, ListReads, Pumped, PumpedRemoved, Shown;
        public readonly List<WindowsNoticeLoopState> States = [];
        public readonly List<NoticeInput> Arrived = [], Missed = [];
        public readonly List<string> Removed = [];
        public readonly List<int> Syncs = [];

        public DateTimeOffset Now { get; set; } = At(1_000_000);
        public DateTimeOffset LastInteraction => DateTimeOffset.MinValue;
        public int Wakes => Volatile.Read(ref _wakes);
        bool IWindowsNoticeHost.LogOpen => LogOpen;

        WindowsNoticeAccess IWindowsNoticeHost.Access() => Access;
        public void OpenListener() { Listening = true; ListenerOpens++; }
        public void CloseListener() => Listening = false;

        public WindowsNoticeNotificationRead ReadOne(uint id)
        {
            Lookups++;
            if (Lookup is { } lookup) return lookup(id);
            return Listed.TryGetValue(id, out var input) ? new(true, input.AppId, input) : WindowsNoticeNotificationRead.Missing;
        }

        public bool Probe(IEnumerable<uint> ids) => ids.Any(Listed.ContainsKey);

        public Task<WindowsNoticeReadSnapshot> ReadAll(IReadOnlyDictionary<uint, WindowsNoticeVersion> known, bool baseline, CancellationToken token)
        {
            ListReads++;
            var read = new TaskCompletionSource<WindowsNoticeReadSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            _reads.Add((read, known.Keys.ToHashSet()));
            return read.Task;
        }

        public void Finish(IEnumerable<uint>? ids = null)
        {
            var (read, known) = _reads[^1];
            _reads.RemoveAt(_reads.Count - 1);
            var listed = (ids ?? Listed.Keys).ToList();
            read.SetResult(new(listed, listed.Where(id => !known.Contains(id)).ToDictionary(id => id, id => (NoticeInput?)Listed.GetValueOrDefault(id))));
        }

        public void Unavailable()
        {
            var (read, _) = _reads[^1];
            _reads.RemoveAt(_reads.Count - 1);
            read.SetResult(WindowsNoticeReadSnapshot.Unavailable);
        }

        public void Fail(Exception error)
        {
            var (read, _) = _reads[^1];
            _reads.RemoveAt(_reads.Count - 1);
            read.SetException(error);
        }

        public bool LogEnabled() => true;
        public bool OpenLog() { LogOpens++; LogOpen = true; return true; }
        public void CloseLog() => LogOpen = false;
        public void Wake() => Interlocked.Increment(ref _wakes);
        public void Report(WindowsNoticeLoopState state) => States.Add(state);

        public void Publish(WindowsNoticeList.Changes changes)
        {
            OnPublish?.Invoke();
            Arrived.AddRange(changes.Arrived);
            Missed.AddRange(changes.Missed);
            Removed.AddRange(changes.Removed);
        }

        public void Synced(int covers) => Syncs.Add(covers);
    }
}
