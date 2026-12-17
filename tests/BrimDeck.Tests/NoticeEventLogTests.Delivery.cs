using BrimDeck.Core.Notices;

// Late arrivals, access changes and restarts while a Windows notification is being read.
internal static partial class NoticeEventLogTests
{
    private static void DeliveryRaces(Action<string, bool> check)
    {
        LateLogAfterBaseline(check);
        LateLogLookupFails(check);
        StopStartBetweenApplyAndPublish(check);
        MissingNotificationReconciliation(check);
        AccessRevokedWithQueuedIds(check);
    }

    // E. A toast absorbed by the startup baseline but named later by the log arrived after subscribing, so it is shown once.
    private static void LateLogAfterBaseline(Action<string, bool> check)
    {
        var (loop, run, host) = StartedWithSenders(10, 11);
        host.Listed[50] = Input(50, title: "sender " + 50);
        host.Finish([10u, 11u, 50u]);
        loop.Step(run, host, default);
        bool baselineQuiet = host.Arrived.Count == 0 && host.Missed.Count == 0;
        Log(loop, run, 50);
        loop.Step(run, host, default);
        Log(loop, run, 50);
        loop.Step(run, host, default);
        host.Listed.Remove(50);
        loop.Refresh(WindowsNoticeBaseline.None, host.Now);
        loop.Step(run, host, default);
        host.Finish();
        loop.Step(run, host, default);
        check("Delivery E: late log entry for baseline toast shows once, dedups repeat, and removes cleanly when dropped",
            baselineQuiet && Keys(host.Arrived).SequenceEqual([Key(50)]) && host.Lookups == 1 && host.Missed.Count == 0 && host.Removed.SequenceEqual([Key(50)]));

        var (laterLoop, laterRun, later) = StartedWithSenders(10);
        later.Listed[51] = Input(51, title: "sender " + 51);
        later.Finish([10u, 51u]);
        laterLoop.Step(laterRun, later, default);
        laterLoop.Refresh(WindowsNoticeBaseline.None, later.Now);
        laterLoop.Step(laterRun, later, default);
        later.Finish();
        laterLoop.Step(laterRun, later, default);
        Log(laterLoop, laterRun, 51);
        laterLoop.Step(laterRun, later, default);

        var (steadyLoop, steadyRun, steady) = SettledWithSenders(10);
        steady.Listed[60] = Input(60, title: "sender " + 60);
        steadyLoop.Refresh(WindowsNoticeBaseline.None, steady.Now);
        steadyLoop.Step(steadyRun, steady, default);
        steady.Finish();
        steadyLoop.Step(steadyRun, steady, default);
        Log(steadyLoop, steadyRun, 60);
        steadyLoop.Step(steadyRun, steady, default);
        check("Delivery E: settled baseline ids and toasts already shown by a steady-state read are not replayed by late log entries",
            later.Arrived.Count == 0 && later.Lookups == 0 && Keys(steady.Arrived).SequenceEqual([Key(60)]) && steady.Lookups == 0);
    }

    // E (lookup fails): baseline id whose direct lookup fails keeps its claim until a follow-up full read shows or drops it.
    private static void LateLogLookupFails(Action<string, bool> check)
    {
        var (loop, run, host) = StartedWithSenders(10);
        host.Listed[50] = Input(50, title: "sender " + 50);
        host.Finish([10u, 50u]);
        loop.Step(run, host, default);
        var at = host.Now;
        host.Lookup = _ => WindowsNoticeNotificationRead.Missing;
        Log(loop, run, 50);
        loop.Step(run, host, default);
        int reads = host.ListReads;
        host.Now = at + WindowsNoticeLogBatch.FailedReadReconcileInterval;
        loop.Step(run, host, default);
        host.Finish();
        loop.Step(run, host, default);
        host.Lookup = null;
        Log(loop, run, 50);
        loop.Step(run, host, default);
        check("Delivery E (lookup fails): failed lookup reconciles within FailedReadReconcileInterval and shows toast once",
            host.ListReads == reads + 1 && Keys(host.Arrived).SequenceEqual([Key(50)]) && host.Missed.Count == 0);

        var (slowLoop, slowRun, slow) = StartedWithSenders(10);
        slow.Listed[53] = Input(53, title: "sender " + 53);
        slow.Finish([10u, 53u]);
        slowLoop.Step(slowRun, slow, default);
        var slowAt = slow.Now;
        slow.Lookup = _ => throw new TimeoutException();
        Log(slowLoop, slowRun, 53);
        bool timedOut = false;
        try { slowLoop.Step(slowRun, slow, default); } catch (TimeoutException) { timedOut = true; }
        slow.Lookup = null;
        slow.Now = slowAt + WindowsNoticeLogBatch.FailedReadReconcileInterval;
        slowLoop.Step(slowRun, slow, default);
        slow.Finish();
        slowLoop.Step(slowRun, slow, default);

        var (goneLoop, goneRun, gone) = StartedWithSenders(10);
        gone.Listed[52] = Input(52, title: "sender " + 52);
        gone.Finish([10u, 52u]);
        goneLoop.Step(goneRun, gone, default);
        gone.Lookup = _ => WindowsNoticeNotificationRead.Missing;
        Log(goneLoop, goneRun, 52);
        goneLoop.Step(goneRun, gone, default);
        gone.Listed.Remove(52);
        goneLoop.Refresh(WindowsNoticeBaseline.None, gone.Now);
        goneLoop.Step(goneRun, gone, default);
        gone.Finish([10u]);
        goneLoop.Step(goneRun, gone, default);
        gone.Listed[52] = Input(52, title: "sender " + 52);
        goneLoop.Refresh(WindowsNoticeBaseline.None, gone.Now);
        goneLoop.Step(goneRun, gone, default);
        gone.Finish();
        goneLoop.Step(goneRun, gone, default);
        check("Delivery E (lookup fails): timeout recovers via full read and vanished toast releases its id claim",
            timedOut && Keys(slow.Arrived).SequenceEqual([Key(53)]) && gone.Arrived.Count == 1 && Keys(gone.Arrived).Single() == Key(52));
    }

