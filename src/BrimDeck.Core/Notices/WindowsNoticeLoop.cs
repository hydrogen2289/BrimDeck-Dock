using System.Runtime.ExceptionServices;

namespace BrimDeck.Core.Notices;

public enum WindowsNoticeAccess { Allowed, NeedsAccess, Denied }

// What a loop step reports: receiving by the push notification log or by polling, or stopped for want of access.
public enum WindowsNoticeLoopState { EventLog, Polling, NeedsAccess, Denied }

// What the loop needs from Windows for one run. WindowsNoticeSource implements it with UserNotificationListener and the push
// notification log (WindowsNoticeLog); the tests drive the loop with a fake one. Called from the loop's thread only, but
// for Now and LastInteraction.
public interface IWindowsNoticeHost
{
    DateTimeOffset Now { get; }
    // When the pointer was last on an island (WindowsNoticeSource.Interacted).
    DateTimeOffset LastInteraction { get; }
    WindowsNoticeAccess Access();
    // Takes Windows' listener for this run, and lets go of it.
    void OpenListener();
    void CloseListener();
    // The notification with this id. Gives up after a bounded wait with a TimeoutException (the loop then fails and starts
    // over, life-L5); any other exception falls back to a full reading.
    WindowsNoticeNotificationRead ReadOne(uint id);
    // The polling probe: whether one of these ids names a notification, or the lookup failed (either asks for a full reading).
    bool Probe(IEnumerable<uint> ids);
    // A database write can be housekeeping. An empty result skips expensive listener misses.
    // Null means the database could not be checked, so try all ids as before.
    IReadOnlySet<uint>? DatabaseCandidates(uint newest) => null;
    // The notification with this id as Windows has it now, looked up once without waiting for it to appear (the probe after the
    // notification database was written, WindowsNoticeLoop.DatabaseChanged). Fails as ReadOne does.
    WindowsNoticeNotificationRead Peek(uint id) => ReadOne(id);
    // Read the complete id list and convert new or revised notifications. Runs off the loop thread and gives up after a
    // bounded wait.
    Task<WindowsNoticeReadSnapshot> ReadAll(IReadOnlyDictionary<uint, WindowsNoticeVersion> known, bool baseline, CancellationToken token);
    bool LogEnabled();
    bool LogOpen { get; }
    // Subscribes to the log; false when Windows refused.
    bool OpenLog();
    void CloseLog();
    // Asks this run's loop for another step soon.
    void Wake();
    void Report(WindowsNoticeLoopState state);
    void Publish(WindowsNoticeList.Changes changes);
    // A full reading has been applied; covers is the number of the last Refresh it covers.
    void Synced(int covers);
    // Called when a database probe finds a notification so the watcher can stop its remaining burst early.
    void DatabaseHit() { }
}

// One Start's state. Only its loop steps it; the log's thread adds entries (WindowsNoticeLoop.Arrive, LogBroke) and Refresh
// and Detach raise ResultGeneration.
public sealed class WindowsNoticeRun
{
    internal readonly WindowsNoticeLogBatch Batch = new();
    internal readonly WindowsNoticeCoalescer Coalescer = new();
    internal readonly WindowsNoticeReadScheduler<WindowsNoticeReadSnapshot> FullRead = new();
    internal readonly WindowsNoticeLogRetry LogRetry = new();
    // A full reading started before the last Refresh or Detach is stale: its result and its failure are dropped.
    internal long ResultGeneration;
    internal bool HasListener;
    internal bool WaitingForIndex;
    // The log broke and is to be subscribed to again; kept until that is done, even while a full reading is under way.
    internal bool RetryLog;
    internal volatile bool LogBroken;
    internal DateTimeOffset LastFull = DateTimeOffset.MinValue;
    // Until when the probe looks a few ids ahead (WindowsNoticePace.ProbeIds).
    internal DateTimeOffset WideUntil = DateTimeOffset.MinValue;
    // The notification database was written: the next turn looks up the ids after the newest (DatabaseChanged). Set from the
    // watcher's thread.
    internal int DatabaseProbe;
    // What that lookup found, handed to the reading of the id it queued so that the notification is not looked up twice. Loop only.
    internal readonly Dictionary<uint, WindowsNoticeNotificationRead> Peeked = [];

