using BrimDeck.Core.Agents;
using BrimDeck.Protocol;

// Linux-side WSL coding-agent transcript tailing (WslTranscriptWatcher, T1-W5): detects user interrupts appended after a
// turn started, ignores pre-existing history, resets on a new prompt, stops on non-busy states or silence, and never double-fires.
internal static class WslTranscriptWatchTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private static string InterruptLine(bool forTool = false)
        => forTool
            ? "{\"type\":\"user\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"[Request interrupted by user for tool use]\"}]}}"
            : "{\"type\":\"user\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"[Request interrupted by user]\"}]}}";

    private static NoticeMessage Agent(string state, string? transcript = null, string? title = null, string session = "s1") => new()
    {
        Type = NoticeTypes.Agent,
        AppId = "claude",
        AppName = "Claude Code",
        Session = session,
        Context = "repo",
        State = state,
        Title = title,
        Transcript = transcript
    };

    public static void Run(Action<string, bool> check)
    {
        // 1. Default Linux path validation rejects Windows/relative paths and accepts POSIX paths.
        var defaultWatcher = new WslTranscriptWatcher();
        defaultWatcher.Observe(Agent(AgentSessionStates.Working, @"C:\Users\me\a.jsonl"), T0);
        defaultWatcher.Observe(Agent(AgentSessionStates.Working, "relative.jsonl"), T0);
        check("WSL transcript: default watcher ignores Windows and relative paths", !defaultWatcher.HasActive);

        string temp = Path.Combine(Path.GetTempPath(), "bd-wsl-transcript-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            string file = Path.Combine(temp, "session.jsonl");

            // 2. Historical interrupt ignored; new interrupt detected once; HasActive becomes false.
            File.WriteAllText(file, InterruptLine() + "\n");
            var watcher = new WslTranscriptWatcher(Path.IsPathFullyQualified);
            watcher.Observe(Agent(AgentSessionStates.Working, file, title: "fix bug"), T0);
            check("WSL transcript: watcher becomes active for busy session with valid transcript",
                watcher.HasActive && watcher.Poll(T0.AddSeconds(3)).Count == 0);

            File.AppendAllText(file, "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"working...\"}]}}\n");
            check("WSL transcript: normal lines emit nothing and keep watcher active",
                watcher.Poll(T0.AddSeconds(6)).Count == 0 && watcher.HasActive);

            File.AppendAllText(file, InterruptLine(forTool: true) + "\n");
            var emitted = watcher.Poll(T0.AddSeconds(9));
            check("WSL transcript: appended interrupt emits single Idle agent message with metadata",
                emitted is [{ Type: NoticeTypes.Agent, State: AgentSessionStates.Idle, AppId: "claude", AppName: "Claude Code", Session: "s1", Context: "repo", Origin: null, EventId: null } msg]
                && msg.Transcript == file);
            check("WSL transcript: Poll does not double-fire and clears active tail",
                !watcher.HasActive && watcher.Poll(T0.AddSeconds(12)).Count == 0);

            // 3. State transitions stop tailing.
            watcher.Observe(Agent(AgentSessionStates.Working, file, title: "next"), T0.AddSeconds(15));
            check("WSL transcript: active again on new Working turn", watcher.HasActive);
            watcher.Observe(Agent(AgentSessionStates.Done, file), T0.AddSeconds(18));
            File.AppendAllText(file, InterruptLine() + "\n");
            check("WSL transcript: Done stops tailing and ignores later interrupts",
                !watcher.HasActive && watcher.Poll(T0.AddSeconds(21)).Count == 0);

            // 4. Approval interrupted closes session cleanly in AgentSessions.
            var approval = Agent(AgentSessionStates.Approval, file, title: "Bash", session: "s2");
            watcher.Observe(approval, T0.AddSeconds(25));
            File.AppendAllText(file, InterruptLine() + "\n");
            var approvalEmitted = watcher.Poll(T0.AddSeconds(28));
            var sessions = new AgentSessions();
            sessions.Apply(approval, T0.AddSeconds(25));
            bool applied = approvalEmitted.Count == 1 && sessions.Apply(approvalEmitted[0], T0.AddSeconds(28));
            var s2 = sessions.Find("claude", "s2");
            check("WSL transcript: interrupted Approval transitions AgentSessions to Idle and clears Call",
                applied && s2 is { State: AgentState.Idle, Call: null });

            // 5. Fresh prompt resets tail to current EOF so unpolled turn-1 interrupt does not cancel turn 2.
            watcher.Observe(Agent(AgentSessionStates.Working, file, title: "turn 1", session: "s3"), T0.AddSeconds(30));
            File.AppendAllText(file, InterruptLine() + "\n");
            watcher.Observe(Agent(AgentSessionStates.Working, file, title: "turn 2", session: "s3"), T0.AddSeconds(31));
            check("WSL transcript: fresh prompt resets tail to EOF and discards prior unpolled interrupt",
                watcher.HasActive && watcher.Poll(T0.AddSeconds(34)).Count == 0);

            // 5a. Even if PollInterrupts already read turn-1's interrupt before turn-2's Working was sent,
            // generation guarding drops the stale Idle when Working advances the generation first, and
            // ordered [Idle, Working] keeps turn 2 Running when Idle wins the send lock first.
            string raceFile = Path.Combine(temp, "race.jsonl");
            File.WriteAllText(raceFile, "");
            var raceWatcher = new WslTranscriptWatcher(Path.IsPathFullyQualified);
            var raceSessions = new AgentSessions();
            var t1Start = Agent(AgentSessionStates.Working, raceFile, title: "turn 1", session: "s3-race");
            raceWatcher.Observe(t1Start, T0.AddSeconds(31));
            raceSessions.Apply(t1Start, T0.AddSeconds(31));
            File.AppendAllText(raceFile, InterruptLine() + "\n");
            var pendingInterrupts = raceWatcher.PollInterrupts(T0.AddSeconds(32));
            var t2Start = Agent(AgentSessionStates.Working, raceFile, title: "turn 2", session: "s3-race");
            // Case A: Working wins the send lock before pending Idle is written -> stale Idle is dropped by IsCurrent.
            var t2Obs = raceWatcher.ObserveTracked(t2Start, T0.AddSeconds(32));
            bool staleDropped = pendingInterrupts.Count == 1 && t2Obs is not null && !raceWatcher.IsCurrent(pendingInterrupts[0].Key, pendingInterrupts[0].Generation);
            raceSessions.Apply(t2Start, T0.AddSeconds(32));
            if (pendingInterrupts.Count == 1 && raceWatcher.IsCurrent(pendingInterrupts[0].Key, pendingInterrupts[0].Generation))
                raceSessions.Apply(pendingInterrupts[0].Message, T0.AddSeconds(32));
            var raceAfterDrop = raceSessions.Find("claude", "s3-race");
            // Case B: Idle wins the send lock before Working -> [Idle(turn 1), Working(turn 2)] ends turn 1 and keeps turn 2 Running.
            var orderedSessions = new AgentSessions();
            orderedSessions.Apply(t1Start, T0.AddSeconds(31));
            orderedSessions.Apply(pendingInterrupts[0].Message, T0.AddSeconds(32));
            orderedSessions.Apply(t2Start, T0.AddSeconds(32));
            var raceAfterOrder = orderedSessions.Find("claude", "s3-race");
            // Case C: Rejected Working rolls back watcher cleanly if no newer report superseded it.
            var rejStart = Agent(AgentSessionStates.Working, raceFile, title: "rejected", session: "s3-rej");
            var rejObs = raceWatcher.ObserveTracked(rejStart, T0.AddSeconds(32));
            if (rejObs is { } ro) raceWatcher.Rollback(ro);
            check("WSL transcript: stale turn-1 interrupt cannot overwrite turn-2 Working under either send-lock order",
                staleDropped
                && raceAfterDrop is { State: AgentState.Working } && raceAfterDrop.Turns[^1].End == AgentTurnEnd.Running
                && raceAfterOrder is { State: AgentState.Working } && raceAfterOrder.Turns.Count == 2
                && raceAfterOrder.Turns[0].End == AgentTurnEnd.Stopped && raceAfterOrder.Turns[1].End == AgentTurnEnd.Running
                && rejObs is not null && !raceWatcher.IsCurrent(rejObs.Value.Key, rejObs.Value.Generation));

            // 5b. Started mid-turn (e.g. context compaction) keeps busy session and existing tail active.
            watcher.Observe(Agent(AgentSessionStates.Started, file, session: "s3"), T0.AddSeconds(35));
            File.AppendAllText(file, InterruptLine() + "\n");
            check("WSL transcript: Started on already-busy session keeps watching and detects interrupt",
                watcher.HasActive && watcher.Poll(T0.AddSeconds(38)) is [{ State: AgentSessionStates.Idle, Session: "s3" }]);

            // 5c. Transcript file created after initial Working report is picked up on subsequent Poll.
            string delayedFile = Path.Combine(temp, "delayed.jsonl");
            watcher.Observe(Agent(AgentSessionStates.Working, delayedFile, title: "delayed", session: "s4"), T0.AddSeconds(40));
            check("WSL transcript: busy session with not-yet-created transcript stays active for retry",
                watcher.HasActive && watcher.Poll(T0.AddSeconds(43)).Count == 0);
            File.WriteAllText(delayedFile, InterruptLine() + "\n");
            check("WSL transcript: delayed transcript creation is detected on Poll without another hook",
                watcher.Poll(T0.AddSeconds(46)) is [{ State: AgentSessionStates.Idle, Session: "s4" }] && !watcher.HasActive);

            // 5d. A refused report is taken back to what the session was: a turn being watched still is, and an interrupt
            // written meanwhile is still found; a new session that was refused is forgotten.
            string keptFile = Path.Combine(temp, "kept.jsonl");
            File.WriteAllText(keptFile, "");
            var kept = new WslTranscriptWatcher(Path.IsPathFullyQualified);
            kept.Observe(Agent(AgentSessionStates.Working, keptFile, title: "turn", session: "k1"), T0);
            var refused = kept.ObserveTracked(Agent(AgentSessionStates.Approval, keptFile, session: "k1"), T0.AddSeconds(1));
            File.AppendAllText(keptFile, InterruptLine() + "\n");
            if (refused is { } back) kept.Rollback(back);
            check("WSL transcript: a refused report mid-turn is taken back and the turn is still watched for Esc",
                refused is not null && kept.HasActive && kept.Poll(T0.AddSeconds(3)) is [{ State: AgentSessionStates.Idle, Session: "k1" }]);
            var unknown = kept.ObserveTracked(Agent(AgentSessionStates.Working, keptFile, title: "new", session: "k2"), T0.AddSeconds(4));
            if (unknown is { } gone) kept.Rollback(gone);
            check("WSL transcript: a refused report of a new session forgets it", unknown is not null && !kept.HasActive);

            // 5e. A refused report is not taken back over a later one: the later report's state stays.
            kept.Observe(Agent(AgentSessionStates.Done, keptFile, session: "k1"), T0.AddSeconds(5));
            var early = kept.ObserveTracked(Agent(AgentSessionStates.Working, keptFile, title: "a", session: "k1"), T0.AddSeconds(6));
            kept.Observe(Agent(AgentSessionStates.Working, keptFile, session: "k1"), T0.AddSeconds(6));
            if (early is { } late) kept.Rollback(late);
            File.AppendAllText(keptFile, InterruptLine() + "\n");
            check("WSL transcript: taking back a refused report never undoes a later accepted one",
                kept.HasActive && kept.Poll(T0.AddSeconds(8)) is [{ State: AgentSessionStates.Idle, Session: "k1" }]);

            // 5f. The turn's count moves only when a turn begins: a report within the turn, or one of the interrupted turn that
            // arrives just after the poll ended it, leaves the interrupt read in that turn to be sent.
            string countFile = Path.Combine(temp, "count.jsonl");
            File.WriteAllText(countFile, "");
            var count = new WslTranscriptWatcher(Path.IsPathFullyQualified);
            count.Observe(Agent(AgentSessionStates.Working, countFile, title: "turn", session: "c1"), T0);
            var withinTurn = count.ObserveTracked(Agent(AgentSessionStates.Approval, countFile, session: "c1"), T0.AddSeconds(1));
            var started = count.ObserveTracked(Agent(AgentSessionStates.Started, countFile, session: "c1"), T0.AddSeconds(2));
            File.AppendAllText(countFile, InterruptLine() + "\n");
            var read = count.PollInterrupts(T0.AddSeconds(3));
            count.Observe(Agent(AgentSessionStates.Working, countFile, session: "c1"), T0.AddSeconds(3));
            bool lateKept = read is [var interrupt] && count.IsCurrent(interrupt.Key, interrupt.Generation);
            count.Observe(Agent(AgentSessionStates.Working, countFile, title: "next", session: "c1"), T0.AddSeconds(4));
            bool nextDrops = read is [var old] && !count.IsCurrent(old.Key, old.Generation);
            check("WSL transcript: the turn's count moves only when a turn begins, not with reports within it",
                withinTurn is { } w && started is { } st && w.Generation == st.Generation && lateKept && nextDrops);

            // 6. Silent expiry prunes stale busy sessions after WorkingSilence (30 min).
            watcher.Observe(Agent(AgentSessionStates.Working, file, title: "stale", session: "s5"), T0.AddSeconds(50));
            check("WSL transcript: silent session past WorkingSilence is pruned on Poll",
                watcher.Poll(T0.AddMinutes(35)).Count == 0 && !watcher.HasActive);
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (IOException) { }
        }
    }
}