    // F. Stop/Start between apply and publish delivers applied changes once and prevents the ended run from stepping again.
    private static void StopStartBetweenApplyAndPublish(Action<string, bool> check)
    {
        var (loop, run, host) = SettledWithSenders(10);
        var next = new WindowsNoticeRun();
        host.Listed[70] = Input(70, title: "sender " + 70);
        host.OnPublish = () => { host.OnPublish = null; loop.End(run); loop.Begin(next, host.Now); };
        Log(loop, run, 70);
        loop.Step(run, host, default);
        loop.Step(next, host, default);
        host.Finish([10u, 70u]);
        loop.Step(next, host, default);
        host.Listed[71] = Input(71, title: "sender " + 71);
        Log(loop, run, 71);
        bool oldStepped = loop.Step(run, host, default);
        Log(loop, next, 71);
        loop.Step(next, host, default);
        check("Delivery F: Stop/Start during Publish delivers once, absorbs into new baseline, stops old run, and delivers new run arrivals",
            !loop.IsCurrent(run) && loop.IsCurrent(next) && !oldStepped && host.Missed.Count == 0
            && Keys(host.Arrived).SequenceEqual([Key(70), Key(71)]));
    }

    // B. Missing direct lookup reconciles within FailedReadReconcileInterval unless coalesced with a clear entry.
    private static void MissingNotificationReconciliation(Action<string, bool> check)
    {
        var (loop, run, host) = SettledWithSenders(10);
        int reads = host.ListReads;
        var settledAt = host.Now;
        host.Lookup = _ => WindowsNoticeNotificationRead.Missing;
        Log(loop, run, 80);
        loop.Step(run, host, default);
        host.Now = settledAt + TimeSpan.FromMilliseconds(500);
        loop.Step(run, host, default);
        bool waited = host.ListReads == reads;
        host.Now = settledAt + WindowsNoticeLogBatch.FailedReadReconcileInterval;
        loop.Step(run, host, default);
        host.Listed[80] = Input(80, title: "sender " + 80);
        host.Finish();
        loop.Step(run, host, default);

        var (clearLoop, clearRun, clear) = SettledWithSenders(10);
        clearRun.Batch.Add(WindowsNoticeLogEvent.Reconcile);
        clear.Lookup = _ => WindowsNoticeNotificationRead.Missing;
        var clearSettled = clear.Now;
        int clearReads = clear.ListReads;
        Log(clearLoop, clearRun, 81);
        clearLoop.Step(clearRun, clear, default);
        clear.Now = clearSettled + WindowsNoticeLoop.ReconcileInterval - TimeSpan.FromSeconds(1);
        clearLoop.Step(clearRun, clear, default);
        bool keptClearPace = clear.ListReads == clearReads;
        clear.Now = clearSettled + WindowsNoticeLoop.ReconcileInterval;
        clearLoop.Step(clearRun, clear, default);
        check("Delivery B: missing lookup reconciles after FailedReadReconcileInterval unless riding a clear batch",
            waited && host.ListReads == reads + 1 && Keys(host.Arrived).SequenceEqual([Key(80)])
            && keptClearPace && clear.ListReads == clearReads + 1);
    }

    // C. Revoking access clears queued ids so re-granting access takes a quiet Start baseline.
    private static void AccessRevokedWithQueuedIds(Action<string, bool> check)
    {
        var (loop, run, host) = SettledWithSenders(10);
        host.Listed[90] = Input(90, title: "sender " + 90);
        host.Listed[91] = Input(91, title: "sender " + 91);
        host.Access = WindowsNoticeAccess.Denied;
        Log(loop, run, 90);
        Log(loop, run, 91);
        loop.Step(run, host, default);
        bool dropped = host.States.Last() == WindowsNoticeLoopState.Denied && !host.Listening && !run.Batch.HasIds;

        host.Access = WindowsNoticeAccess.Allowed;
        loop.Refresh(WindowsNoticeBaseline.Start, host.Now);
        loop.Step(run, host, default);
        loop.Step(run, host, default);
        host.Finish([10u, 90u, 91u]);
        loop.Step(run, host, default);
        bool quietBaseline = host.Arrived.Count == 0 && host.Missed.Count == 0 && host.Lookups == 0;
        Log(loop, run, 92);
        host.Listed[92] = Input(92, title: "sender " + 92);
        loop.Step(run, host, default);
        check("Delivery C: access revocation drops queued ids, re-grant applies quiet Start baseline, and later toasts deliver",
            dropped && quietBaseline && Keys(host.Arrived).SequenceEqual([Key(92)]));
    }

    private static (WindowsNoticeLoop Loop, WindowsNoticeRun Run, FakeHost Host) StartedWithSenders(params uint[] listed)
    {
        var host = new FakeHost();
        foreach (var id in listed) host.Listed[id] = Input(id, title: "sender " + id);
        var loop = new WindowsNoticeLoop(host.Now);
        var run = new WindowsNoticeRun();
        loop.Begin(run, host.Now);
        loop.Step(run, host, default);
        return (loop, run, host);
    }

    private static (WindowsNoticeLoop Loop, WindowsNoticeRun Run, FakeHost Host) SettledWithSenders(params uint[] listed)
    {
        var (loop, run, host) = StartedWithSenders(listed);
        host.Finish();
        loop.Step(run, host, default);
        return (loop, run, host);
    }
}