    public bool Reading => FullRead.IsRunning;
}

// The decisions of WindowsNoticeSource's loop, apart from Windows itself (IWindowsNoticeHost). A push notification log entry
// names a toast by id and application; the loop reads that one notification at its next turn, whether or not a full reading
// is under way, and hands it over at once. The whole list is read, one reading at a time and off the loop thread, for the
// baseline after starting, being granted access or waking, every EventSafetyInterval, ReconcileInterval after a clear (only a
// full reading shows what went), and at once (1 s apart) when an entry or a lookup could not be trusted or the id it named
// could not be read yet, unless a clear is already waiting for its interval. When the log cannot be used the list is read on a
// timer: every ProbeInterval only the id after the newest one is looked up (WindowsNoticePace.ProbeIds), and the whole list is
// read every FullInterval and whenever the probe finds a new notice. Until a reading has confirmed the newest id, the list is
// read every 3 s at first and less often after a quiet stretch (WindowsNoticeList.UnknownWait). Access is checked before
// every reading.
public sealed class WindowsNoticeLoop
{
    public static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(2.5), FullInterval = TimeSpan.FromSeconds(15),
        EventSafetyInterval = TimeSpan.FromSeconds(60), QuietInterval = TimeSpan.FromSeconds(30);
    // A clear entry names no notification (it carries only the session id), and some applications (QQ) clear their previous
    // toast with every message they send. A full reading of a long list takes seconds, so clears are reconciled at most this
    // long after the last full reading ended: during a busy chat about one reading in seven instead of one every few seconds.
    public static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(30);
    private static readonly WindowsNoticeList.Changes None = new([], [], []);
    private readonly WindowsNoticeList _list = new(FullInterval);
    private WindowsNoticeRun? _current;
    private bool _dirty, _quiet;
    private int _refreshes;
    // E: the ids the Start baseline took in without showing them, until the next reading, Refresh or reset (under Gate). The log
    // names only toasts delivered after BrimDeck subscribed, so an entry that names one of these reaches the loop after the
    // baseline's snapshot, which was taken after the toast: it is a new toast and is shown, not skipped as already known.
    private HashSet<uint>? _absorbed;
    // The absorbed ids the log named but whose single read could not return the notification yet (still under _absorbed): the next
    // full reading is asked for them and shows the ones it can read, so a toast the lookup failed on is not lost with its place.
    private HashSet<uint>? _unread;
    // When something last happened that makes a notice likely soon (WindowsNoticePace.Unconfirmed).
    private DateTimeOffset _lastActivity;

    public WindowsNoticeLoop(DateTimeOffset now) => _lastActivity = now;

    // Taken by the source for its own state too; the UI thread takes it for every Refresh and SetQuiet.
    public object Gate { get; } = new();

    // For tests, under Gate.
    internal WindowsNoticeList List => _list;

    public void Begin(WindowsNoticeRun run, DateTimeOffset now)
    {
        lock (Gate) { _current = run; _list.Reset(); _absorbed = _unread = null; _lastActivity = now; }
    }

    public void End(WindowsNoticeRun run)
    {
        lock (Gate) if (_current == run) _current = null;
    }

    public bool IsCurrent(WindowsNoticeRun run)
    {
        lock (Gate) return _current == run;
    }

    // Locked or paused: arriving notices are not shown, so the list is read rarely; it is read in full when that ends. True
    // when the loop should be woken.
    public bool SetQuiet(bool quiet, DateTimeOffset now)
    {
        lock (Gate) { if (_quiet == quiet) return false; _quiet = quiet; if (!quiet) { _dirty = true; _lastActivity = now; } }
        return true;
    }

    // Reads the list again soon; a full reading started before cannot be applied any more. Returns the request's number.
    public int Refresh(WindowsNoticeBaseline baseline, DateTimeOffset now)
    {
        lock (Gate)
        {
            _dirty = true; _list.ExpectBaseline(baseline); _lastActivity = now;
            if (baseline != WindowsNoticeBaseline.None) _absorbed = _unread = null;
            if (_current is { } run) Interlocked.Increment(ref run.ResultGeneration);
            return ++_refreshes;
        }
    }

    // An entry in the push notification log, on the log's thread: it only queues its id (or a reconciliation), it never asks
    // for a full reading itself. True when the caller should wake the loop after WindowsNoticeTriggers.Coalesce, so a batch
    // is taken at one turn (WindowsNoticeCoalescer).
    public static bool Arrive(WindowsNoticeRun run, WindowsNoticeLogEvent entry) => run.Batch.Add(entry) && run.Coalescer.Arrive();

    // The coalesced wake fired. True when the run is still current and its loop should be woken.
    public bool Fired(WindowsNoticeRun run)
    {
        run.Coalescer.Fired();
        return IsCurrent(run);
    }

    // A file event may precede the log entry. Collapse pending probes into one request while
    // the worker is busy. The log and complete reads still cover gaps in the id sequence.
    public static bool DatabaseChanged(WindowsNoticeRun run) => Interlocked.Exchange(ref run.DatabaseProbe, 1) == 0;

    // The log stopped delivering: the loop lets go of the subscription and takes it again (Step), reading in full meanwhile.
    // True when the loop should be woken.
    public bool LogBroke(WindowsNoticeRun run)
    {
        run.LogBroken = true;
        lock (Gate) { if (_current != run) return false; _dirty = true; }
        return true;
    }

    // A step failed: the next starts over with a new listener and a full reading (life-L5).
    public void Failed(WindowsNoticeRun run, IWindowsNoticeHost host)
    {
        lock (Gate) _dirty = true;
        Detach(run, host);
    }

    public static void Detach(WindowsNoticeRun run, IWindowsNoticeHost host)
    {
        Interlocked.Increment(ref run.ResultGeneration);
        host.CloseLog();
        host.CloseListener();
        run.HasListener = false;
    }

    // One turn of the loop. True when a full reading was applied (the run's failures start over).
    public bool Step(WindowsNoticeRun run, IWindowsNoticeHost host, CancellationToken token)
    {
        var now = host.Now;
        if (Interlocked.Exchange(ref run.DatabaseProbe, 0) == 1) ProbeDatabase(run, host, now);
        // First a notification the log named, whether or not a full reading is under way: one per turn, the oldest first, so
        // a burst is shown in order and each is handed over as soon as it is read.
        if (run.HasListener && run.Batch.TryNext(out uint id, out string? app))
        {
            var access = host.Access();
            if (access != WindowsNoticeAccess.Allowed) { AccessLost(run, host, access); return false; }
            bool known, absorbed;
            lock (Gate) { if (_current != run) return false; absorbed = _absorbed?.Contains(id) == true; known = !absorbed && _list.Contains(id); }
            WindowsNoticeLogReadResult result;
            try { result = WindowsNoticeLogReader.Read(id, app, known, one => run.Peeked.Remove(one, out var peeked) ? peeked : host.ReadOne(one)); }
            catch (TimeoutException)
            {
                // Windows did not answer (seen after waking): the id is left to a full reading with a new listener. One the baseline
                // absorbed keeps its place for that reading (_unread), as when the lookup finds nothing.
                if (absorbed) lock (Gate) { if (_current == run) (_unread ??= []).Add(id); }
                run.Batch.CompleteIds(id);
                run.Batch.RequestReconcile(immediate: true);
                throw;
            }
            WindowsNoticeList.Changes changes;
            lock (Gate)
            {
                if (_current != run) return false;
                // A baseline id is in the list already, so the list would take the entry for a repeat: the notice is handed over here.
                if (absorbed)
                {
                    // Handed over once read. One that could not be read (Windows has not got it ready, or did not trust the entry) keeps
                    // its place for the reading that follows: removed here, no later entry or reading could show it.
                    if (result is { Observed: true, Input: { } late }) { _absorbed?.Remove(id); _unread?.Remove(id); changes = new([late], [], []); }
                    else if (result.Reconcile) { (_unread ??= []).Add(id); changes = None; }
                    else { _absorbed?.Remove(id); _unread?.Remove(id); changes = None; }
                }
                else changes = result.Apply(_list);
                if (changes.Arrived.Count + changes.Missed.Count > 0) _lastActivity = host.Now;
                if (_list.SkippedProbe) run.WideUntil = host.Now + WindowsNoticePace.WideFor;
            }
            run.Batch.CompleteIds(id);
            // Reconcile without ImmediateReconcile is the id Windows could not return (WindowsNoticeLogReader).
            if (result is { Reconcile: true, ImmediateReconcile: false }) run.Batch.RequestReconcileForMissing();
            else if (result.Reconcile) run.Batch.RequestReconcile(result.ImmediateReconcile);
            host.Publish(changes);
            if (run.Batch.HasIds) host.Wake();
        }

        bool synced = false;
        // A reading started before a Refresh or a new listener is dropped, its failure too: what made it stale asked for
        // another (Refresh, Failed).
        if (run.FullRead.TryTakeCompleted(out var completion) && completion.Stamp.ResultGeneration == Volatile.Read(ref run.ResultGeneration))
        {
            // Any failure, a reading that timed out included, is reported and the next step starts over (life-L5).
            if (completion.Error is { } error) ExceptionDispatchInfo.Throw(error);
            else
            {
                // A revoked permission makes the list read as empty; that must not look like every notice being removed.
                var access = host.Access();
                if (access != WindowsNoticeAccess.Allowed) { AccessLost(run, host, access); return false; }
                synced = Sync(completion, run, host);
                if (synced)
                {
                    run.LastFull = host.Now;
                    run.Batch.CompleteReconcile(completion.Stamp.ReconcileVersion);
                }
            }
        }

        bool full, quiet, confirmed;
        uint newest;
        TimeSpan unknownWait;
        DateTimeOffset active;
        lock (Gate)
        {
            full = _dirty || (!run.WaitingForIndex && _list.Baseline != WindowsNoticeBaseline.None); quiet = _quiet;
            newest = _list.Newest; confirmed = _list.Confirmed; unknownWait = _list.UnknownWait;
            var touched = host.LastInteraction;
            active = touched > _lastActivity ? touched : _lastActivity;
        }
        // A broken log subscription is taken again at once (LogBroke asked for a full reading); one that keeps breaking leaves
        // the run polling, and is tried again now and then (WindowsNoticeLogRetry).
        if (run.LogBroken) { run.LogBroken = false; host.CloseLog(); run.LogRetry.Failed(now); run.RetryLog = full = true; }

        // One full reading at a time. The subscription is taken again now all the same; the full reading it needs follows
        // the one under way (LogBroke left the list to be read).
        if (run.FullRead.IsRunning)
        {
            if (run.RetryLog && run.HasListener)
            {
                run.RetryLog = false;
                StartLog(run, host, now);
                host.Report(host.LogOpen ? WindowsNoticeLoopState.EventLog : WindowsNoticeLoopState.Polling);
            }
            return synced;
        }

        var trigger = host.LogOpen ? WindowsNoticeTrigger.EventLog : WindowsNoticeTrigger.Polling;
        var interval = WindowsNoticeTriggers.Interval(trigger, quiet, QuietInterval, EventSafetyInterval,
            !confirmed ? WindowsNoticePace.Unconfirmed(now, active, unknownWait) : FullInterval);
        bool timed = false;
        if (!full && WindowsNoticeLogBatch.ReconcileDue(run.Batch.Snapshot(), now, run.LastFull, ReconcileInterval)) full = timed = true;
        if (!full && now - run.LastFull >= interval) full = timed = true;
        // The next id is taken by the next notice for this user, so finding it means something arrived. Without access the
        // lookup finds nothing, and the next full reading reports the change of access.
        if (!full && run.HasListener && trigger == WindowsNoticeTrigger.Polling && !quiet && newest > 0
            && host.Probe(WindowsNoticePace.ProbeIds(newest, now, run.WideUntil)))
            full = true;
        if (!full && run.HasListener) return synced;

        var status = host.Access();
        token.ThrowIfCancellationRequested();
        // A revoked permission makes the list read as empty; that must not look like every notice being removed.
        if (status != WindowsNoticeAccess.Allowed) { AccessLost(run, host, status); return synced; }
        if (!run.HasListener) { host.OpenListener(); run.HasListener = true; run.RetryLog = true; }
        // A log turned off since (by policy, say) keeps the subscription but delivers nothing: checked at each timed reading.
        if (timed && host.LogOpen && !host.LogEnabled()) host.CloseLog();
        // Subscribed before the reading, so a toast arriving during it is not missed. Polling: a timed reading tries the log
        // again once it may (turned on again, or its wait after failures is over).
        if (run.RetryLog || timed && !host.LogOpen) { run.RetryLog = false; StartLog(run, host, now); }
        host.Report(host.LogOpen ? WindowsNoticeLoopState.EventLog : WindowsNoticeLoopState.Polling);
        StartFullRead(run, host, token);
        return synced;
    }

    // The lookup after the notification database was written (DatabaseChanged): the ids after the newest, in order, as the polling
    // probe looks them up; the first found is queued as a log entry naming it would be, with its own application, and read in
    // this turn. Nothing while locked or paused, before the first reading, or while a baseline waits for its reading. A lookup that
    // fails leaves the notice to the log and the readings.
    private void ProbeDatabase(WindowsNoticeRun run, IWindowsNoticeHost host, DateTimeOffset now)
    {
        uint newest;
        bool confirmed;
        lock (Gate)
        {
            if (_current != run || _quiet || !run.HasListener || _list.Baseline != WindowsNoticeBaseline.None) return;
            newest = _list.Newest; confirmed = _list.Confirmed;
        }
        if (newest == 0) return;
        var candidates = host.DatabaseCandidates(newest);
        if (candidates is { Count: 0 }) return;
        // Until a notice has confirmed the newest id, tiles and badges may have taken the next ones: a few are looked up.
        foreach (uint id in WindowsNoticePace.ProbeIds(newest, now, confirmed ? run.WideUntil : DateTimeOffset.MaxValue))
        {
            if (candidates is not null && !candidates.Contains(id)) continue;
            lock (Gate) if (_list.Contains(id)) continue;
            WindowsNoticeNotificationRead found;
            try { found = host.Peek(id); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return; }
            if (!found.Found || string.IsNullOrWhiteSpace(found.AppUserModelId)) continue;
            // An id the batch did not take (named for two applications, or the batch full) leaves nothing behind.
            if (run.Peeked.Count >= 16) run.Peeked.Clear();
            run.Peeked[id] = found;
            run.Batch.Add(new(WindowsNoticeLogEventKind.Notification, id, found.AppUserModelId, false));
            host.DatabaseHit();
            return;
        }
    }

    // How long the source loop can sleep before its next timed step: 2.5 s when actively polling, or the remaining wait until
    // the next safety/reconcile/quiet reading when EventLog or quiet mode is active (external events still wake it immediately).
    public TimeSpan NextWait(WindowsNoticeRun run, IWindowsNoticeHost host)
    {
        if (!run.HasListener || run.Batch.HasIds || run.FullRead.IsRunning) return ProbeInterval;
        bool quiet, confirmed;
        TimeSpan unknownWait;
        DateTimeOffset active;
        var now = host.Now;
        lock (Gate)
        {
            if (_dirty || (!run.WaitingForIndex && _list.Baseline != WindowsNoticeBaseline.None)) return TimeSpan.Zero;
            quiet = _quiet; confirmed = _list.Confirmed; unknownWait = _list.UnknownWait;
            var touched = host.LastInteraction;
            active = touched > _lastActivity ? touched : _lastActivity;
        }
        if (!host.LogOpen && !quiet) return ProbeInterval;
        var trigger = host.LogOpen ? WindowsNoticeTrigger.EventLog : WindowsNoticeTrigger.Polling;
        var interval = WindowsNoticeTriggers.Interval(trigger, quiet, QuietInterval, EventSafetyInterval,
            !confirmed ? WindowsNoticePace.Unconfirmed(now, active, unknownWait) : FullInterval);
        var batch = run.Batch.Snapshot();
        if (batch.Reconcile)
        {
            var reconcile = batch.ImmediateReconcile ? WindowsNoticeLogBatch.FailedReadReconcileInterval : ReconcileInterval;
            if (reconcile < interval) interval = reconcile;
        }
        var left = run.LastFull == DateTimeOffset.MinValue ? ProbeInterval : (run.LastFull + interval) - now;
        if (left < TimeSpan.FromMilliseconds(200)) return TimeSpan.FromMilliseconds(200);
        return left > EventSafetyInterval ? EventSafetyInterval : left;
    }

    private void StartFullRead(WindowsNoticeRun run, IWindowsNoticeHost host, CancellationToken token)
    {
        WindowsNoticeReadStamp stamp;
        Dictionary<uint, WindowsNoticeVersion> known;
        bool baseline;
        lock (Gate)
        {
            if (_current != run) return;
            _dirty = false;
            stamp = new(_list.BeginRead(), Volatile.Read(ref run.ResultGeneration), _refreshes, run.Batch.Snapshot().ReconcileVersion);
            known = _list.KnownVersions;
            baseline = _list.Baseline == WindowsNoticeBaseline.Start;
            if (_unread is not null) foreach (uint id in _unread) known.Remove(id);
        }
        var reading = run.FullRead.Start(stamp, ct => host.ReadAll(known, baseline, ct), token);
        // The loop takes the result at its next turn; it is woken for that.
        _ = reading?.ContinueWith(completed =>
        {
            if (completed.IsFaulted) _ = completed.Exception;
            if (IsCurrent(run)) host.Wake();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private bool Sync(WindowsNoticeReadCompletion<WindowsNoticeReadSnapshot> completion, WindowsNoticeRun run, IWindowsNoticeHost host)
    {
        var changes = None;
        bool applied = completion.TryApply(Gate,
            () => _current == run && completion.Stamp.ResultGeneration == Volatile.Read(ref run.ResultGeneration),
            snapshot =>
            {
                // No trustworthy list yet. Preserve the baseline and retry on the usual schedule,
                // while live log entries can still be looked up individually.
                run.WaitingForIndex = !snapshot.IndexAvailable;
                if (run.WaitingForIndex) return;
                // A Start baseline takes in the ids it lists that were not known without showing them (E); any other reading
                // settles them.
                var taken = _list.Baseline == WindowsNoticeBaseline.Start ? _list.KnownIds : null;
                var unread = taken is null ? _unread : null;
                changes = _list.Compare(snapshot.NotificationIds,
                    id => snapshot.Inputs.TryGetValue(id, out var input) ? input : null, completion.Stamp.ObservationGeneration, snapshot.Inputs);
                _absorbed = taken is null ? null : snapshot.NotificationIds.Where(id => !taken.Contains(id)).ToHashSet();
                _unread = null;
                if (unread is { Count: > 0 })
                {
                    // The ids the log named whose lookup failed: this reading was asked for them, so a notification it could read is
                    // shown now (the list knows the id already, so Compare did not), and one it still could not read stays for the next.
                    var late = new List<NoticeInput>();
                    foreach (uint id in unread.Where(snapshot.NotificationIds.Contains))
                    {
                        if (snapshot.Inputs.TryGetValue(id, out var input) && input is not null) late.Add(input);
                        else { (_absorbed ??= []).Add(id); (_unread ??= []).Add(id); }
                    }
                    if (late.Count > 0) changes = new([.. changes.Arrived, .. late], changes.Missed, changes.Removed);
                }
                if (changes.Arrived.Count + changes.Missed.Count > 0) _lastActivity = host.Now;
                if (_list.SkippedProbe) run.WideUntil = host.Now + WindowsNoticePace.WideFor;
            });
        if (!applied) return false;
        host.Publish(changes);
        host.Synced(completion.Stamp.Covers);
        return true;
    }

    // Access was revoked: the list is forgotten (it reads as empty, which must not look like every notice being removed).
    private void AccessLost(WindowsNoticeRun run, IWindowsNoticeHost host, WindowsNoticeAccess access)
    {
        lock (Gate) { if (_current == run) { _list.Reset(); _absorbed = _unread = null; _dirty = false; } }
        // Ids the log named before access was lost would be read after it is granted again, under the Start baseline, and
        // shown as new notices (C).
        run.Batch.Reset();
        Detach(run, host);
        host.Report(access == WindowsNoticeAccess.NeedsAccess ? WindowsNoticeLoopState.NeedsAccess : WindowsNoticeLoopState.Denied);
    }

    private static void StartLog(WindowsNoticeRun run, IWindowsNoticeHost host, DateTimeOffset now)
    {
        bool mayTry = run.LogRetry.MayTry(now);
        if (WindowsNoticeTriggers.Choose(mayTry && host.LogEnabled(), mayTry) != WindowsNoticeTrigger.EventLog) return;
        if (host.OpenLog()) run.LogRetry.Started(now); else run.LogRetry.Failed(now);
    }
}
